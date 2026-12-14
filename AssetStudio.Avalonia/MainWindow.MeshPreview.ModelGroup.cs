using Avalonia.Threading;
using AssetStudio;
using AssetStudio.AnimationPreview;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void QueueMeshPreviewCandidateBuild(
        AssetItem assetItem,
        Mesh mesh,
        PreviewCandidateItem? selectedCandidate,
        bool preferModelGroup)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewId);
        StatusStripUpdate("Loading model relations...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var candidates = BuildMeshPreviewCandidates(mesh, token);
                token.ThrowIfCancellationRequested();
                var activeCandidate = SelectMeshPreviewCandidate(mesh, candidates, selectedCandidate, preferModelGroup);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewId, token)
                        || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        return;
                    }

                    BuildPreviewCandidateControls(candidates, activeCandidate, "Model Group");
                    UpdateModelGroupToggleContext(candidates, activeCandidate);
                    if (activeCandidate?.IsModelGroup == true)
                    {
                        QueuePreviewCandidateSelection(activeCandidate);
                        return;
                    }

                    PreviewMesh(
                        assetItem,
                        mesh,
                        rebuildCandidateControls: false,
                        selectedCandidate: activeCandidate,
                        preferModelGroup: preferModelGroup);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Model relation query failed for {assetItem.Name}: {ex}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsPreviewRequestCurrent(requestId, previewId, token)
                        && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        ClearPreviewCandidateControls();
                        PreviewMesh(
                            assetItem,
                            mesh,
                            rebuildCandidateControls: false,
                            selectedCandidate: selectedCandidate,
                            preferModelGroup: preferModelGroup);
                    }
                });
            }
        }, token);
    }

    private List<PreviewCandidateItem> BuildMeshPreviewCandidates(Mesh mesh, CancellationToken cancellationToken = default)
    {
        var candidates = new List<PreviewCandidateItem>();
        var meshId = GetPreviewObjectKey(mesh);
        var currentLabel = !string.IsNullOrWhiteSpace(mesh.m_Name)
            ? mesh.m_Name
            : GetPreviewHandleName(meshId, "Mesh");
        candidates.Add(new PreviewCandidateItem
        {
            Mesh = mesh,
            MeshId = meshId,
            Label = $"Current mesh: {currentLabel} (Mesh PathID: {mesh.m_PathID})"
        });

        if (string.IsNullOrWhiteSpace(meshId))
        {
            return candidates;
        }

        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var seenGroupPartSignatures = new HashSet<string>(StringComparer.Ordinal);

        // Prefer v15 pre-computed CompositeAssets / CompositeAssetParts (fast WAL lookup).
        var composites = LoadCompositeAssetsForMeshForPreview(meshId);
        foreach (var composite in composites)
        {
            if (string.IsNullOrWhiteSpace(composite.CompositeAssetId) || seenGroups.Contains(composite.CompositeAssetId))
            {
                continue;
            }

            var groupMeshes = FilterActivePreviewModelGroupParts(
                composite.Parts
                    .Select(p => new ModelGroupMeshInfo(
                        composite.CompositeAssetId,
                        p.MeshAssetId,
                        p.RendererAssetId,
                        p.RendererType,
                        p.GameObjectAssetId,
                        p.GameObjectName,
                        p.PartIndex,
                        p.Confidence,
                        string.Empty,
                        p.TransformMatrix,
                        p.MeshName,
                        p.MeshPathId,
                        p.MeshByteSize,
                        (int)ClassIDType.Mesh))
                    .ToList(),
                meshId);
            var meshIds = groupMeshes
                .Select(item => item.MeshAssetId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
            if (meshIds.Length < 2)
            {
                continue;
            }

            seenGroups.Add(composite.CompositeAssetId);
            var partSignature = string.Join("\u001f", groupMeshes.Select(part => $"{part.MeshAssetId}:{part.RendererAssetId}:{part.SlotIndex}"));
            if (!seenGroupPartSignatures.Add(partSignature))
            {
                continue;
            }

            var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
            var representativeMeshId = representative?.MeshAssetId ?? meshId;
            var groupName = !string.IsNullOrWhiteSpace(composite.DisplayName)
                ? composite.DisplayName
                : GetPreviewHandleName(representativeMeshId, "Model");
            var representativeName = !string.IsNullOrWhiteSpace(representative?.MeshName)
                ? representative!.MeshName
                : GetPreviewHandleName(representativeMeshId, "Mesh");

            candidates.Add(new PreviewCandidateItem
            {
                Mesh = string.Equals(representativeMeshId, meshId, StringComparison.Ordinal) ? mesh : null,
                MeshId = representativeMeshId,
                ModelGroupId = composite.CompositeAssetId,
                ModelGroupName = groupName,
                ModelGroupKind = composite.CompositeKind,
                ModelGroupMeshIds = meshIds,
                ModelGroupMeshInfos = groupMeshes.ToArray(),
                ModelGroupTransforms = groupMeshes.Select(part => part.TransformMatrix).ToArray(),
                ModelGroupMeshCount = meshIds.Length,
                ModelGroupConfidence = composite.Confidence,
                Label = $"Model group: {groupName} ({meshIds.Length:N0} parts) -> {representativeName}"
            });
        }

        if (candidates.Count <= 1)
        {
            foreach (var groupCandidate in LoadModelGroupCandidatesForMeshAssetIdForPreview(meshId))
            {
                var group = groupCandidate.Group;
                if (string.IsNullOrWhiteSpace(group.GroupId) || seenGroups.Contains(group.GroupId))
                {
                    continue;
                }

                var groupMeshes = FilterActivePreviewModelGroupParts(groupCandidate.Meshes, meshId);
                var meshIds = groupMeshes
                    .Select(item => item.MeshAssetId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToArray();
                if (meshIds.Length < 2)
                {
                    continue;
                }

                seenGroups.Add(group.GroupId);
                var partSignature = string.Join("\u001f", groupMeshes.Select(part => $"{part.MeshAssetId}:{part.RendererAssetId}:{part.SlotIndex}"));
                if (!seenGroupPartSignatures.Add(partSignature))
                {
                    continue;
                }

                var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
                var representativeMeshId = representative?.MeshAssetId ?? meshId;
                var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
                    ? group.GroupName
                    : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                        ? group.RootGameObjectName
                        : GetPreviewHandleName(representativeMeshId, "Model");
                var representativeName = !string.IsNullOrWhiteSpace(representative?.MeshName)
                    ? representative!.MeshName
                    : GetPreviewHandleName(representativeMeshId, "Mesh");

                candidates.Add(new PreviewCandidateItem
                {
                    Mesh = string.Equals(representativeMeshId, meshId, StringComparison.Ordinal) ? mesh : null,
                    MeshId = representativeMeshId,
                    ModelGroupId = group.GroupId,
                    ModelGroupName = groupName,
                    ModelGroupKind = group.GroupKind,
                    ModelGroupMeshIds = meshIds,
                    ModelGroupMeshInfos = groupMeshes.ToArray(),
                    ModelGroupTransforms = groupMeshes.Select(part => part.TransformMatrix).ToArray(),
                    ModelGroupMeshCount = meshIds.Length,
                    ModelGroupConfidence = group.Confidence,
                    Label = $"Model group: {groupName} ({meshIds.Length:N0} parts) -> {representativeName}"
                });
            }
        }

        // Local SerializedFile fallback when SQLite semantic relations are unavailable or still building
        // (e.g. single-file loads or clicking a multi-SMR character mesh before connections finish).
        if (candidates.Count <= 1 && mesh.assetsFile != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryAddLocalSerializedFileModelGroupCandidates(
                mesh,
                meshId,
                candidates,
                seenGroups,
                seenGroupPartSignatures,
                cancellationToken);
        }

        return candidates;
    }

    internal static List<ModelGroupMeshInfo> FilterActivePreviewModelGroupParts(
        IReadOnlyList<ModelGroupMeshInfo> infos,
        string? selectedMeshId = null)
    {
        if (infos == null || infos.Count == 0)
        {
            return new List<ModelGroupMeshInfo>();
        }

        var hasHighConfidenceActive = false;
        var hasExplicitInactiveMarker = false;
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (!string.IsNullOrEmpty(info.ConfidenceReason)
                && info.ConfidenceReason.Contains("(inactive)", StringComparison.OrdinalIgnoreCase))
            {
                hasExplicitInactiveMarker = true;
            }
            else if (info.Confidence >= 80)
            {
                hasHighConfidenceActive = true;
            }
        }

        if (!hasExplicitInactiveMarker && !hasHighConfidenceActive)
        {
            return infos.ToList();
        }

        bool IsInactivePart(ModelGroupMeshInfo info)
        {
            if (!string.IsNullOrEmpty(info.ConfidenceReason)
                && info.ConfidenceReason.Contains("(inactive)", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.IsNullOrEmpty(info.ConfidenceReason)
                && hasHighConfidenceActive
                && info.Confidence > 0
                && info.Confidence <= 40;
        }

        var filtered = new List<ModelGroupMeshInfo>(infos.Count);
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            var isSelected = !string.IsNullOrWhiteSpace(selectedMeshId)
                && string.Equals(info.MeshAssetId, selectedMeshId, StringComparison.Ordinal);
            if (isSelected || !IsInactivePart(info))
            {
                filtered.Add(info);
            }
        }

        return filtered.Count > 0 ? filtered : infos.ToList();
    }

    private static readonly HashSet<ClassIDType> LocalHierarchyReferenceTypes = new()
    {
        ClassIDType.GameObject,
        ClassIDType.Transform,
        ClassIDType.RectTransform,
        ClassIDType.Animator,
        ClassIDType.SkinnedMeshRenderer,
        ClassIDType.MeshRenderer,
        ClassIDType.MeshFilter
    };

    private void EnsureLocalHierarchyObjectsLoadedForFile(
        SerializedFile? sourceFile,
        CancellationToken cancellationToken = default)
    {
        if (sourceFile?.reader == null || !assetsManager.LazyLoading || assetsManager.ProjectIndex == null)
        {
            return;
        }

        // Cap-free, origin-strict hierarchy materialization over 100% of sourceFile.m_Objects sorted by byteStart.
        // Never collides with duplicate fileName entries from different on-disk directories.
        var matchingInfos = CollectOffsetSortedObjectInfos(sourceFile, LocalHierarchyReferenceTypes.Contains);
        if (matchingInfos.Count == 0)
        {
            return;
        }

        using var sharedReader = sourceFile.reader.Clone();
        for (int i = 0; i < matchingInfos.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var info = matchingInfos[i];
            if (sourceFile.TryGetObject(info.m_PathID, out _))
            {
                continue;
            }

            var handle = assetsManager.ProjectIndex.GetHandle(sourceFile, info.m_PathID)
                ?? assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
            if (handle == null || handle.RealObject != null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(handle.OriginalPath)
                && !string.IsNullOrEmpty(sourceFile.originalPath)
                && !IsSameLazySource(handle.OriginalPath, sourceFile.originalPath))
            {
                continue;
            }

            if ((int)handle.Type != info.classID
                || handle.ByteStart != info.byteStart
                || (uint)handle.ByteSize != info.byteSize)
            {
                continue;
            }

            if (handle.SourceFile?.reader == null)
            {
                handle.SourceFile = sourceFile;
            }
            else if (!ReferenceEquals(handle.SourceFile, sourceFile))
            {
                continue;
            }

            try
            {
                assetsManager.ResolveHandle(handle, sharedReader);
            }
            catch
            {
                // Best-effort local hierarchy resolution
            }
        }
    }

    private void EnsureLocalHierarchyObjectsLoadedForMesh(
        Mesh? mesh,
        CancellationToken cancellationToken = default)
    {
        var sourceFile = mesh?.assetsFile;
        if (mesh == null || sourceFile?.reader == null || !assetsManager.LazyLoading || assetsManager.ProjectIndex == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Stream sequentially over 100% of SkinnedMeshRenderers in sourceFile (zero cap, zero retention)
        // to locate only the renderer(s) referencing this mesh, then materialize ONLY the reachable rig
        // connected component/subtree instead of dumping every hierarchy object in the entire file.
        var meshAssetId = AssetHandle.BuildUniqueID(sourceFile, mesh.m_PathID);
        var smrInfos = CollectOffsetSortedObjectInfos(sourceFile, static t => t == ClassIDType.SkinnedMeshRenderer);
        if (smrInfos.Count == 0)
        {
            return;
        }

        var reachablePathIds = new HashSet<long>();
        var matchedSmrPathIds = new List<long>();
        var rootTransformPathIds = new HashSet<long>();

        using var localReader = sourceFile.reader.Clone();

        Transform? ReadTransformForGameObject(GameObject? go, out long animatorPathId)
        {
            animatorPathId = 0;
            if (go?.m_Components == null)
            {
                return null;
            }

            Transform? transform = null;
            for (int c = 0; c < go.m_Components.Length; c++)
            {
                var compPtr = go.m_Components[c];
                if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
                {
                    continue;
                }

                if (sourceFile.ObjectInfoDic == null
                    || !sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                    || compInfo == null)
                {
                    continue;
                }

                var compType = ClassIDTypeHelper.FromClassId(compInfo.classID);
                if (compType == ClassIDType.Animator && animatorPathId == 0)
                {
                    animatorPathId = compPtr.m_PathID;
                }
                else if (transform == null && compType is ClassIDType.Transform or ClassIDType.RectTransform)
                {
                    transform = ReadEphemeralObject(sourceFile, localReader, compInfo, useLightweight: false) as Transform;
                }
            }

            return transform;
        }

        void CollectTransformAncestry(long startTransformPathId)
        {
            var visited = new HashSet<long>();
            long curPathId = startTransformPathId;
            long topTransformPathId = 0;
            long outermostAnimatorTransformPathId = 0;

            for (int depth = 0; curPathId != 0 && depth < 128 && visited.Add(curPathId); depth++)
            {
                var tr = ReadEphemeralLocalObject<Transform>(sourceFile, localReader, curPathId, expectedType: null, useLightweight: false);
                if (tr == null)
                {
                    break;
                }

                reachablePathIds.Add(curPathId);
                topTransformPathId = curPathId;

                if (tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
                {
                    reachablePathIds.Add(tr.m_GameObject.m_PathID);
                    var go = ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, tr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false);
                    if (go?.m_Components != null)
                    {
                        for (int c = 0; c < go.m_Components.Length; c++)
                        {
                            var compPtr = go.m_Components[c];
                            if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
                            {
                                continue;
                            }

                            if (sourceFile.ObjectInfoDic != null
                                && sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                                && compInfo != null
                                && ClassIDTypeHelper.FromClassId(compInfo.classID) == ClassIDType.Animator)
                            {
                                reachablePathIds.Add(compPtr.m_PathID);
                                outermostAnimatorTransformPathId = curPathId;
                            }
                        }
                    }
                }

                if (tr.m_Father == null || tr.m_Father.IsNull || tr.m_Father.m_FileID != 0)
                {
                    break;
                }

                curPathId = tr.m_Father.m_PathID;
            }

            long chosenRoot = outermostAnimatorTransformPathId != 0 ? outermostAnimatorTransformPathId : topTransformPathId;
            if (chosenRoot != 0)
            {
                rootTransformPathIds.Add(chosenRoot);
            }
        }

        for (int i = 0; i < smrInfos.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var info = smrInfos[i];
            if (ReadEphemeralObject(sourceFile, localReader, info, useLightweight: true) is not SkinnedMeshRenderer smr)
            {
                continue;
            }

            if (smr.m_Mesh == null
                || smr.m_Mesh.IsNull
                || !TryPPtrMatchTarget(sourceFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, mesh, meshAssetId))
            {
                continue;
            }

            matchedSmrPathIds.Add(info.m_PathID);
            reachablePathIds.Add(info.m_PathID);

            if (smr.m_GameObject != null && !smr.m_GameObject.IsNull && smr.m_GameObject.m_FileID == 0)
            {
                reachablePathIds.Add(smr.m_GameObject.m_PathID);
                var go = ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, smr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false);
                var goTr = ReadTransformForGameObject(go, out var animPathId);
                if (animPathId != 0)
                {
                    reachablePathIds.Add(animPathId);
                }
                if (goTr != null)
                {
                    CollectTransformAncestry(goTr.m_PathID);
                }
            }

            if (smr.m_RootBone != null && !smr.m_RootBone.IsNull && smr.m_RootBone.m_FileID == 0)
            {
                CollectTransformAncestry(smr.m_RootBone.m_PathID);
            }

            if (smr.m_Bones != null)
            {
                for (int b = 0; b < smr.m_Bones.Length; b++)
                {
                    var bonePtr = smr.m_Bones[b];
                    if (bonePtr != null && !bonePtr.IsNull && bonePtr.m_FileID == 0)
                    {
                        CollectTransformAncestry(bonePtr.m_PathID);
                    }
                }
            }
        }

        if (matchedSmrPathIds.Count == 0)
        {
            return;
        }

        // BFS down only the discovered character/rig root subtrees so intermediate animated nodes and
        // sibling SkinnedMeshRenderers on the same Animator are materialized without touching unrelated scene objects.
        var bfsVisited = new HashSet<long>();
        var queue = new Queue<long>();
        foreach (var rootId in rootTransformPathIds)
        {
            if (bfsVisited.Add(rootId))
            {
                queue.Enqueue(rootId);
            }
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trPathId = queue.Dequeue();
            reachablePathIds.Add(trPathId);

            var tr = ReadEphemeralLocalObject<Transform>(sourceFile, localReader, trPathId, expectedType: null, useLightweight: false);
            if (tr == null)
            {
                continue;
            }

            if (tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
            {
                reachablePathIds.Add(tr.m_GameObject.m_PathID);
                var go = ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, tr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false);
                if (go?.m_Components != null)
                {
                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
                        {
                            continue;
                        }

                        if (sourceFile.ObjectInfoDic != null
                            && sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                            && compInfo != null
                            && LocalHierarchyReferenceTypes.Contains(ClassIDTypeHelper.FromClassId(compInfo.classID)))
                        {
                            reachablePathIds.Add(compPtr.m_PathID);
                        }
                    }
                }
            }

            if (tr.m_Children != null)
            {
                for (int c = 0; c < tr.m_Children.Length; c++)
                {
                    var childPtr = tr.m_Children[c];
                    if (childPtr != null && !childPtr.IsNull && childPtr.m_FileID == 0 && bfsVisited.Add(childPtr.m_PathID))
                    {
                        queue.Enqueue(childPtr.m_PathID);
                    }
                }
            }
        }

        var toMaterialize = new List<ObjectInfo>(reachablePathIds.Count);
        foreach (var pathId in reachablePathIds)
        {
            if (sourceFile.TryGetObject(pathId, out _))
            {
                continue;
            }

            if (sourceFile.ObjectInfoDic != null && sourceFile.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
            {
                toMaterialize.Add(info);
            }
        }

        if (toMaterialize.Count > 1)
        {
            toMaterialize.Sort(static (a, b) => a.byteStart.CompareTo(b.byteStart));
        }

        for (int i = 0; i < toMaterialize.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = toMaterialize[i];
            var handle = assetsManager.ProjectIndex.GetHandle(sourceFile, info.m_PathID)
                ?? assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sourceFile, info.m_PathID));
            if (handle == null || handle.RealObject != null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(handle.OriginalPath)
                && !string.IsNullOrEmpty(sourceFile.originalPath)
                && !IsSameLazySource(handle.OriginalPath, sourceFile.originalPath))
            {
                continue;
            }

            if ((int)handle.Type != info.classID || handle.ByteStart != info.byteStart || (uint)handle.ByteSize != info.byteSize)
            {
                continue;
            }

            if (handle.SourceFile?.reader == null)
            {
                handle.SourceFile = sourceFile;
            }
            else if (!ReferenceEquals(handle.SourceFile, sourceFile))
            {
                continue;
            }

            try
            {
                assetsManager.ResolveHandle(handle, localReader);
            }
            catch
            {
            }
        }

        var resolvedSmrs = new List<SkinnedMeshRenderer>(matchedSmrPathIds.Count);
        for (int i = 0; i < matchedSmrPathIds.Count; i++)
        {
            if (sourceFile.TryGetObject(matchedSmrPathIds[i], out var obj) && obj is SkinnedMeshRenderer resolvedSmr)
            {
                resolvedSmrs.Add(resolvedSmr);
            }
        }

        if (resolvedSmrs.Count > 0)
        {
            lock (previewCacheLock)
            {
                meshSkinnedRenderersCache ??= new WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>();
                meshSkinnedRenderersCache[mesh] = resolvedSmrs;
            }
        }
    }

    private static AssetStudio.Matrix4x4 CreateUnityIdentityMatrix()
    {
        var matrix = new AssetStudio.Matrix4x4();
        matrix.M00 = 1f;
        matrix.M11 = 1f;
        matrix.M22 = 1f;
        matrix.M33 = 1f;
        return matrix;
    }

    private static AssetStudio.Matrix4x4 BuildUnityLocalMatrix(Transform transform)
    {
        return AssetStudio.Matrix4x4.Translate(transform.m_LocalPosition)
            * AssetStudio.Matrix4x4.Rotate(transform.m_LocalRotation)
            * AssetStudio.Matrix4x4.Scale(transform.m_LocalScale);
    }

    private void TryAddLocalSerializedFileModelGroupCandidates(
        Mesh mesh,
        string meshId,
        List<PreviewCandidateItem> candidates,
        HashSet<string> seenGroups,
        HashSet<string> seenGroupPartSignatures,
        CancellationToken cancellationToken = default)
    {
        var sourceFile = mesh.assetsFile;
        if (sourceFile?.reader == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Zero-limit, zero-retention streaming discovery over 100% of SkinnedMeshRenderer and MeshFilter
        // entries in sourceFile. Only walks the connected subtree of the enclosing Animator/root for
        // renderers that actually reference this mesh — never dumps all file hierarchy objects into RAM.
        var candidateInfos = CollectOffsetSortedObjectInfos(
            sourceFile,
            static t => t is ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshFilter);
        if (candidateInfos.Count == 0)
        {
            return;
        }

        var matchedGoPathIds = new List<long>();
        var seenMatchedGos = new HashSet<long>();

        using var localReader = sourceFile.reader.Clone();

        for (int i = 0; i < candidateInfos.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var obj = ReadEphemeralObject(sourceFile, localReader, candidateInfos[i], useLightweight: true);
            if (obj is SkinnedMeshRenderer smr
                && smr.m_Mesh != null
                && !smr.m_Mesh.IsNull
                && TryPPtrMatchTarget(sourceFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, mesh, meshId)
                && smr.m_GameObject != null
                && !smr.m_GameObject.IsNull
                && smr.m_GameObject.m_FileID == 0)
            {
                if (seenMatchedGos.Add(smr.m_GameObject.m_PathID))
                {
                    matchedGoPathIds.Add(smr.m_GameObject.m_PathID);
                }
            }
            else if (obj is MeshFilter mf
                && mf.m_Mesh != null
                && !mf.m_Mesh.IsNull
                && TryPPtrMatchTarget(sourceFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, mesh, meshId)
                && mf.m_GameObject != null
                && !mf.m_GameObject.IsNull
                && mf.m_GameObject.m_FileID == 0)
            {
                if (seenMatchedGos.Add(mf.m_GameObject.m_PathID))
                {
                    matchedGoPathIds.Add(mf.m_GameObject.m_PathID);
                }
            }
        }

        if (matchedGoPathIds.Count == 0)
        {
            return;
        }

        // Resolve enclosing Animator or top-most ancestor root Transform for each matched GameObject.
        var discoveredRoots = new List<(long RootTransformPathId, long RootGoPathId, string RootGoName, long AnimatorPathId, bool IsAnimatorRoot)>();
        var seenRoots = new HashSet<long>();

        for (int m = 0; m < matchedGoPathIds.Count; m++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startGo = ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, matchedGoPathIds[m], ClassIDType.GameObject, useLightweight: false);
            if (startGo?.m_Components == null)
            {
                continue;
            }

            long startTrPathId = 0;
            for (int c = 0; c < startGo.m_Components.Length; c++)
            {
                var compPtr = startGo.m_Components[c];
                if (compPtr != null
                    && !compPtr.IsNull
                    && compPtr.m_FileID == 0
                    && sourceFile.ObjectInfoDic != null
                    && sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                    && compInfo != null
                    && ClassIDTypeHelper.FromClassId(compInfo.classID) is ClassIDType.Transform or ClassIDType.RectTransform)
                {
                    startTrPathId = compPtr.m_PathID;
                    break;
                }
            }

            if (startTrPathId == 0)
            {
                continue;
            }

            long curTrPathId = startTrPathId;
            var visited = new HashSet<long>();
            (long TrId, long GoId, string GoName, long AnimId) bestAnimator = default;
            (long TrId, long GoId, string GoName) topRoot = default;

            for (int depth = 0; curTrPathId != 0 && depth < 128 && visited.Add(curTrPathId); depth++)
            {
                var tr = ReadEphemeralLocalObject<Transform>(sourceFile, localReader, curTrPathId, expectedType: null, useLightweight: false);
                if (tr == null)
                {
                    break;
                }

                long goId = (tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0)
                    ? tr.m_GameObject.m_PathID
                    : 0;
                GameObject? go = goId != 0
                    ? ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, goId, ClassIDType.GameObject, useLightweight: false)
                    : null;
                var goName = go?.m_Name ?? string.Empty;
                topRoot = (curTrPathId, goId, goName);

                if (go?.m_Components != null)
                {
                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr != null
                            && !compPtr.IsNull
                            && compPtr.m_FileID == 0
                            && sourceFile.ObjectInfoDic != null
                            && sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                            && compInfo != null
                            && ClassIDTypeHelper.FromClassId(compInfo.classID) == ClassIDType.Animator)
                        {
                            // Keep walking up so nested Animators pick the enclosing root Animator (matching SemanticGraphService).
                            bestAnimator = (curTrPathId, goId, goName, compPtr.m_PathID);
                            break;
                        }
                    }
                }

                if (tr.m_Father == null || tr.m_Father.IsNull || tr.m_Father.m_FileID != 0)
                {
                    break;
                }

                curTrPathId = tr.m_Father.m_PathID;
            }

            if (bestAnimator.TrId != 0)
            {
                if (seenRoots.Add(bestAnimator.TrId))
                {
                    discoveredRoots.Add((bestAnimator.TrId, bestAnimator.GoId, bestAnimator.GoName ?? string.Empty, bestAnimator.AnimId, true));
                }
            }
            else if (topRoot.TrId != 0)
            {
                if (seenRoots.Add(topRoot.TrId))
                {
                    discoveredRoots.Add((topRoot.TrId, topRoot.GoId, topRoot.GoName ?? string.Empty, 0, false));
                }
            }
        }

        // Prefer Animator roots first, matching previous ordering.
        discoveredRoots.Sort(static (a, b) => b.IsAnimatorRoot.CompareTo(a.IsAnimatorRoot));

        foreach (var root in discoveredRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootGoId = root.RootGoPathId != 0
                ? AssetHandle.BuildUniqueID(sourceFile, root.RootGoPathId)
                : AssetHandle.BuildUniqueID(sourceFile, root.RootTransformPathId);
            var groupId = root.IsAnimatorRoot
                ? $"modelgroup:animator:{AssetHandle.BuildUniqueID(sourceFile, root.AnimatorPathId)}"
                : $"modelgroup:sceneobject:{rootGoId}";
            var groupKind = root.IsAnimatorRoot ? "Animator" : "SceneObject";
            if (seenGroups.Contains(groupId))
            {
                continue;
            }

            var rawParts = new List<ModelGroupMeshInfo>();
            var bfsVisited = new HashSet<long>();
            var queue = new Queue<(long TransformPathId, AssetStudio.Matrix4x4 LocalToRoot, bool ParentActive, bool IsRoot)>();
            queue.Enqueue((root.RootTransformPathId, CreateUnityIdentityMatrix(), true, true));
            bfsVisited.Add(root.RootTransformPathId);
            int slotIndex = 0;

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (trPathId, parentMatrix, parentActive, isRoot) = queue.Dequeue();
                var tr = ReadEphemeralLocalObject<Transform>(sourceFile, localReader, trPathId, expectedType: null, useLightweight: false);
                if (tr == null)
                {
                    continue;
                }

                var currentMatrix = isRoot ? parentMatrix : parentMatrix * BuildUnityLocalMatrix(tr);
                GameObject? go = tr.m_GameObject != null && !tr.m_GameObject.IsNull && tr.m_GameObject.m_FileID == 0
                    ? ReadEphemeralLocalObject<GameObject>(sourceFile, localReader, tr.m_GameObject.m_PathID, ClassIDType.GameObject, useLightweight: false)
                    : null;
                bool effectiveActive = parentActive && (go == null || go.m_IsActive);

                if (go?.m_Components != null)
                {
                    long meshFilterPathId = 0;
                    long meshRendererPathId = 0;
                    for (int c = 0; c < go.m_Components.Length; c++)
                    {
                        var compPtr = go.m_Components[c];
                        if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
                        {
                            continue;
                        }

                        if (sourceFile.ObjectInfoDic == null
                            || !sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                            || compInfo == null)
                        {
                            continue;
                        }

                        var compType = ClassIDTypeHelper.FromClassId(compInfo.classID);
                        if (compType == ClassIDType.SkinnedMeshRenderer)
                        {
                            if (ReadEphemeralObject(sourceFile, localReader, compInfo, useLightweight: true) is SkinnedMeshRenderer smr
                                && smr.m_Mesh != null
                                && !smr.m_Mesh.IsNull)
                            {
                                var partMeshId = smr.m_Mesh.m_FileID == 0
                                    ? AssetHandle.BuildUniqueID(sourceFile, smr.m_Mesh.m_PathID)
                                    : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, smr.m_Mesh, ClassIDType.Mesh);
                                if (!string.IsNullOrWhiteSpace(partMeshId))
                                {
                                    var handle = assetsManager.ProjectIndex?.GetHandle(partMeshId);
                                    var confidence = effectiveActive ? (root.IsAnimatorRoot ? 100 : 85) : 35;
                                    var reason = effectiveActive
                                        ? (root.IsAnimatorRoot ? "Local Animator descendant" : "Local SceneObject descendant")
                                        : "Local hierarchy descendant (inactive)";
                                    rawParts.Add(new ModelGroupMeshInfo(
                                        groupId,
                                        partMeshId,
                                        AssetHandle.BuildUniqueID(sourceFile, compInfo.m_PathID),
                                        "SkinnedMeshRenderer",
                                        AssetHandle.BuildUniqueID(sourceFile, go.m_PathID),
                                        go.m_Name ?? string.Empty,
                                        slotIndex++,
                                        confidence,
                                        reason,
                                        AssetStudio.Modding.SemanticGraphService.MatrixToRowMajorArray(currentMatrix, omitIdentity: true),
                                        handle?.Name ?? (string.Equals(partMeshId, meshId, StringComparison.Ordinal) ? mesh.m_Name ?? string.Empty : string.Empty),
                                        handle?.PathID ?? (string.Equals(partMeshId, meshId, StringComparison.Ordinal) ? mesh.m_PathID : smr.m_Mesh.m_PathID),
                                        handle?.ByteSize ?? 0L,
                                        (int)ClassIDType.Mesh));
                                }
                            }
                        }
                        else if (compType == ClassIDType.MeshFilter && meshFilterPathId == 0)
                        {
                            meshFilterPathId = compPtr.m_PathID;
                        }
                        else if (compType == ClassIDType.MeshRenderer && meshRendererPathId == 0)
                        {
                            meshRendererPathId = compPtr.m_PathID;
                        }
                    }

                    if (meshFilterPathId != 0)
                    {
                        var mf = ReadEphemeralLocalObject<MeshFilter>(sourceFile, localReader, meshFilterPathId, ClassIDType.MeshFilter, useLightweight: false);
                        if (mf?.m_Mesh != null && !mf.m_Mesh.IsNull)
                        {
                            var partMeshId = mf.m_Mesh.m_FileID == 0
                                ? AssetHandle.BuildUniqueID(sourceFile, mf.m_Mesh.m_PathID)
                                : AssetStudio.Modding.SemanticGraphService.GetSemanticAssetIdFromPPtr(sourceFile, mf.m_Mesh, ClassIDType.Mesh);
                            if (!string.IsNullOrWhiteSpace(partMeshId))
                            {
                                var handle = assetsManager.ProjectIndex?.GetHandle(partMeshId);
                                var confidence = effectiveActive ? (root.IsAnimatorRoot ? 90 : 80) : 35;
                                var reason = effectiveActive
                                    ? (root.IsAnimatorRoot ? "Local Animator MeshRenderer descendant" : "Local SceneObject MeshRenderer descendant")
                                    : "Local hierarchy MeshRenderer descendant (inactive)";
                                rawParts.Add(new ModelGroupMeshInfo(
                                    groupId,
                                    partMeshId,
                                    meshRendererPathId != 0 ? AssetHandle.BuildUniqueID(sourceFile, meshRendererPathId) : string.Empty,
                                    "MeshRenderer",
                                    AssetHandle.BuildUniqueID(sourceFile, go.m_PathID),
                                    go.m_Name ?? string.Empty,
                                    slotIndex++,
                                    confidence,
                                    reason,
                                    AssetStudio.Modding.SemanticGraphService.MatrixToRowMajorArray(currentMatrix, omitIdentity: true),
                                    handle?.Name ?? (string.Equals(partMeshId, meshId, StringComparison.Ordinal) ? mesh.m_Name ?? string.Empty : string.Empty),
                                    handle?.PathID ?? (string.Equals(partMeshId, meshId, StringComparison.Ordinal) ? mesh.m_PathID : mf.m_Mesh.m_PathID),
                                    handle?.ByteSize ?? 0L,
                                    (int)ClassIDType.Mesh));
                            }
                        }
                    }
                }

                if (tr.m_Children != null)
                {
                    for (int c = 0; c < tr.m_Children.Length; c++)
                    {
                        var childPtr = tr.m_Children[c];
                        if (childPtr != null && !childPtr.IsNull && childPtr.m_FileID == 0 && bfsVisited.Add(childPtr.m_PathID))
                        {
                            queue.Enqueue((childPtr.m_PathID, currentMatrix, effectiveActive, false));
                        }
                    }
                }
            }

            if (rawParts.Count < 2 || !rawParts.Any(p => string.Equals(p.MeshAssetId, meshId, StringComparison.Ordinal)))
            {
                continue;
            }

            var groupMeshes = FilterActivePreviewModelGroupParts(rawParts, meshId);
            var meshIds = groupMeshes
                .Select(item => item.MeshAssetId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
            if (meshIds.Length < 2)
            {
                continue;
            }

            seenGroups.Add(groupId);
            var partSignature = string.Join("\u001f", groupMeshes.Select(part => $"{part.MeshAssetId}:{part.RendererAssetId}:{part.SlotIndex}"));
            if (!seenGroupPartSignatures.Add(partSignature))
            {
                continue;
            }

            var representative = SelectRepresentativeModelGroupMesh(groupMeshes);
            var representativeMeshId = representative?.MeshAssetId ?? meshId;
            var groupName = !string.IsNullOrWhiteSpace(root.RootGoName)
                ? root.RootGoName
                : GetPreviewHandleName(representativeMeshId, "Model");
            var representativeName = !string.IsNullOrWhiteSpace(representative?.MeshName)
                ? representative!.MeshName
                : GetPreviewHandleName(representativeMeshId, "Mesh");
            var groupConfidence = groupMeshes.Max(p => p.Confidence);

            candidates.Add(new PreviewCandidateItem
            {
                Mesh = string.Equals(representativeMeshId, meshId, StringComparison.Ordinal) ? mesh : null,
                MeshId = representativeMeshId,
                ModelGroupId = groupId,
                ModelGroupName = groupName,
                ModelGroupKind = groupKind,
                ModelGroupMeshIds = meshIds,
                ModelGroupMeshInfos = groupMeshes.ToArray(),
                ModelGroupTransforms = groupMeshes.Select(part => part.TransformMatrix).ToArray(),
                ModelGroupMeshCount = meshIds.Length,
                ModelGroupConfidence = groupConfidence,
                Label = $"Model group: {groupName} ({meshIds.Length:N0} parts) -> {representativeName}"
            });
        }
    }

    private PreviewCandidateItem? SelectMeshPreviewCandidate(
        Mesh mesh,
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        bool preferModelGroup)
    {
        return SelectBestMeshPreviewCandidate(mesh, candidates, selectedCandidate, preferModelGroup);
    }

    private static readonly HashSet<string> GiantSceneContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SceneRoot", "Scene", "Level", "LevelRoot", "Environment", "Env",
        "World", "Terrain", "Map", "Geometry", "Static", "StaticGeometry",
        "Props", "Decor", "Scenery", "Background", "Lighting", "Stage",
        "Architecture", "Objects", "Prefabs", "Root"
    };

    private static bool IsGiantSceneContainerName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        return trimmed.StartsWith("Combined Mesh", StringComparison.OrdinalIgnoreCase)
            || GiantSceneContainerNames.Contains(trimmed);
    }

    internal static PreviewCandidateItem? SelectBestMeshPreviewCandidate(
        Mesh mesh,
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        bool preferModelGroup)
    {
        if (selectedCandidate != null)
        {
            var selected = candidates.FirstOrDefault(candidate =>
                selectedCandidate.IsModelGroup
                    ? string.Equals(candidate.ModelGroupId, selectedCandidate.ModelGroupId, StringComparison.Ordinal)
                    : !candidate.IsModelGroup
                        && (AreSamePreviewObject(candidate.Mesh, selectedCandidate.Mesh)
                            || (!string.IsNullOrWhiteSpace(selectedCandidate.MeshId)
                                && string.Equals(candidate.MeshId, selectedCandidate.MeshId, StringComparison.Ordinal))));
            if (selected != null)
            {
                return selected;
            }
        }

        // Auto-select compact high-confidence Animator groups (2..64 parts, covering multi-link chains)
        // and compact high-confidence SceneObject prop/armor assemblies (2..16 parts), while NEVER
        // hijacking Combined Mesh* or giant/root scene containers.
        var isCombinedSceneMesh = mesh?.m_Name != null
            && mesh.m_Name.StartsWith("Combined Mesh", StringComparison.OrdinalIgnoreCase);
        if (preferModelGroup && !isCombinedSceneMesh)
        {
            static int EffectivePartCount(PreviewCandidateItem c) =>
                Math.Max(c.ModelGroupMeshCount, Math.Max(c.ModelGroupMeshIds.Count, c.ModelGroupMeshInfos.Count));

            static bool IsAnimatorGroup(PreviewCandidateItem c) =>
                string.Equals(c.ModelGroupKind, "Animator", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(c.ModelGroupId)
                    && !c.ModelGroupId.Contains(":sceneobject:", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(c.ModelGroupKind));

            var animatorGroup = candidates.FirstOrDefault(candidate =>
            {
                var partCount = EffectivePartCount(candidate);
                return candidate.IsModelGroup
                    && partCount >= 2
                    && partCount <= 64
                    && candidate.ModelGroupConfidence >= 80
                    && IsAnimatorGroup(candidate);
            });
            if (animatorGroup != null)
            {
                return animatorGroup;
            }

            var sceneObjectGroup = candidates.FirstOrDefault(candidate =>
            {
                var partCount = EffectivePartCount(candidate);
                if (!candidate.IsModelGroup
                    || partCount < 2
                    || partCount > 16
                    || candidate.ModelGroupConfidence < 80
                    || IsGiantSceneContainerName(candidate.ModelGroupName))
                {
                    return false;
                }

                if (candidate.ModelGroupMeshInfos.Any(part =>
                    !string.IsNullOrWhiteSpace(part.MeshName)
                    && part.MeshName.StartsWith("Combined Mesh", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                return true;
            });
            if (sceneObjectGroup != null)
            {
                return sceneObjectGroup;
            }
        }

        return candidates.FirstOrDefault(candidate => !candidate.IsModelGroup && AreSamePreviewObject(candidate.Mesh, mesh))
            ?? candidates.FirstOrDefault(candidate => !candidate.IsModelGroup)
            ?? candidates.FirstOrDefault();
    }

    private List<CompositeAssetInfo> LoadCompositeAssetsForMeshForPreview(string meshId)
    {
        if (!assetsManager.LazyLoading || currentScanResult == null || string.IsNullOrWhiteSpace(meshId))
        {
            return new List<CompositeAssetInfo>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new List<CompositeAssetInfo>();
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadCompositeAssetsForMesh(folderPath, signature, meshId);
    }

    private List<ModelGroupCandidateInfo> LoadModelGroupCandidatesForMeshAssetIdForPreview(string meshId)
    {
        if (!assetsManager.LazyLoading || currentScanResult == null || string.IsNullOrWhiteSpace(meshId))
        {
            return new List<ModelGroupCandidateInfo>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<ModelGroupCandidateInfo>();
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadModelGroupCandidatesForMeshAssetId(folderPath, signature, meshId);
    }

    private Dictionary<string, List<ModelGroupInfo>> LoadModelGroupsByAvatarIdsForPreview(IReadOnlyList<string> avatarIds)
    {
        var result = new Dictionary<string, List<ModelGroupInfo>>(StringComparer.Ordinal);
        if (!assetsManager.LazyLoading || currentScanResult == null || avatarIds.Count == 0)
        {
            return result;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return result;
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        foreach (var avatarId in avatarIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            var groups = _sqliteCache.LoadModelGroupsForAvatarAssetId(folderPath, signature, avatarId);
            if (groups.Count > 0)
            {
                result[avatarId] = groups;
            }
        }

        return result;
    }

    private List<ModelGroupMeshInfo> LoadModelGroupMeshesForPreview(string groupId)
    {
        if (!assetsManager.LazyLoading || currentScanResult == null || string.IsNullOrWhiteSpace(groupId))
        {
            return new List<ModelGroupMeshInfo>();
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return new List<ModelGroupMeshInfo>();
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadModelGroupMeshes(folderPath, signature, groupId);
    }

    private ModelGroupInfo? LoadModelGroupByIdForPreview(string groupId)
    {
        if (!assetsManager.LazyLoading || currentScanResult == null || string.IsNullOrWhiteSpace(groupId))
        {
            return null;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (!CanUseLazySemanticRelationCache(folderPath))
        {
            return null;
        }

        var signature = _sqliteCache.GetFolderSignature(currentScanResult);
        return _sqliteCache.LoadModelGroupById(folderPath, signature, groupId);
    }

    internal static bool IsOverlayOrAuxiliaryModelGroupMesh(ModelGroupMeshInfo? mesh)
    {
        if (mesh == null)
        {
            return false;
        }

        return IsOverlayOrAuxiliaryMeshName(mesh.MeshName)
            || IsOverlayOrAuxiliaryMeshName(mesh.GameObjectName);
    }

    internal static bool IsOverlayOrAuxiliaryMeshName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Contains("Decal", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Shadow", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Outline", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Effect", StringComparison.OrdinalIgnoreCase);
    }

    internal static ModelGroupMeshInfo? SelectRepresentativeModelGroupMesh(IReadOnlyList<ModelGroupMeshInfo> meshes)
    {
        if (meshes == null || meshes.Count == 0)
        {
            return null;
        }

        return meshes
            .Where(mesh => !string.IsNullOrWhiteSpace(mesh.MeshAssetId))
            .OrderByDescending(mesh => mesh.Confidence)
            .ThenBy(mesh => IsOverlayOrAuxiliaryModelGroupMesh(mesh) ? 1 : 0)
            .ThenByDescending(mesh => mesh.MeshByteSize)
            .ThenBy(mesh => mesh.SlotIndex)
            .FirstOrDefault();
    }

    private List<Mesh> ResolveModelGroupMeshesForPreview(PreviewCandidateItem candidate, CancellationToken token)
    {
        if (candidate.ModelGroupMeshes.Count > 0)
        {
            return candidate.ModelGroupMeshes.ToList();
        }

        var meshIds = candidate.ModelGroupMeshInfos.Count > 0
            ? candidate.ModelGroupMeshInfos
                .Select(mesh => mesh.MeshAssetId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray()
            : candidate.ModelGroupMeshIds;
        if (meshIds.Count == 0 && !string.IsNullOrWhiteSpace(candidate.ModelGroupId))
        {
            meshIds = LoadModelGroupMeshesForPreview(candidate.ModelGroupId)
                .Select(mesh => mesh.MeshAssetId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
        }

        // Batch-resolve distinct mesh IDs grouped by source file path so each .assets file loads once.
        var resolvedById = new Dictionary<string, Mesh>(StringComparer.Ordinal);
        var handlesToResolve = new List<(string MeshId, AssetHandle Handle, string SourceKey)>();
        foreach (var distinctId in meshIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            var handle = assetsManager.ProjectIndex.GetHandle(distinctId);
            if (handle == null)
            {
                continue;
            }

            if (handle.RealObject is Mesh existingMesh)
            {
                resolvedById[distinctId] = existingMesh;
            }
            else
            {
                var sourceKey = ResolveLazyHandleSourcePath(handle) ?? handle.SerializedFileName ?? string.Empty;
                handlesToResolve.Add((distinctId, handle, sourceKey));
            }
        }

        foreach (var group in handlesToResolve.GroupBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in group)
            {
                token.ThrowIfCancellationRequested();
                if (ResolveSemanticRelationHandleForPreview(item.Handle) is Mesh mesh)
                {
                    resolvedById[item.MeshId] = mesh;
                }
            }
        }

        var result = new List<Mesh>(meshIds.Count);
        foreach (var meshId in meshIds)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(meshId) && resolvedById.TryGetValue(meshId, out var mesh))
            {
                result.Add(mesh);
            }
        }

        return result;
    }

    private IReadOnlyList<float[]?> ResolveModelGroupTransformsForPreview(PreviewCandidateItem candidate, int expectedCount)
    {
        if (candidate.ModelGroupTransforms.Count > 0)
        {
            return candidate.ModelGroupTransforms;
        }

        if (candidate.ModelGroupMeshInfos.Count > 0)
        {
            return candidate.ModelGroupMeshInfos.Select(mesh => mesh.TransformMatrix).ToArray();
        }

        if (!string.IsNullOrWhiteSpace(candidate.ModelGroupId))
        {
            var groupMeshes = LoadModelGroupMeshesForPreview(candidate.ModelGroupId);
            if (groupMeshes.Count > 0)
            {
                return groupMeshes.Select(mesh => mesh.TransformMatrix).ToArray();
            }
        }

        return expectedCount > 0
            ? Enumerable.Repeat<float[]?>(null, expectedCount).ToArray()
            : Array.Empty<float[]?>();
    }

    private void PreviewModelGroupCandidate(PreviewCandidateItem candidate)
    {
        var meshes = candidate.ModelGroupMeshes.Count > 0
            ? candidate.ModelGroupMeshes.ToList()
            : ResolveModelGroupMeshesForPreview(candidate, CancellationToken.None);
        var transforms = ResolveModelGroupTransformsForPreview(candidate, meshes.Count);
        if (meshes.Count == 0 && candidate.Mesh != null)
        {
            meshes.Add(candidate.Mesh);
            transforms = new float[]?[] { null };
        }

        if (meshes.Count == 0)
        {
            StatusStripUpdate("Model group preview: no mesh parts were resolved from saved connections.");
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var meshPreviewId);
        var localAssetItem = AssetListDataGrid.SelectedItem as AssetItem;
        var includeMeshInfo = ViewModel.Options.DisplayInfo;
        PreviewSession.ActivateSurface(
            ViewModels.PreviewSurfaceKind.Mesh3D,
            localAssetItem,
            isLoading: true,
            loadingStatusText: $"Preparing model group preview ({meshes.Count:N0} parts)...");
        PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Preparing model group preview ({meshes.Count:N0} parts)...");
        if (includeMeshInfo)
        {
            SetPreviewInfoOverlay("Loading model group details...");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                foreach (var mesh in meshes)
                {
                    token.ThrowIfCancellationRequested();
                    mesh.EnsureProcessed();
                }

                var quickInfoText = includeMeshInfo
                    ? FormatModelGroupPreviewSummary(candidate, meshes, localAssetItem, null) + Environment.NewLine + "Loading material details..."
                    : string.Empty;

                var initialParts = new List<Services.UnifiedMeshPartInput>(meshes.Count);
                var initialBlendWeightsByPart = new float[]?[meshes.Count];
                for (int p = 0; p < meshes.Count; p++)
                {
                    var partTransform = p < transforms.Count ? transforms[p] : null;
                    var partInfo = p < candidate.ModelGroupMeshInfos.Count ? candidate.ModelGroupMeshInfos[p] : null;
                    var partWeights = TryFindInMemoryBlendShapeWeights(meshes[p]);
                    initialBlendWeightsByPart[p] = partWeights;
                    initialParts.Add(new Services.UnifiedMeshPartInput
                    {
                        Mesh = meshes[p],
                        WorldMatrix = Services.UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(partTransform),
                        Name = !string.IsNullOrWhiteSpace(partInfo?.GameObjectName) ? partInfo!.GameObjectName : (meshes[p].m_Name ?? $"Part_{p}"),
                        SourceFileName = meshes[p].assetsFile?.fileName ?? string.Empty,
                        SubMeshSurfaces = Array.Empty<AssetStudio.Models.Scene3DResolvedSurface>(),
                        InitialBlendShapeWeights = partWeights
                    });
                }

                var initialSnapshot = Services.UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                    initialParts,
                    candidate.ModelGroupName);

                Dispatcher.UIThread.Post(() =>
                {
                    if (meshPreviewId != texturePreviewIdCounter)
                    {
                        return;
                    }

                    if (GLPreviewControl != null)
                    {
                        currentPreviewMesh = candidate.Mesh ?? meshes[0];
                        _activeMeshBadgePreviewId = meshPreviewId;
                        _activeMeshBadgeSourceKind = "model-group";
                        _activeMeshGeometryFromCache = false;
                        _activeMeshMaterialsLoading = true;
                        UpdatePreviewCacheBadge(fromCache: false, sourceKind: "model-group", materialsLoading: true);
                        GLPreviewControl.LoadUnifiedAssetScene(initialSnapshot);
                        AttachInteractiveBlendShapes(initialSnapshot, initialParts, preserveMatchingWeights: false);
                        GLPreviewControl.IsVisible = true;
                        ShowPreviewGeometryControls(showBoneControls: false);
                        GLPreviewControl.Focus();
                    }

                    if (includeMeshInfo)
                    {
                        SetPreviewInfoOverlay(quickInfoText);
                    }

                    StatusStripUpdate($"OpenGL PBR Preview | Model group loaded ({meshes.Count:N0} parts) | Loading materials...");
                });

                var cacheFolder = GetCurrentCacheFolderPath();
                var scanResult = currentScanResult;
                string? cacheSignature = scanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && System.IO.Directory.Exists(cacheFolder)
                    ? _sqliteCache.GetFolderSignature(scanResult)
                    : null;

                // Resolve full PBR materials per part (exact same unified resolver as Scene 3D & Single Mesh!)
                var pbrParts = new List<Services.UnifiedMeshPartInput>(meshes.Count);
                var allSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
                var allMaterialNames = new List<string>();

                for (var partIdx = 0; partIdx < meshes.Count; partIdx++)
                {
                    if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                    {
                        return;
                    }

                    var mesh = meshes[partIdx];
                    var partInfo = partIdx < candidate.ModelGroupMeshInfos.Count
                        ? candidate.ModelGroupMeshInfos[partIdx]
                        : null;
                    var partRendererId = partInfo?.RendererAssetId;
                    var partGameObjectName = partInfo?.GameObjectName;
                    var partTransform = partIdx < transforms.Count ? transforms[partIdx] : null;
                    var resolvedPartSlots = TryLoadResolvedMeshMaterialsForPreview(mesh, partRendererId);
                    var partSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();

                    if (resolvedPartSlots.Count > 0)
                    {
                        var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedPartSlots.Count);
                        foreach (var slot in resolvedPartSlots)
                        {
                            if (slot.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(slot.SubMeshIndex))
                            {
                                bySubMesh[slot.SubMeshIndex] = slot;
                            }
                        }

                        var slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, resolvedPartSlots.Max(s => s.SubMeshIndex) + 1);
                        if (slotCount <= 0 && mesh.m_Indices?.Count > 0)
                        {
                            slotCount = 1;
                        }

                        for (var s = 0; s < slotCount; s++)
                        {
                            if (bySubMesh.TryGetValue(s, out var resolved))
                            {
                                var surf = BuildUnifiedPbrSurfaceFromResolvedSlot(
                                    resolved,
                                    cacheFolder,
                                    cacheSignature,
                                    partGameObjectName ?? mesh.m_Name);
                                partSurfaces.Add(surf);
                                allSurfaces.Add(surf);
                                if (!string.IsNullOrWhiteSpace(surf.MaterialName))
                                {
                                    allMaterialNames.Add(surf.MaterialName);
                                }
                            }
                            else
                            {
                                var fallbackSurf = new AssetStudio.Models.Scene3DResolvedSurface(
                                    BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                                    TextureAssetId: string.Empty,
                                    UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                                    PreserveAlpha: false,
                                    MaterialName: string.Empty,
                                    ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback);
                                partSurfaces.Add(fallbackSurf);
                                allSurfaces.Add(fallbackSurf);
                            }
                        }
                    }
                    else
                    {
                        var materials = FindMaterialsForMeshPreview(mesh, partRendererId, token);
                        if (!materials.Any(m => m != null))
                        {
                            EnsureMeshPreviewDependenciesLoaded(mesh, token);
                            materials = FindMaterialsForMeshPreview(mesh, partRendererId, token);
                        }

                        var slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, materials.Count);
                        if (slotCount <= 0 && mesh.m_Indices?.Count > 0)
                        {
                            slotCount = 1;
                        }

                        for (var s = 0; s < slotCount; s++)
                        {
                            var mat = s < materials.Count ? materials[s] : null;
                            if (mat != null)
                            {
                                var surf = ResolveUnifiedPbrSurfaceForMaterial(
                                    mat,
                                    cacheFolder,
                                    cacheSignature,
                                    partGameObjectName ?? mesh.m_Name);
                                partSurfaces.Add(surf);
                                allSurfaces.Add(surf);
                                if (!string.IsNullOrWhiteSpace(surf.MaterialName))
                                {
                                    allMaterialNames.Add(surf.MaterialName);
                                }
                            }
                            else
                            {
                                var fallbackSurf = new AssetStudio.Models.Scene3DResolvedSurface(
                                    BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                                    TextureAssetId: string.Empty,
                                    UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                                    PreserveAlpha: false,
                                    MaterialName: string.Empty,
                                    ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback);
                                partSurfaces.Add(fallbackSurf);
                                allSurfaces.Add(fallbackSurf);
                            }
                        }
                    }

                    pbrParts.Add(new Services.UnifiedMeshPartInput
                    {
                        Mesh = mesh,
                        WorldMatrix = Services.UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(partTransform),
                        Name = !string.IsNullOrWhiteSpace(partGameObjectName) ? partGameObjectName : (mesh.m_Name ?? $"Part_{partIdx}"),
                        SourceFileName = mesh.assetsFile?.fileName ?? string.Empty,
                        SubMeshSurfaces = partSurfaces,
                        InitialBlendShapeWeights = initialBlendWeightsByPart[partIdx]
                    });
                }

                if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                {
                    return;
                }

                var pbrSnapshot = Services.UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                    pbrParts,
                    candidate.ModelGroupName);

                SetActivePreviewDependencyFiles(meshes.Cast<AssetStudio.Object?>().ToArray());

                var hasTextures = pbrSnapshot.UniqueTextureCount > 0;
                var infoText = includeMeshInfo
                    ? FormatModelGroupPreviewSummaryWithNames(candidate, meshes, localAssetItem, allMaterialNames)
                    : string.Empty;
                var loadedSnapshotReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                        {
                            return;
                        }

                        if (GLPreviewControl != null)
                        {
                            GLPreviewControl.LoadUnifiedAssetScene(pbrSnapshot, preserveCamera: true);
                            AttachInteractiveBlendShapes(pbrSnapshot, pbrParts, preserveMatchingWeights: true);
                            GLPreviewControl.IsVisible = true;
                            BuildMeshMaterialControlsFromUnifiedSurfaces(allSurfaces);
                            ShowPreviewGeometryControls(showBoneControls: false);
                            GLPreviewControl.Focus();
                        }

                        if (includeMeshInfo)
                        {
                            SetPreviewInfoOverlay(infoText);
                        }

                        _activeMeshMaterialsLoading = false;
                        PreviewSession.IsLoading = false;
                        UpdatePreviewCacheBadge(
                            fromCache: _activeMeshGeometryFromCache,
                            sourceKind: _activeMeshBadgeSourceKind ?? "model-group",
                            materialsLoading: false);

                        StatusStripUpdate(hasTextures
                            ? $"OpenGL PBR Preview | Model group: {candidate.ModelGroupName} | Parts: {meshes.Count:N0} | {pbrSnapshot.UniqueTextureCount} PBR texture(s)"
                            : $"OpenGL PBR Preview | Model group: {candidate.ModelGroupName} | Parts: {meshes.Count:N0} | No textures found");
                    }
                    finally
                    {
                        loadedSnapshotReady.TrySetResult(true);
                    }
                });

                if (hasTextures)
                {
                    try
                    {
                        await loadedSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }

                    if (IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                    {
                        StreamSnapshotTexturesToGpu(
                            pbrSnapshot,
                            shouldCancel: () => IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, meshPreviewId, token));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Model group preview failed for {candidate.ModelGroupName}: {ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                    {
                        _activeMeshMaterialsLoading = false;
                        PreviewSession.IsLoading = false;
                        ClearPreviewCacheBadge();
                        StatusStripUpdate($"Model group preview error: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private string FormatModelGroupPreviewSummaryWithNames(
        PreviewCandidateItem candidate,
        IReadOnlyList<Mesh> meshes,
        AssetItem? item,
        IReadOnlyList<string> materialNames)
    {
        var sb = new StringBuilder();
        var groupName = !string.IsNullOrWhiteSpace(candidate.ModelGroupName)
            ? candidate.ModelGroupName
            : "Model group";
        sb.AppendLine($"Model Group: {groupName}");
        sb.AppendLine("==================================================");
        if (item != null)
        {
            sb.AppendLine($"Selected Asset: {item.Name} (PathID: {item.PathID})");
        }
        var kind = !string.IsNullOrWhiteSpace(candidate.ModelGroupKind)
            ? candidate.ModelGroupKind
            : (candidate.ModelGroupId.Contains(":sceneobject:", StringComparison.OrdinalIgnoreCase) ? "SceneObject" : "Animator");
        sb.AppendLine($"Group Kind: {kind}");
        sb.AppendLine($"Parts: {meshes.Count}");
        sb.AppendLine($"Confidence: {candidate.ModelGroupConfidence}");

        var vertexTotal = meshes.Sum(mesh => Math.Max(0, mesh.m_VertexCount));
        var indexTotal = meshes.Sum(mesh => mesh.m_Indices?.Count ?? 0);
        sb.AppendLine($"Vertex Count: {vertexTotal:N0}");
        sb.AppendLine($"Index Count: {indexTotal:N0}");

        var distinctNames = materialNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        sb.AppendLine($"Material Slots: {materialNames.Count} ({distinctNames.Count} unique)");
        foreach (var matName in distinctNames.Take(16))
        {
            sb.AppendLine($"  - {matName}");
        }

        sb.AppendLine();
        sb.AppendLine("Mesh Parts:");
        foreach (var mesh in meshes.Take(24))
        {
            sb.AppendLine($"  - {mesh.m_Name} (PathID: {mesh.m_PathID}, Submeshes: {mesh.m_SubMeshes?.Length ?? 0})");
        }
        if (meshes.Count > 24)
        {
            sb.AppendLine($"  ... {meshes.Count - 24:N0} more");
        }

        return sb.ToString();
    }

    private string FormatModelGroupPreviewSummary(
        PreviewCandidateItem candidate,
        IReadOnlyList<Mesh> meshes,
        AssetItem? item,
        IReadOnlyList<Material?>? materials)
    {
        var sb = new StringBuilder();
        var groupName = !string.IsNullOrWhiteSpace(candidate.ModelGroupName)
            ? candidate.ModelGroupName
            : "Model group";
        sb.AppendLine($"Model Group: {groupName}");
        sb.AppendLine("==================================================");
        if (item != null)
        {
            sb.AppendLine($"Selected Asset: {item.Name} (PathID: {item.PathID})");
        }
        sb.AppendLine($"Group Kind: {(candidate.ModelGroupId.Contains(":sceneobject:", StringComparison.OrdinalIgnoreCase) ? "SceneObject" : "Animator")}");
        sb.AppendLine($"Parts: {meshes.Count}");
        sb.AppendLine($"Confidence: {candidate.ModelGroupConfidence}");

        var vertexTotal = meshes.Sum(mesh => Math.Max(0, mesh.m_VertexCount));
        var indexTotal = meshes.Sum(mesh => mesh.m_Indices?.Count ?? 0);
        sb.AppendLine($"Vertex Count: {vertexTotal:N0}");
        sb.AppendLine($"Index Count: {indexTotal:N0}");

        if (materials != null)
        {
            sb.AppendLine($"Material Slots: {materials.Count}");
            foreach (var material in materials.Where(material => material != null).Take(16))
            {
                sb.AppendLine($"  - {material!.m_Name} (PathID: {material.m_PathID})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Mesh Parts:");
        foreach (var mesh in meshes.Take(24))
        {
            sb.AppendLine($"  - {mesh.m_Name} (PathID: {mesh.m_PathID}, Submeshes: {mesh.m_SubMeshes?.Length ?? 0})");
        }
        if (meshes.Count > 24)
        {
            sb.AppendLine($"  ... {meshes.Count - 24:N0} more");
        }

        return sb.ToString();
    }

    private void UpdateModelGroupToggleContext(
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? activeCandidate,
        int explicitAvailablePartCount = 0,
        int hiddenInactivePartCount = 0,
        int totalInactivePartCount = 0)
    {
        static int GetPartCount(PreviewCandidateItem? item)
        {
            if (item == null || !item.IsModelGroup)
            {
                return 0;
            }

            return Math.Max(
                item.ModelGroupMeshCount,
                Math.Max(
                    item.ModelGroupMeshInfos.Count,
                    Math.Max(item.ModelGroupMeshIds.Count, item.ModelGroupMeshes.Count)));
        }

        var activeGroupParts = GetPartCount(activeCandidate);
        var bestGroupParts = Math.Max(explicitAvailablePartCount, activeGroupParts);
        if (candidates != null)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var count = GetPartCount(c);
                if (count > bestGroupParts)
                {
                    bestGroupParts = count;
                }
            }
        }

        var displayParts = explicitAvailablePartCount > 0
            ? explicitAvailablePartCount
            : (activeGroupParts > 1 ? activeGroupParts : bestGroupParts);
        var effectiveTotalParts = displayParts + Math.Max(0, hiddenInactivePartCount);
        MeshPreview.SetModelGroupContext(
            hasMultiPartGroup: displayParts > 1 || effectiveTotalParts > 1,
            partCount: displayParts,
            hiddenInactivePartCount: hiddenInactivePartCount,
            totalInactivePartCount: totalInactivePartCount);
    }

    private static List<ModelGroupMeshInfo> DeduplicateModelGroupMeshInfos(IReadOnlyList<ModelGroupMeshInfo> infos)
    {
        if (infos == null || infos.Count == 0)
        {
            return new List<ModelGroupMeshInfo>();
        }

        var result = new List<ModelGroupMeshInfo>(infos.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (string.IsNullOrWhiteSpace(info.MeshAssetId))
            {
                continue;
            }

            string key;
            if (!string.IsNullOrWhiteSpace(info.RendererAssetId))
            {
                key = $"{info.MeshAssetId}\u001f{info.RendererAssetId}";
            }
            else if (!string.IsNullOrWhiteSpace(info.GameObjectAssetId))
            {
                key = $"{info.MeshAssetId}\u001fgo:{info.GameObjectAssetId}\u001f{info.SlotIndex}";
            }
            else
            {
                key = $"{info.MeshAssetId}\u001fslot:{i}:{info.GameObjectName}";
            }

            if (seen.Add(key))
            {
                result.Add(info);
            }
        }

        return result;
    }

    private List<ModelGroupMeshInfo> FilterModelGroupPartsWithPartFilterService(
        IReadOnlyList<ModelGroupMeshInfo> infos,
        string? selectedMeshId,
        bool includeInactiveParts,
        out int hiddenInactivePartCount,
        out int totalInactivePartCount)
    {
        hiddenInactivePartCount = 0;
        totalInactivePartCount = 0;

        if (infos == null || infos.Count == 0)
        {
            return new List<ModelGroupMeshInfo>();
        }

        var hasHighConfidenceActive = false;
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if ((string.IsNullOrEmpty(info.ConfidenceReason)
                    || !info.ConfidenceReason.Contains("(inactive)", StringComparison.OrdinalIgnoreCase))
                && info.Confidence >= 80)
            {
                hasHighConfidenceActive = true;
                break;
            }
        }

        bool IsPartInactiveOrDisabled(ModelGroupMeshInfo info)
        {
            // 1. Live Unity hierarchy / renderer check via AnimationTargetPartFilterService when loaded in memory.
            if (!string.IsNullOrWhiteSpace(info.RendererAssetId)
                && assetsManager.ProjectIndex?.GetHandle(info.RendererAssetId)?.RealObject is Renderer liveRenderer)
            {
                return !_animationTargetPartFilterService.IsRendererEligible(
                    liveRenderer,
                    rootTransform: null,
                    options: AnimationTargetPartFilterOptions.Default,
                    out _,
                    out _);
            }

            if (!string.IsNullOrWhiteSpace(info.GameObjectAssetId)
                && assetsManager.ProjectIndex?.GetHandle(info.GameObjectAssetId)?.RealObject is GameObject liveGo)
            {
                return !_animationTargetPartFilterService.IsGameObjectActiveInHierarchy(liveGo, stopAtRoot: null);
            }

            // 2. Indexed metadata fallback for lazy unloaded parts.
            if (!string.IsNullOrEmpty(info.ConfidenceReason)
                && info.ConfidenceReason.Contains("(inactive)", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.IsNullOrEmpty(info.ConfidenceReason)
                && hasHighConfidenceActive
                && info.Confidence > 0
                && info.Confidence <= 40;
        }

        var activeParts = new List<ModelGroupMeshInfo>(infos.Count);
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            var isInactive = IsPartInactiveOrDisabled(info);
            if (isInactive)
            {
                totalInactivePartCount++;
            }

            var isExplicitSelected = !string.IsNullOrWhiteSpace(selectedMeshId)
                && string.Equals(info.MeshAssetId, selectedMeshId, StringComparison.Ordinal);

            if (!isInactive || includeInactiveParts || (isExplicitSelected && infos.Count == 1))
            {
                activeParts.Add(info);
            }
        }

        // Safe fallback: if filtering excluded 100% of parts (e.g. a prefab whose root itself is saved inactive),
        // automatically include all parts so the user never gets an empty preview.
        if (activeParts.Count == 0 && infos.Count > 0)
        {
            hiddenInactivePartCount = 0;
            return infos.ToList();
        }

        hiddenInactivePartCount = includeInactiveParts
            ? 0
            : Math.Max(0, infos.Count - activeParts.Count);
        return activeParts;
    }

    private List<MeshPreviewControl.AvatarPreviewPartSpec> BuildCompositeAvatarPartSpecsForCandidate(
        Avatar? avatar,
        Services.AvatarDefaultSkeletonData defaultSkeleton,
        PreviewCandidateItem? candidate,
        Mesh? fallbackMesh,
        bool includeAllGroupParts,
        CancellationToken token,
        out Mesh? primaryMesh,
        out int availableGroupPartCount,
        IReadOnlyDictionary<long, int>? transformPathIdToNodeIdx = null,
        float densityPercent = PreviewMeshSimplifier.DefaultDensityPercent)
    {
        return BuildCompositeAvatarPartSpecsForCandidate(
            avatar,
            defaultSkeleton,
            candidate,
            fallbackMesh,
            includeAllGroupParts,
            includeInactiveParts: false,
            token,
            out primaryMesh,
            out availableGroupPartCount,
            out _,
            out _,
            transformPathIdToNodeIdx,
            densityPercent);
    }

    internal static bool ShouldSkipCompositePartBeforeProcessing(
        int includedPartCount,
        int accumulatedVertices,
        int declaredVertexCount,
        bool enforceFullDensityBudget)
    {
        return enforceFullDensityBudget
            && includedPartCount > 0
            && declaredVertexCount > 0
            && (long)accumulatedVertices + declaredVertexCount > MeshPreviewControl.MaxCompositeAvatarVertices;
    }

    internal static void CountCompactedFullDensityMeshMetrics(
        Mesh mesh,
        out int usedVertexCount,
        out int validIndexCount)
    {
        usedVertexCount = 0;
        validIndexCount = 0;
        if (mesh == null
            || mesh.m_VertexCount <= 0
            || mesh.m_Vertices == null
            || mesh.m_Vertices.Length < 3
            || mesh.m_Indices == null
            || mesh.m_Indices.Count < 3)
        {
            return;
        }

        var rawVerts = mesh.m_Vertices;
        var componentCount = rawVerts.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        var vertexCount = Math.Min(mesh.m_VertexCount, rawVerts.Length / componentCount);
        if (vertexCount <= 0)
        {
            return;
        }

        var indices = mesh.m_Indices;
        var subMeshCounts = MeshPreviewControl.BuildSubMeshIndexCounts(mesh, indices.Count);
        var usedVertices = new bool[vertexCount];
        uint vertexLimit = (uint)vertexCount;
        int localUsedVertices = 0;
        int localValidIndices = 0;

        void ScanRange(int start, int end)
        {
            for (int offset = start; offset + 2 < end; offset += 3)
            {
                uint u0 = indices[offset];
                uint u1 = indices[offset + 1];
                uint u2 = indices[offset + 2];
                if (u0 >= vertexLimit || u1 >= vertexLimit || u2 >= vertexLimit || u0 == u1 || u1 == u2 || u2 == u0)
                {
                    continue;
                }

                int i0 = (int)u0;
                int i1 = (int)u1;
                int i2 = (int)u2;
                int o0 = i0 * componentCount;
                int o1 = i1 * componentCount;
                int o2 = i2 * componentCount;

                var a = new global::OpenTK.Mathematics.Vector3(rawVerts[o0], rawVerts[o0 + 1], rawVerts[o0 + 2]);
                var b = new global::OpenTK.Mathematics.Vector3(rawVerts[o1], rawVerts[o1 + 1], rawVerts[o1 + 2]);
                var c = new global::OpenTK.Mathematics.Vector3(rawVerts[o2], rawVerts[o2 + 1], rawVerts[o2 + 2]);
                var cross = global::OpenTK.Mathematics.Vector3.Cross(b - a, c - a);
                var area = float.IsFinite(cross.X) && float.IsFinite(cross.Y) && float.IsFinite(cross.Z)
                    ? cross.Length * 0.5f
                    : 0f;
                if (area <= 1e-12f)
                {
                    continue;
                }

                if (!usedVertices[i0])
                {
                    usedVertices[i0] = true;
                    localUsedVertices++;
                }

                if (!usedVertices[i1])
                {
                    usedVertices[i1] = true;
                    localUsedVertices++;
                }

                if (!usedVertices[i2])
                {
                    usedVertices[i2] = true;
                    localUsedVertices++;
                }

                localValidIndices += 3;
            }
        }

        if (subMeshCounts == null || subMeshCounts.Length == 0)
        {
            ScanRange(0, indices.Count);
        }
        else
        {
            int rangeStart = 0;
            for (int section = 0; section < subMeshCounts.Length && rangeStart < indices.Count; section++)
            {
                int sectionIndexCount = Math.Max(0, subMeshCounts[section]);
                int rangeEnd = Math.Min(indices.Count, rangeStart + sectionIndexCount);
                ScanRange(rangeStart, rangeEnd);
                rangeStart = rangeEnd;
            }
        }

        usedVertexCount = localUsedVertices;
        validIndexCount = localValidIndices;
    }

    private List<MeshPreviewControl.AvatarPreviewPartSpec> BuildCompositeAvatarPartSpecsForCandidate(
        Avatar? avatar,
        Services.AvatarDefaultSkeletonData defaultSkeleton,
        PreviewCandidateItem? candidate,
        Mesh? fallbackMesh,
        bool includeAllGroupParts,
        bool includeInactiveParts,
        CancellationToken token,
        out Mesh? primaryMesh,
        out int availableGroupPartCount,
        out int hiddenInactivePartCount,
        out int totalInactivePartCount,
        IReadOnlyDictionary<long, int>? transformPathIdToNodeIdx = null,
        float densityPercent = PreviewMeshSimplifier.DefaultDensityPercent)
    {
        primaryMesh = fallbackMesh;
        availableGroupPartCount = 0;
        hiddenInactivePartCount = 0;
        totalInactivePartCount = 0;
        var specs = new List<MeshPreviewControl.AvatarPreviewPartSpec>();

        var rawInfos = candidate?.ModelGroupMeshInfos is { Count: > 0 } candidateInfos
            ? candidateInfos
            : (!string.IsNullOrWhiteSpace(candidate?.ModelGroupId)
                ? LoadModelGroupMeshesForPreview(candidate!.ModelGroupId)
                : (IReadOnlyList<ModelGroupMeshInfo>)Array.Empty<ModelGroupMeshInfo>());

        var fallbackMeshKey = fallbackMesh != null ? GetPreviewObjectKey(fallbackMesh) : candidate?.MeshId;
        var dedupRawInfos = DeduplicateModelGroupMeshInfos(rawInfos);
        var dedupInfos = FilterModelGroupPartsWithPartFilterService(
            dedupRawInfos,
            fallbackMeshKey,
            includeInactiveParts,
            out hiddenInactivePartCount,
            out totalInactivePartCount);
        var preResolvedMeshes = candidate?.ModelGroupMeshes ?? Array.Empty<Mesh>();
        availableGroupPartCount = dedupInfos.Count > 0
            ? dedupInfos.Count
            : Math.Max(preResolvedMeshes.Count, candidate?.ModelGroupMeshIds.Count ?? 0);

        var resolvedPairs = new List<(Mesh Mesh, ModelGroupMeshInfo? Info)>();
        if (includeAllGroupParts && dedupInfos.Count > 0)
        {
            var limit = Math.Min(dedupInfos.Count, MeshPreviewControl.MaxCompositeAvatarParts);
            var resolvedById = new Dictionary<string, Mesh>(StringComparer.Ordinal);

            // Seed from pre-resolved meshes when available (e.g. eager mode or candidate pre-fetch).
            for (var i = 0; i < preResolvedMeshes.Count; i++)
            {
                var pm = preResolvedMeshes[i];
                if (pm == null)
                {
                    continue;
                }

                var key = GetPreviewObjectKey(pm);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    resolvedById.TryAdd(key, pm);
                }
            }

            if (fallbackMesh != null)
            {
                var fbKey = GetPreviewObjectKey(fallbackMesh);
                if (!string.IsNullOrWhiteSpace(fbKey))
                {
                    resolvedById.TryAdd(fbKey, fallbackMesh);
                }
            }

            // Batch-resolve distinct missing Mesh IDs grouped by source file so each .assets loads once.
            var handlesToResolve = new List<(string MeshId, AssetHandle Handle, string SourceKey)>();
            var queuedDistinctIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < limit; i++)
            {
                var meshId = dedupInfos[i].MeshAssetId;
                if (string.IsNullOrWhiteSpace(meshId) || resolvedById.ContainsKey(meshId) || !queuedDistinctIds.Add(meshId))
                {
                    continue;
                }

                var handle = assetsManager.ProjectIndex.GetHandle(meshId);
                if (handle == null)
                {
                    continue;
                }

                if (handle.RealObject is Mesh loadedMesh)
                {
                    resolvedById[meshId] = loadedMesh;
                }
                else
                {
                    var sourceKey = ResolveLazyHandleSourcePath(handle) ?? handle.SerializedFileName ?? string.Empty;
                    handlesToResolve.Add((meshId, handle, sourceKey));
                }
            }

            foreach (var sourceGroup in handlesToResolve.GroupBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                foreach (var item in sourceGroup)
                {
                    token.ThrowIfCancellationRequested();
                    if (ResolveSemanticRelationHandleForPreview(item.Handle) is Mesh mesh)
                    {
                        resolvedById[item.MeshId] = mesh;
                    }
                }
            }

            for (var i = 0; i < limit; i++)
            {
                token.ThrowIfCancellationRequested();
                var info = dedupInfos[i];
                if (resolvedById.TryGetValue(info.MeshAssetId, out var mesh))
                {
                    resolvedPairs.Add((mesh, info));
                }
                else if (i < preResolvedMeshes.Count && preResolvedMeshes[i] != null)
                {
                    resolvedPairs.Add((preResolvedMeshes[i], info));
                }
            }
        }
        else if (includeAllGroupParts && preResolvedMeshes.Count > 0)
        {
            var limit = Math.Min(preResolvedMeshes.Count, MeshPreviewControl.MaxCompositeAvatarParts);
            for (var i = 0; i < limit; i++)
            {
                if (preResolvedMeshes[i] != null)
                {
                    resolvedPairs.Add((preResolvedMeshes[i], i < dedupInfos.Count ? dedupInfos[i] : null));
                }
            }
        }
        else
        {
            var singleMesh = fallbackMesh;
            ModelGroupMeshInfo? singleInfo = null;
            if (singleMesh != null)
            {
                var singleKey = GetPreviewObjectKey(singleMesh);
                singleInfo = dedupInfos.FirstOrDefault(info =>
                    !string.IsNullOrWhiteSpace(singleKey)
                    && string.Equals(info.MeshAssetId, singleKey, StringComparison.Ordinal));
            }
            else if (dedupInfos.Count > 0)
            {
                singleInfo = SelectRepresentativeModelGroupMesh(dedupInfos);
                if (singleInfo != null)
                {
                    singleMesh = ResolveMeshPreviewCandidate(singleInfo.MeshAssetId);
                }
            }

            if (singleMesh != null)
            {
                resolvedPairs.Add((singleMesh, singleInfo));
            }
        }

        // Match BuildCompositePartRuntimes inclusion & budget checks before calling EnsureProcessed()
        // so discarded parts beyond MaxCompositeAvatarVertices never hydrate unused vertex/index/skin buffers.
        var enforceFullDensityBudget = densityPercent >= PreviewMeshSimplifier.MaxDensityPercent - 0.01f;
        var seenPartKeys = new HashSet<string>(StringComparer.Ordinal);
        var accumulatedVertices = 0;
        var accumulatedIndices = 0;
        Mesh? bestPrimarySkinned = null;
        Mesh? bestPrimaryAny = null;
        foreach (var pair in resolvedPairs)
        {
            token.ThrowIfCancellationRequested();
            if (specs.Count >= MeshPreviewControl.MaxCompositeAvatarParts)
            {
                break;
            }

            if (enforceFullDensityBudget
                && specs.Count > 0
                && (accumulatedVertices >= MeshPreviewControl.MaxCompositeAvatarVertices
                    || accumulatedIndices >= MeshPreviewControl.MaxCompositeAvatarIndices))
            {
                break;
            }

            var mesh = pair.Mesh;
            var info = pair.Info;
            if (mesh == null)
            {
                continue;
            }

            var meshAssetId = !string.IsNullOrWhiteSpace(info?.MeshAssetId)
                ? info!.MeshAssetId
                : GetPreviewObjectKey(mesh);

            if (!string.IsNullOrWhiteSpace(info?.RendererAssetId))
            {
                var meshIdKey = !string.IsNullOrWhiteSpace(meshAssetId)
                    ? meshAssetId
                    : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mesh).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var dedupKey = $"{meshIdKey}\u001f{info!.RendererAssetId}";
                if (!seenPartKeys.Add(dedupKey))
                {
                    continue;
                }
            }

            if (mesh.m_VertexCount <= 0 && !mesh.HasDeclaredVertexData)
            {
                continue;
            }

            if (ShouldSkipCompositePartBeforeProcessing(
                    specs.Count,
                    accumulatedVertices,
                    mesh.m_VertexCount,
                    enforceFullDensityBudget))
            {
                continue;
            }

            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0
                || mesh.m_Vertices == null
                || mesh.m_Vertices.Length == 0
                || mesh.m_Indices == null
                || mesh.m_Indices.Count < 3)
            {
                continue;
            }

            if (enforceFullDensityBudget
                && specs.Count > 0
                && ((long)accumulatedVertices + mesh.m_VertexCount > MeshPreviewControl.MaxCompositeAvatarVertices
                    || (long)accumulatedIndices + mesh.m_Indices.Count > MeshPreviewControl.MaxCompositeAvatarIndices))
            {
                continue;
            }

            int partCompactedVertices = mesh.m_VertexCount;
            int partCompactedIndices = mesh.m_Indices.Count;
            if (enforceFullDensityBudget)
            {
                CountCompactedFullDensityMeshMetrics(mesh, out partCompactedVertices, out partCompactedIndices);
                if (partCompactedVertices <= 0 || partCompactedIndices <= 0)
                {
                    continue;
                }
            }

            var isSkinned = mesh.m_BindPose is { Length: > 0 }
                && mesh.m_Skin is { Length: > 0 }
                && mesh.m_Skin.Length >= mesh.m_VertexCount;

            if (isSkinned)
            {
                int[] boneMap;
                if (transformPathIdToNodeIdx != null && transformPathIdToNodeIdx.Count > 0)
                {
                    boneMap = TryMapSkinnedMeshBonesViaTransformIds(avatar, mesh, info?.RendererAssetId, transformPathIdToNodeIdx);
                }
                else
                {
                    boneMap = Array.Empty<int>();
                }

                if (boneMap.Length == 0 || boneMap.All(idx => idx < 0))
                {
                    boneMap = Services.MeshPreviewSkeletonBuilder.MapSkinnedMeshBonesToAvatarNodes(mesh, avatar, defaultSkeleton);
                    if (boneMap.Length > 0 && boneMap.All(idx => idx < 0))
                    {
                        var rendererBonePaths = TryExtractLoadedSkinnedRendererBonePaths(avatar, mesh, info?.RendererAssetId);
                        if (rendererBonePaths != null && rendererBonePaths.Length > 0)
                        {
                            boneMap = Services.MeshPreviewSkeletonBuilder.MapSkinnedMeshBonesToAvatarNodes(
                                mesh,
                                avatar,
                                defaultSkeleton,
                                rendererBonePaths);
                        }
                    }
                }

                specs.Add(new MeshPreviewControl.AvatarPreviewPartSpec
                {
                    Mesh = mesh,
                    MeshAssetId = meshAssetId,
                    RendererAssetId = info?.RendererAssetId,
                    RendererType = !string.IsNullOrWhiteSpace(info?.RendererType) ? info!.RendererType : "SkinnedMeshRenderer",
                    GameObjectName = info?.GameObjectName,
                    IsSkinned = true,
                    BoneToSkeletonNodeMap = boneMap
                });

                bool isOverlayPart = IsOverlayOrAuxiliaryMeshName(mesh.m_Name) || IsOverlayOrAuxiliaryMeshName(info?.GameObjectName);
                bool bestSkinnedIsOverlay = bestPrimarySkinned != null && IsOverlayOrAuxiliaryMeshName(bestPrimarySkinned.m_Name);
                if (bestPrimarySkinned == null
                    || (bestSkinnedIsOverlay && !isOverlayPart)
                    || (bestSkinnedIsOverlay == isOverlayPart && mesh.m_VertexCount > bestPrimarySkinned.m_VertexCount))
                {
                    bestPrimarySkinned = mesh;
                }
            }
            else
            {
                TryResolveLoadedRigidPartTransform(
                    info,
                    defaultSkeleton,
                    out var relativeTransformPath,
                    out var loadedAttachNodeIdx,
                    out var loadedIsExactMatch,
                    out var explicitLocalOffset);

                int attachNodeIdx;
                bool isExactNodeMatch;
                if (loadedAttachNodeIdx >= 0)
                {
                    attachNodeIdx = loadedAttachNodeIdx;
                    isExactNodeMatch = loadedIsExactMatch;
                }
                else
                {
                    Services.MeshPreviewSkeletonBuilder.TryResolveRigidPartAvatarNode(
                        defaultSkeleton,
                        relativeTransformPath,
                        info?.GameObjectName,
                        mesh.m_Name,
                        out attachNodeIdx,
                        out isExactNodeMatch);
                }

                global::OpenTK.Mathematics.Matrix4? staticTransform =
                    Services.MeshPreviewSkeletonBuilder.TryConvertRowMajorTransformMatrix(info?.TransformMatrix, out var convertedStatic)
                        ? convertedStatic
                        : null;
                var rigidLocalOffset = Services.MeshPreviewSkeletonBuilder.ComputeRigidPartLocalOffset(
                    staticTransform,
                    attachNodeIdx,
                    isExactNodeMatch,
                    defaultSkeleton.RestWorldMatrices,
                    explicitLocalOffset);

                specs.Add(new MeshPreviewControl.AvatarPreviewPartSpec
                {
                    Mesh = mesh,
                    MeshAssetId = meshAssetId,
                    RendererAssetId = info?.RendererAssetId,
                    RendererType = !string.IsNullOrWhiteSpace(info?.RendererType) ? info!.RendererType : "MeshRenderer",
                    GameObjectName = info?.GameObjectName,
                    IsSkinned = false,
                    RigidAttachNodeIndex = attachNodeIdx,
                    RigidLocalOffset = rigidLocalOffset
                });
            }

            if (enforceFullDensityBudget)
            {
                accumulatedVertices += partCompactedVertices;
                accumulatedIndices += partCompactedIndices;
            }

            bool isOverlayAny = IsOverlayOrAuxiliaryMeshName(mesh.m_Name) || IsOverlayOrAuxiliaryMeshName(info?.GameObjectName);
            bool bestAnyIsOverlay = bestPrimaryAny != null && IsOverlayOrAuxiliaryMeshName(bestPrimaryAny.m_Name);
            if (bestPrimaryAny == null
                || (bestAnyIsOverlay && !isOverlayAny)
                || (bestAnyIsOverlay == isOverlayAny && mesh.m_VertexCount > bestPrimaryAny.m_VertexCount))
            {
                bestPrimaryAny = mesh;
            }
        }

        primaryMesh = bestPrimarySkinned ?? bestPrimaryAny ?? fallbackMesh;
        return specs;
    }

    private int[] TryMapSkinnedMeshBonesViaTransformIds(
        Avatar? avatar,
        Mesh mesh,
        string? rendererAssetId,
        IReadOnlyDictionary<long, int> transformPathIdToNodeIdx)
    {
        if (mesh?.m_BindPose == null || mesh.m_BindPose.Length == 0)
        {
            return Array.Empty<int>();
        }

        SkinnedMeshRenderer? smr = null;
        if (!string.IsNullOrWhiteSpace(rendererAssetId))
        {
            var handle = assetsManager.ProjectIndex.GetHandle(rendererAssetId);
            if (handle?.RealObject is SkinnedMeshRenderer loadedSmr)
            {
                smr = loadedSmr;
            }
        }

        smr ??= FindSkinnedRendererForAvatarMesh(avatar, mesh);
        if (smr?.m_Bones == null || smr.m_Bones.Length == 0 || smr.assetsFile == null)
        {
            return Array.Empty<int>();
        }

        var boneCount = mesh.m_BindPose.Length;
        var map = new int[boneCount];
        Array.Fill(map, -1);
        var limit = Math.Min(boneCount, smr.m_Bones.Length);
        for (var b = 0; b < limit; b++)
        {
            var bonePtr = smr.m_Bones[b];
            if (bonePtr == null || bonePtr.IsNull)
            {
                continue;
            }

            if (transformPathIdToNodeIdx.TryGetValue(bonePtr.m_PathID, out var directIdx))
            {
                map[b] = directIdx;
                continue;
            }

            var boneTr = ResolveTransformBackground(smr.assetsFile, bonePtr);
            if (boneTr != null && transformPathIdToNodeIdx.TryGetValue(boneTr.m_PathID, out var resolvedIdx))
            {
                map[b] = resolvedIdx;
            }
        }

        return map;
    }

    private string?[]? TryExtractLoadedSkinnedRendererBonePaths(Avatar? avatar, Mesh mesh, string? rendererAssetId)
    {
        SkinnedMeshRenderer? smr = null;
        if (!string.IsNullOrWhiteSpace(rendererAssetId))
        {
            var handle = assetsManager.ProjectIndex.GetHandle(rendererAssetId);
            if (handle?.RealObject is SkinnedMeshRenderer loadedSmr)
            {
                smr = loadedSmr;
            }
        }

        smr ??= FindSkinnedRendererForAvatarMesh(avatar, mesh);
        if (smr?.m_Bones == null || smr.m_Bones.Length == 0 || smr.assetsFile == null)
        {
            return null;
        }

        var paths = new string?[smr.m_Bones.Length];
        for (var i = 0; i < smr.m_Bones.Length; i++)
        {
            var tf = AssetStudio.Modding.SemanticGraphService.ResolveTransformBackground(smr.assetsFile, smr.m_Bones[i]);
            if (tf != null)
            {
                paths[i] = BuildTransformPathFromLoadedHierarchy(smr.assetsFile, tf);
            }
        }

        return paths;
    }

    private void TryResolveLoadedRigidPartTransform(
        ModelGroupMeshInfo? info,
        Services.AvatarDefaultSkeletonData defaultSkeleton,
        out string? relativeTransformPath,
        out int attachedNodeIdx,
        out bool isExactNodeMatch,
        out global::OpenTK.Mathematics.Matrix4? explicitLocalOffset)
    {
        relativeTransformPath = null;
        attachedNodeIdx = -1;
        isExactNodeMatch = false;
        explicitLocalOffset = null;

        if (info == null || string.IsNullOrWhiteSpace(info.GameObjectAssetId))
        {
            return;
        }

        var goHandle = assetsManager.ProjectIndex.GetHandle(info.GameObjectAssetId);
        if (goHandle?.RealObject is not GameObject go || go.assetsFile == null)
        {
            return;
        }

        var sourceFile = go.assetsFile;
        var tf = AssetStudio.Modding.SemanticGraphService.ResolveTransformForGameObjectBackground(sourceFile, go);
        if (tf == null)
        {
            return;
        }

        // Walk up the loaded Transform hierarchy to collect path segments and local transforms.
        var chain = new List<(Transform Transform, string Name)>();
        var visited = new HashSet<long>();
        var current = tf;
        for (var depth = 0; current != null && depth < 128; depth++)
        {
            if (!visited.Add(current.m_PathID))
            {
                break;
            }

            var currentSource = current.assetsFile ?? sourceFile;
            var currentGo = AssetStudio.Modding.SemanticGraphService.ResolveGameObjectBackground(currentSource, current.m_GameObject);
            chain.Add((current, currentGo?.m_Name ?? string.Empty));
            if (current.m_Father == null || current.m_Father.IsNull)
            {
                break;
            }

            current = AssetStudio.Modding.SemanticGraphService.ResolveTransformBackground(currentSource, current.m_Father);
        }

        if (chain.Count == 0)
        {
            return;
        }

        // Build full path top-down excluding empty root names.
        var fullSegments = new List<string>(chain.Count);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(chain[i].Name))
            {
                fullSegments.Add(chain[i].Name);
            }
        }

        relativeTransformPath = fullSegments.Count > 0 ? string.Join("/", fullSegments) : null;

        // Walk from the GameObject upward to find the closest AvatarNode in the hierarchy, accumulating exact local offset.
        var localToAncestor = global::OpenTK.Mathematics.Matrix4.Identity;
        for (var i = 0; i < chain.Count; i++)
        {
            // Build suffix path up to this node from top down.
            var ancestorPathParts = new List<string>(chain.Count - i);
            for (var k = chain.Count - 1; k >= i; k--)
            {
                if (!string.IsNullOrWhiteSpace(chain[k].Name))
                {
                    ancestorPathParts.Add(chain[k].Name);
                }
            }

            var candidatePath = ancestorPathParts.Count > 0 ? string.Join("/", ancestorPathParts) : chain[i].Name;
            if (!string.IsNullOrWhiteSpace(candidatePath)
                && Services.MeshPreviewSkeletonBuilder.TryResolvePathAlias(defaultSkeleton.NodePathToIdx, candidatePath, out var foundNodeIdx))
            {
                attachedNodeIdx = foundNodeIdx;
                isExactNodeMatch = i == 0;
                explicitLocalOffset = i == 0 ? global::OpenTK.Mathematics.Matrix4.Identity : localToAncestor;
                return;
            }

            var t = chain[i].Transform;
            var stepLocal = Services.MeshPreviewSkeletonBuilder.CreateLocalMatrix(
                Services.MeshPreviewSkeletonBuilder.ToOtkVector3(t.m_LocalPosition),
                Services.MeshPreviewSkeletonBuilder.ToOtkQuaternion(t.m_LocalRotation),
                Services.MeshPreviewSkeletonBuilder.ToOtkVector3(t.m_LocalScale));
            localToAncestor = localToAncestor * stepLocal;
        }
    }

    private static string? BuildTransformPathFromLoadedHierarchy(SerializedFile sourceFile, Transform transform)
    {
        var segments = new List<string>();
        var visited = new HashSet<long>();
        var current = transform;
        for (var depth = 0; current != null && depth < 128; depth++)
        {
            if (!visited.Add(current.m_PathID))
            {
                break;
            }

            var currentSource = current.assetsFile ?? sourceFile;
            var go = AssetStudio.Modding.SemanticGraphService.ResolveGameObjectBackground(currentSource, current.m_GameObject);
            if (!string.IsNullOrWhiteSpace(go?.m_Name))
            {
                segments.Add(go!.m_Name);
            }

            if (current.m_Father == null || current.m_Father.IsNull)
            {
                break;
            }

            current = AssetStudio.Modding.SemanticGraphService.ResolveTransformBackground(currentSource, current.m_Father);
        }

        if (segments.Count == 0)
        {
            return null;
        }

        segments.Reverse();
        return string.Join("/", segments);
    }

    private static List<CompositePreviewMaterialPart> BuildCompositeMaterialPartsFromGlData(
        MeshPreviewControl.PreparedAvatarPreviewGLData? glData,
        Mesh? fallbackMesh)
    {
        var result = new List<CompositePreviewMaterialPart>();
        if (glData?.CompositeParts is { Count: > 0 } parts)
        {
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                result.Add(new CompositePreviewMaterialPart
                {
                    Mesh = part.Mesh,
                    RendererAssetId = part.RendererAssetId,
                    ExpectedSubMeshCount = Math.Max(1, part.SubMeshCount)
                });
            }

            return result;
        }

        var singleMesh = glData?.Mesh ?? fallbackMesh;
        if (singleMesh != null)
        {
            var expectedCount = glData?.SubMeshIndexCounts is { Length: > 0 } counts
                ? counts.Length
                : Math.Max(1, singleMesh.m_SubMeshes?.Length ?? 0);
            result.Add(new CompositePreviewMaterialPart
            {
                Mesh = singleMesh,
                RendererAssetId = null,
                ExpectedSubMeshCount = expectedCount
            });
        }

        return result;
    }

    private List<(ModelGroupInfo Group, List<ModelGroupMeshInfo> Meshes, List<Mesh> ResolvedMeshes)> BuildEagerAvatarModelGroups(Avatar avatar)
    {
        var result = new List<(ModelGroupInfo, List<ModelGroupMeshInfo>, List<Mesh>)>();
        var loadedFiles = GetLoadedFilesSnapshot();
        var avatarKey = GetPreviewObjectKey(avatar);
        if (loadedFiles.Count == 0 || string.IsNullOrWhiteSpace(avatarKey))
        {
            return result;
        }

        foreach (var file in loadedFiles)
        {
            if (file == null)
            {
                continue;
            }

            var objs = file.SnapshotObjects();

            var animators = objs.OfType<Animator>().ToList();
            if (animators.Count == 0)
            {
                continue;
            }

            List<SkinnedMeshRenderer>? fileSmrs = null;
            List<MeshRenderer>? fileMrs = null;
            foreach (var animator in animators)
            {
                if (animator.m_Avatar == null || animator.m_Avatar.IsNull)
                {
                    continue;
                }

                if (!animator.m_Avatar.TryGet(out var resolvedAvatar) || !AreSamePreviewObject(resolvedAvatar, avatar))
                {
                    continue;
                }

                var animatorGo = AssetStudio.Modding.SemanticGraphService.ResolveGameObjectBackground(file, animator.m_GameObject);
                if (animatorGo == null)
                {
                    continue;
                }

                fileSmrs ??= objs.OfType<SkinnedMeshRenderer>().ToList();
                fileMrs ??= objs.OfType<MeshRenderer>().ToList();
                var rootGoId = GetPreviewObjectKey(animatorGo);
                var animatorId = GetPreviewObjectKey(animator);
                var groupId = $"modelgroup:animator:{animatorId}";
                var groupName = !string.IsNullOrWhiteSpace(animatorGo.m_Name) ? animatorGo.m_Name : avatar.m_Name ?? "Model";

                var partInfos = new List<ModelGroupMeshInfo>();
                var partMeshes = new List<Mesh>();
                var slotIdx = 0;

                foreach (var smr in fileSmrs)
                {
                    var smrGo = AssetStudio.Modding.SemanticGraphService.ResolveGameObjectBackground(file, smr.m_GameObject);
                    if (smrGo == null || !IsSameOrDescendantGameObject(file, smrGo, animatorGo))
                    {
                        continue;
                    }

                    if (!smr.m_Mesh.TryGet(out var smrMesh) || smrMesh == null)
                    {
                        continue;
                    }

                    partInfos.Add(new ModelGroupMeshInfo(
                        groupId,
                        GetPreviewObjectKey(smrMesh),
                        GetPreviewObjectKey(smr),
                        "SkinnedMeshRenderer",
                        GetPreviewObjectKey(smrGo),
                        smrGo.m_Name ?? string.Empty,
                        slotIdx++,
                        100,
                        "Eager Animator descendant",
                        BuildLocalToGroupRootMatrix(file, smrGo, rootGoId),
                        smrMesh.m_Name ?? string.Empty,
                        smrMesh.m_PathID,
                        smrMesh.byteSize,
                        (int)ClassIDType.Mesh));
                    partMeshes.Add(smrMesh);
                }

                if (partInfos.Count == 0)
                {
                    foreach (var mr in fileMrs)
                    {
                        var mrGo = AssetStudio.Modding.SemanticGraphService.ResolveGameObjectBackground(file, mr.m_GameObject);
                        if (mrGo == null || !IsSameOrDescendantGameObject(file, mrGo, animatorGo))
                        {
                            continue;
                        }

                        Mesh? mrMesh = null;
                        if (mrGo.m_Components != null)
                        {
                            foreach (var compPtr in mrGo.m_Components)
                            {
                                if (compPtr.TryGet(out var comp) && comp is MeshFilter mf && mf.m_Mesh.TryGet(out var foundMesh) && foundMesh != null)
                                {
                                    mrMesh = foundMesh;
                                    break;
                                }
                            }
                        }

                        if (mrMesh == null)
                        {
                            continue;
                        }

                        partInfos.Add(new ModelGroupMeshInfo(
                            groupId,
                            GetPreviewObjectKey(mrMesh),
                            GetPreviewObjectKey(mr),
                            "MeshRenderer",
                            GetPreviewObjectKey(mrGo),
                            mrGo.m_Name ?? string.Empty,
                            slotIdx++,
                            80,
                            "Eager Animator MeshRenderer descendant",
                            BuildLocalToGroupRootMatrix(file, mrGo, rootGoId),
                            mrMesh.m_Name ?? string.Empty,
                            mrMesh.m_PathID,
                            mrMesh.byteSize,
                            (int)ClassIDType.Mesh));
                        partMeshes.Add(mrMesh);
                    }
                }

                if (partInfos.Count > 0)
                {
                    var group = new ModelGroupInfo(
                        groupId,
                        "Animator",
                        groupName,
                        rootGoId,
                        animatorGo.m_Name ?? string.Empty,
                        animatorId,
                        avatarKey,
                        string.Empty,
                        file.fileName ?? string.Empty,
                        partInfos[0].Confidence,
                        partInfos[0].ConfidenceReason);
                    result.Add((group, partInfos, partMeshes));
                }
            }
        }

        return result;
    }
}
