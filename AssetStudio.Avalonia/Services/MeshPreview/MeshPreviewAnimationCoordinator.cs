#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal sealed partial class MeshPreviewAnimationCoordinator
{
    private readonly IMeshPreviewServices _services;

    public MeshPreviewAnimationCoordinator(IMeshPreviewServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    private IMeshPreviewHost Host => _services.Host;
    private MeshPreviewSessionState State => _services.State;

    public static long EstimatePreparedAnimationOutcomeBytes(
        PreparedAnimationClipPreviewOutcomeData? outcome,
        Func<object?, Mesh?, IReadOnlyList<CompositePreviewMaterialPart>?, long>? glPayloadBytesEstimator = null)
    {
        if (outcome == null)
        {
            return 256L;
        }

        var attachedClipBytes = MeshPreviewGeometryHelpers.EstimateAttachedClipsForOutcome(outcome);
        if (outcome.GlPayload == null)
        {
            return Math.Max(256L, 256L + attachedClipBytes);
        }

        long glBytes;
        if (glPayloadBytesEstimator != null)
        {
            glBytes = Math.Max(0L, glPayloadBytesEstimator(outcome.GlPayload, outcome.Mesh, outcome.MaterialParts));
        }
        else
        {
            glBytes = EstimateFallbackGlPayloadBytes(outcome.Mesh, outcome.MaterialParts);
        }

        return Math.Max(1024L, attachedClipBytes + glBytes);
    }

    private static long EstimateFallbackGlPayloadBytes(
        Mesh? mesh,
        IReadOnlyList<CompositePreviewMaterialPart>? materialParts)
    {
        long bytes = 1024L;
        var seenMeshes = new HashSet<Mesh>(ReferenceEqualityComparer.Instance);
        if (mesh != null && seenMeshes.Add(mesh))
        {
            bytes += MeshPreviewGeometryHelpers.EstimateMeshRetainedBytes(mesh);
        }

        if (materialParts != null)
        {
            for (var i = 0; i < materialParts.Count; i++)
            {
                var matPart = materialParts[i];
                if (matPart == null)
                {
                    continue;
                }

                bytes += 64L;
                if (matPart.Mesh != null && seenMeshes.Add(matPart.Mesh))
                {
                    bytes += MeshPreviewGeometryHelpers.EstimateMeshRetainedBytes(matPart.Mesh);
                }
            }
        }

        return bytes;
    }

    private static AnimationTargetCacheKey BuildAnimationTargetCacheKey(
        AnimationClip clip,
        PreviewCandidateItem candidate,
        bool showFullModelGroup,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale)
    {
        var clipKey = $"{MeshPreviewGeometryHelpers.GetPreviewObjectKey(clip)}|d={densityPercent.ToString("R", CultureInfo.InvariantCulture)}|b={boneScale.ToString("R", CultureInfo.InvariantCulture)}";
        var avatarKey = !string.IsNullOrWhiteSpace(candidate.AvatarId)
            ? candidate.AvatarId
            : MeshPreviewGeometryHelpers.GetPreviewObjectKey(candidate.Avatar);
        var meshKey = !string.IsNullOrWhiteSpace(candidate.MeshId)
            ? candidate.MeshId
            : MeshPreviewGeometryHelpers.GetPreviewObjectKey(candidate.Mesh);
        var candidateKey = $"full:{(showFullModelGroup ? 1 : 0)}|{candidate.ModelGroupId}|{avatarKey}|{meshKey}";
        var scopeMode = !showFullModelGroup
            ? AnimationTargetScopeMode.SingleRootActiveOnly
            : includeInactiveParts
                ? AnimationTargetScopeMode.SingleRootAllParts
                : (candidate.IsModelGroup
                    && string.Equals(candidate.ModelGroupKind, "BroadModelGroup", StringComparison.OrdinalIgnoreCase))
                    ? AnimationTargetScopeMode.BroadModelGroup
                    : AnimationTargetScopeMode.SingleRootActiveOnly;

        return new AnimationTargetCacheKey(clipKey, candidateKey, includeInactiveParts, scopeMode);
    }

    public bool TryGetCachedAnimationTargetPreview(
        AnimationClip clip,
        PreviewCandidateItem candidate,
        out PreparedAnimationClipPreviewOutcomeData? outcome)
    {
        var densityPercent = Host.GetPreviewMeshDensityPercent();
        var boneScale = Host.GetAvatarBoneScale();
        var showFullModelGroup = Host.MeshPreview.ShowFullModelGroup;
        var includeInactiveParts = Host.MeshPreview.IncludeInactiveFullObjectParts;

        var key = BuildAnimationTargetCacheKey(
            clip,
            candidate,
            showFullModelGroup,
            includeInactiveParts,
            densityPercent,
            boneScale);
        if (State.AnimationTargetPreviewCache.TryGet(key, out var cached) && cached?.GlPayload != null)
        {
            outcome = cached.WithClipReference(clip);
            return true;
        }

        outcome = null;
        return false;
    }

    private bool TryGetPreparedCompositePreview(
        string key,
        out PreparedAnimationClipPreviewOutcomeData? outcome)
    {
        return State.PreparedCompositePreviewCache.TryGet(key, out outcome);
    }

    private void RememberPreparedCompositePreview(
        string key,
        PreparedAnimationClipPreviewOutcomeData outcome)
    {
        State.PreparedCompositePreviewCache.TryRemember(key, outcome);
    }

    public void ClearPreparedCompositePreviewCache()
    {
        State.PreparedCompositePreviewCache.Clear();
        State.AnimationTargetPreviewCache.InvalidateProject();
    }

    private static string BuildCompositePreviewCacheKey(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        PreviewCandidateItem activeCandidate,
        IReadOnlyList<AvatarPartSpec> partSpecs,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        bool includeInactiveParts)
    {
        var builder = new StringBuilder(256);
        builder.Append(MeshPreviewGeometryHelpers.GetPreviewObjectKey(clip)).Append('|')
            .Append(MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar)).Append('|')
            .Append(MeshPreviewGeometryHelpers.GetPreviewObjectKey(primaryMesh)).Append('|')
            .Append(activeCandidate.AvatarId).Append('|')
            .Append(activeCandidate.MeshId).Append('|')
            .Append(activeCandidate.ModelGroupId).Append('|')
            .Append(densityPercent.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(boneScale.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(allowStaticBindPoseFallback ? '1' : '0').Append('|')
            .Append(includeInactiveParts ? '1' : '0');

        for (var i = 0; i < partSpecs.Count; i++)
        {
            var part = partSpecs[i];
            builder.Append('|')
                .Append(MeshPreviewGeometryHelpers.GetPreviewObjectKey(part.Mesh)).Append(':')
                .Append(part.IsSkinned ? '1' : '0').Append(':')
                .Append(part.RigidAttachNodeIndex);
        }

        return builder.ToString();
    }

    public void PreviewAnimationClip(
        AnimationClip clip,
        Avatar? preferredAvatar = null,
        Mesh? preferredMesh = null,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null)
    {
        QueueAnimationClipPreviewAsync(
            clip,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            rebuildCandidateControls,
            selectedCandidate);
    }

    public void QueueAnimationClipPreviewAsync(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls,
        PreviewCandidateItem? selectedCandidate)
    {
        var token = Host.PreviewSession.AnimationCoordinator.BeginNewRequest(out var requestId);
        var previewId = Host.TexturePreviewIdCounter;

        if (clip.m_PPtrCurves != null && clip.m_PPtrCurves.Length > 0)
        {
            if (Host.IsViewportAvailable)
            {
                Host.StopViewportAnimationAndClearBuffers();
                Host.SetViewportVisible(false);
            }

            Host.Preview2DAnimationClipAsync(clip, requestId, previewId, token);
            return;
        }

        Host.Stop2DAnimation();
        var selectedAssetSnapshot = Host.SelectedAssetListItem;
        var currentAvatarSnapshot = Host.CurrentPreviewAvatar;
        var currentMeshSnapshot = Host.CurrentPreviewMesh;
        var densityPercentSnapshot = Host.GetPreviewMeshDensityPercent();
        var boneScaleSnapshot = Host.GetAvatarBoneScale();
        var showFullModelGroupSnapshot = Host.MeshPreview.ShowFullModelGroup;
        var includeInactivePartsSnapshot = Host.MeshPreview.IncludeInactiveFullObjectParts;

        if (!rebuildCandidateControls
            && selectedCandidate != null
            && TryGetCachedAnimationTargetPreview(clip, selectedCandidate, out var fastCachedOutcome)
            && fastCachedOutcome != null)
        {
            ApplyPreparedAnimationClipPreviewOnUI(clip, fastCachedOutcome, rebuildCandidateControls: false);
            return;
        }

        Host.StatusStripUpdate($"Resolving rig & loading animation '{clip.m_Name}'...");

        _ = Task.Run(() =>
        {
            ExecuteAnimationClipPreviewBackgroundTask(
                clip,
                preferredAvatar,
                preferredMesh,
                preferredAvatarId,
                preferredMeshId,
                rebuildCandidateControls,
                selectedCandidate,
                selectedAssetSnapshot,
                currentAvatarSnapshot,
                currentMeshSnapshot,
                densityPercentSnapshot,
                boneScaleSnapshot,
                showFullModelGroupSnapshot,
                includeInactivePartsSnapshot,
                requestId,
                previewId,
                token);
        }, token);
    }

    private void ExecuteAnimationClipPreviewBackgroundTask(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls,
        PreviewCandidateItem? selectedCandidate,
        object? selectedAssetSnapshot,
        Avatar? currentAvatarSnapshot,
        Mesh? currentMeshSnapshot,
        float densityPercentSnapshot,
        float boneScaleSnapshot,
        bool showFullModelGroupSnapshot,
        bool includeInactivePartsSnapshot,
        long requestId,
        long previewId,
        CancellationToken token)
    {
        var shouldPauseIndexing = Host.AssetsManager.LazyLoading;
        if (shouldPauseIndexing)
        {
            Host.IncrementForegroundLazyLoad();
        }

        try
        {
            token.ThrowIfCancellationRequested();
            Host.PrioritizeUserInteraction(Host.UserPreviewPriorityMilliseconds);

            var outcome = PrepareAnimationClipPreviewBackground(
                clip,
                preferredAvatar,
                preferredMesh,
                preferredAvatarId,
                preferredMeshId,
                rebuildCandidateControls,
                selectedCandidate,
                currentAvatarSnapshot,
                currentMeshSnapshot,
                densityPercentSnapshot,
                boneScaleSnapshot,
                showFullModelGroupSnapshot,
                includeInactivePartsSnapshot,
                token);

            token.ThrowIfCancellationRequested();

            Host.PostToUi(() =>
            {
                if (token.IsCancellationRequested
                    || !Host.PreviewSession.AnimationCoordinator.IsCurrent(requestId)
                    || previewId != Host.TexturePreviewIdCounter
                    || (selectedAssetSnapshot != null && !ReferenceEquals(Host.SelectedAssetListItem, selectedAssetSnapshot)))
                {
                    return;
                }

                ApplyPreparedAnimationClipPreviewOnUI(clip, outcome, rebuildCandidateControls);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Host.LogError($"Animation preview failed for {clip.m_Name}: {ex}");
            Host.PostToUi(() =>
            {
                if (!token.IsCancellationRequested
                    && Host.PreviewSession.AnimationCoordinator.IsCurrent(requestId)
                    && previewId == Host.TexturePreviewIdCounter)
                {
                    if (rebuildCandidateControls)
                    {
                        Host.ClearPreviewCandidateControls();
                    }

                    Host.StatusStripUpdate($"AnimationClip preview error: {ex.Message}");
                }
            });
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                Host.DecrementForegroundLazyLoad();
            }
        }
    }

    public void ApplyPreparedAnimationClipPreviewOnUI(
        AnimationClip clip,
        PreparedAnimationClipPreviewOutcomeData outcome,
        bool rebuildCandidateControls)
    {
        outcome = outcome.WithClipReference(clip);
        if (rebuildCandidateControls)
        {
            if (outcome.Candidates != null && outcome.Candidates.Count > 0 && outcome.GlPayload != null)
            {
                Host.BuildPreviewCandidateControls(outcome.Candidates, outcome.SelectedCandidate, "Animation Target");
            }
            else
            {
                Host.ClearPreviewCandidateControls();
            }
        }

        if (outcome.SelectedCandidate != null)
        {
            Host.PreviewSession.SelectedPreviewCandidate = outcome.SelectedCandidate;
        }

        if (outcome.GlPayload != null && Host.IsViewportAvailable)
        {
            ApplyRenderedAnimationPreviewOnUI(clip, outcome, outcome.GlPayload);
        }
        else
        {
            ApplyFallbackAnimationPreviewOnUI(outcome);
        }

        if (!string.IsNullOrEmpty(outcome.StatusMessage))
        {
            Host.StatusStripUpdate(outcome.StatusMessage);
        }
    }

    private void ApplyRenderedAnimationPreviewOnUI(
        AnimationClip clip,
        PreparedAnimationClipPreviewOutcomeData outcome,
        object glPayload)
    {
        _services.ModelGroup.UpdateModelGroupToggleContext(
            outcome.Candidates ?? Host.PreviewCandidateItems,
            outcome.SelectedCandidate,
            outcome.AvailableGroupPartCount,
            outcome.HiddenInactivePartCount,
            outcome.TotalInactivePartCount);
        Host.PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Animation3D,
            Host.SelectedAssetItem,
            isLoading: false);
        Host.MeshPreview.SetMeshAndRigSummary(
            meshSummary: null,
            rigSummary: outcome.StatusMessage,
            meshName: outcome.Mesh?.m_Name,
            avatarName: outcome.Avatar?.m_Name);
        Host.CurrentPreviewAvatar = outcome.Avatar;
        Host.CurrentPreviewMesh = outcome.Mesh;
        Host.CurrentPreviewAnimationClip = clip;
        Host.ClearMeshMaterialControls();
        Host.ApplyPreparedAvatarPreview(glPayload);
        Host.SetViewportVisible(true);
        Host.ShowPreviewGeometryControls(showBoneControls: true);
        Host.FocusViewport();

        if (outcome.MaterialParts != null && outcome.MaterialParts.Count > 0)
        {
            _services.Coordinator.QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                outcome.MaterialParts,
                outcome.Mesh,
                Host.TexturePreviewIdCounter,
                Host.SelectedAssetItem);
        }
        else if (outcome.Mesh != null)
        {
            _services.Coordinator.QueueLoadMaterialsForUnifiedMeshPreviewAsync(
                outcome.Mesh,
                Host.TexturePreviewIdCounter,
                Host.SelectedAssetItem);
        }

        Host.HideTextPreviewFallback();
        Host.SetPreviewLabelVisible(false);

        if (outcome.FrameCount > 0)
        {
            var fps = outcome.SampleRate > 0f ? outcome.SampleRate : 30f;
            Host.MeshPreview.SetAnimationState(
                isLoaded: true,
                clipName: outcome.ClipName,
                avatarName: outcome.Avatar?.m_Name ?? string.Empty,
                durationSeconds: outcome.FrameCount / (double)fps,
                currentTimeSeconds: 0.0,
                isPlaying: true,
                totalFrames: outcome.FrameCount,
                sampleRate: fps,
                availableAnimations: outcome.Candidates,
                selectedAnimation: outcome.SelectedCandidate);
            Host.ShowAnimationPlayback(outcome.FrameCount);
        }
        else
        {
            Host.MeshPreview.SetAnimationState(isLoaded: false);
            Host.HideAnimationPlayback();
        }
    }

    private void ApplyFallbackAnimationPreviewOnUI(PreparedAnimationClipPreviewOutcomeData outcome)
    {
        Host.CurrentPreviewAvatar = null;
        Host.CurrentPreviewMesh = null;
        Host.CurrentPreviewAnimationClip = null;
        Host.ClearMeshMaterialControls();
        if (Host.IsViewportAvailable)
        {
            Host.StopViewportAnimationAndClearBuffers();
            Host.SetViewportVisible(false);
        }

        Host.HidePreviewGeometryControls();
        Host.MeshPreview.SetAnimationState(isLoaded: false);
        Host.HideAnimationPlayback();

        var summaryText = !string.IsNullOrWhiteSpace(outcome.SummaryText)
            ? outcome.SummaryText
            : outcome.StatusMessage;
        Host.PreviewSession.ShowTextPreview(
            summaryText,
            PreviewSurfaceKind.Text,
            Host.SelectedAssetItem);
        Host.MeshPreview.SetMeshAndRigSummary(
            meshSummary: null,
            rigSummary: summaryText,
            meshName: null,
            avatarName: null);
        Host.ShowTextPreviewFallback(summaryText);
        Host.SetPreviewLabelVisible(false);
    }

    private PreparedAnimationClipPreviewOutcomeData PrepareAnimationClipPreviewBackground(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls,
        PreviewCandidateItem? selectedCandidate,
        Avatar? currentAvatarSnapshot,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        CancellationToken token)
    {
        IReadOnlyList<PreviewCandidateItem>? candidates = null;
        PreviewCandidateItem? activeCandidate = selectedCandidate;

        var explicitUserTargetRequested = preferredAvatar != null
            || preferredMesh != null
            || !string.IsNullOrWhiteSpace(preferredAvatarId)
            || !string.IsNullOrWhiteSpace(preferredMeshId);

        if (rebuildCandidateControls)
        {
            candidates = BuildAnimationClipPreviewCandidates(
                clip,
                preferredAvatar,
                preferredMesh,
                preferredAvatarId,
                preferredMeshId,
                currentAvatarSnapshot,
                currentMeshSnapshot,
                token);
            token.ThrowIfCancellationRequested();

            activeCandidate = selectedCandidate
                ?? SelectAnimationClipPreviewCandidate(
                    clip,
                    candidates,
                    preferredAvatar,
                    preferredMesh,
                    preferredAvatarId,
                    preferredMeshId);
        }
        else if (activeCandidate == null && explicitUserTargetRequested)
        {
            activeCandidate = new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = preferredAvatar,
                Mesh = preferredMesh,
                AvatarId = preferredAvatarId ?? string.Empty,
                MeshId = preferredMeshId ?? string.Empty
            };
        }

        token.ThrowIfCancellationRequested();

        var attempts = BuildOrderedAnimationAttemptCandidates(
            clip,
            activeCandidate,
            candidates,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            rebuildCandidateControls);

        PreparedAnimationClipPreviewOutcomeData? bestStaticFallback = null;
        PreparedAnimationClipPreviewOutcomeData? lastOutcome = null;

        for (var attemptIndex = 0; attemptIndex < attempts.Count; attemptIndex++)
        {
            token.ThrowIfCancellationRequested();
            var candidateToTry = attempts[attemptIndex];
            var outcome = PrepareSingleAnimationClipCandidateBackground(
                clip,
                candidateToTry,
                candidates,
                preferredMesh,
                preferredMeshId,
                currentMeshSnapshot,
                densityPercent,
                boneScale,
                showFullModelGroup,
                includeInactiveParts,
                allowMeshFallbackWithoutAvatar: attemptIndex == attempts.Count - 1,
                allowStaticBindPoseFallback: explicitUserTargetRequested && !candidateToTry.IsCurrentPreviewFallback,
                token);

            if (outcome.FrameCount > 0 && outcome.GlPayload != null)
            {
                RegisterActiveAnimatedDependencies(clip, outcome);
                State.ActivePreviewNeedsConnectionRefresh = false;
                return outcome;
            }

            if (bestStaticFallback == null && outcome.GlPayload != null)
            {
                bestStaticFallback = outcome;
            }

            lastOutcome = outcome;
        }

        var fallbackStatus = lastOutcome?.StatusMessage;
        if (string.IsNullOrWhiteSpace(fallbackStatus))
        {
            fallbackStatus = $"AnimationClip: {clip.m_Name} | Non-skeletal or curve-only clip (no compatible skeletal Avatar/Mesh target matched).";
        }

        var finalOutcome = bestStaticFallback
            ?? new PreparedAnimationClipPreviewOutcomeData
            {
                ClipName = clip.m_Name ?? string.Empty,
                SampleRate = clip.m_SampleRate > 0f ? clip.m_SampleRate : 30f,
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                StatusMessage = fallbackStatus!,
                SummaryText = BuildAnimationClipCurveSummaryText(clip, fallbackStatus)
            };

        _services.Coordinator.SetActivePreviewDependencyFiles(clip, finalOutcome.Avatar, finalOutcome.Mesh);
        State.ActivePreviewNeedsConnectionRefresh = Host.AssetsManager.LazyLoading
            && !Host.CanUseLazySemanticRelationCache(Host.GetCurrentCacheFolderPath());
        return finalOutcome;
    }

    private void RegisterActiveAnimatedDependencies(AnimationClip clip, PreparedAnimationClipPreviewOutcomeData outcome)
    {
        var depAssets = new List<AssetStudio.Object?> { clip, outcome.Avatar, outcome.Mesh };
        var glInfo = outcome.GlInfo ?? Host.AvatarGlFactory.InspectGlData(outcome.GlPayload, outcome.Mesh);
        foreach (var partMesh in glInfo.CompositePartMeshes)
        {
            depAssets.Add(partMesh);
        }

        _services.Coordinator.SetActivePreviewDependencyFiles(depAssets.ToArray());
    }

    private List<PreviewCandidateItem> BuildOrderedAnimationAttemptCandidates(
        AnimationClip clip,
        PreviewCandidateItem? activeCandidate,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        bool rebuildCandidateControls)
    {
        var attempts = new List<PreviewCandidateItem>();
        var seenPairs = new HashSet<string>(StringComparer.Ordinal);

        void TryAddAttempt(PreviewCandidateItem? item)
        {
            if (item == null || !IsCandidateEligibleForAnimationAttempt(clip, item))
            {
                return;
            }

            var pairKey = $"{item.AvatarId}|{item.MeshId}";
            if (seenPairs.Add(pairKey))
            {
                attempts.Add(item);
            }
        }

        TryAddAttempt(activeCandidate);
        if (rebuildCandidateControls && candidates != null)
        {
            foreach (var candidate in candidates.Where(c => !c.IsCurrentPreviewFallback))
            {
                if (attempts.Count >= 6)
                {
                    break;
                }

                TryAddAttempt(candidate);
            }

            foreach (var candidate in candidates.Where(c => c.IsCurrentPreviewFallback))
            {
                if (attempts.Count >= 6)
                {
                    break;
                }

                TryAddAttempt(candidate);
            }
        }

        if (attempts.Count == 0)
        {
            attempts.Add(new PreviewCandidateItem
            {
                AnimationClip = clip,
                Avatar = preferredAvatar,
                Mesh = preferredMesh,
                AvatarId = preferredAvatarId ?? string.Empty,
                MeshId = preferredMeshId ?? string.Empty
            });
        }

        return attempts;
    }

    private bool IsCandidateEligibleForAnimationAttempt(AnimationClip clip, PreviewCandidateItem item)
    {
        if (!item.IsCurrentPreviewFallback)
        {
            return true;
        }

        if (item.Avatar != null)
        {
            return IsAnimationClipCompatibleWithAvatar(clip, item.Avatar);
        }

        if (item.Mesh != null)
        {
            return IsAnimationClipCompatibleWithMesh(clip, item.Mesh);
        }

        return false;
    }

    private PreparedAnimationClipPreviewOutcomeData PrepareSingleAnimationClipCandidateBackground(
        AnimationClip clip,
        PreviewCandidateItem activeCandidate,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowMeshFallbackWithoutAvatar,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var targetCacheKey = BuildAnimationTargetCacheKey(
            clip,
            activeCandidate,
            showFullModelGroup,
            includeInactiveParts,
            densityPercent,
            boneScale);
        if (TryGetCachedSingleCandidateOutcome(
                clip,
                activeCandidate,
                candidates,
                targetCacheKey,
                showFullModelGroup,
                includeInactiveParts,
                densityPercent,
                boneScale,
                token,
                out var resolvedCandidate,
                out var resolvedTargetCacheKey,
                out var cachedOutcome))
        {
            return cachedOutcome;
        }

        Avatar? avatar = resolvedCandidate?.Avatar;
        Mesh? avatarMesh = resolvedCandidate?.Mesh;
        var effectiveCandidate = resolvedCandidate ?? activeCandidate;

        if (avatar == null)
        {
            var avatarlessOutcome = PrepareCandidateWithoutAvatarBackground(
                clip,
                avatarMesh,
                effectiveCandidate,
                candidates,
                preferredMesh,
                preferredMeshId,
                currentMeshSnapshot,
                densityPercent,
                boneScale,
                showFullModelGroup,
                includeInactiveParts,
                allowMeshFallbackWithoutAvatar,
                allowStaticBindPoseFallback,
                token);
            return CacheAnimationTargetOutcome(avatarlessOutcome, targetCacheKey, resolvedTargetCacheKey);
        }

        if (avatar.m_Avatar?.m_AvatarSkeleton?.m_Node == null)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = "AnimationClip: No Avatar found to preview animation."
            };
        }

        if (avatarMesh == null)
        {
            avatarMesh = _services.RigAndAvatar.ResolveFirstMeshForAvatar(avatar);
        }

        token.ThrowIfCancellationRequested();
        avatarMesh?.EnsureProcessed();

        var availableGroupPartCount = GetAvailableModelGroupPartCount(effectiveCandidate);
        var compositeOutcome = TryPrepareAvatarCompositePipelineBackground(
            clip,
            avatar,
            ref avatarMesh,
            ref availableGroupPartCount,
            candidates,
            effectiveCandidate,
            densityPercent,
            boneScale,
            showFullModelGroup,
            includeInactiveParts,
            allowStaticBindPoseFallback,
            token);
        if (compositeOutcome != null)
        {
            return CacheAnimationTargetOutcome(compositeOutcome, targetCacheKey, resolvedTargetCacheKey);
        }

        if (avatarMesh == null)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = "AnimationClip: No suitable mesh with bind poses found."
            };
        }

        var singleRigOutcome = PrepareSingleRigAnimationOutcomeBackground(
            clip,
            avatar,
            avatarMesh,
            candidates,
            effectiveCandidate,
            availableGroupPartCount,
            includeInactiveParts,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback,
            token);
        return CacheAnimationTargetOutcome(singleRigOutcome, targetCacheKey, resolvedTargetCacheKey);
    }

    private bool TryGetCachedSingleCandidateOutcome(
        AnimationClip clip,
        PreviewCandidateItem activeCandidate,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        AnimationTargetCacheKey targetCacheKey,
        bool showFullModelGroup,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        CancellationToken token,
        out PreviewCandidateItem? resolvedCandidate,
        out AnimationTargetCacheKey resolvedTargetCacheKey,
        [NotNullWhen(true)] out PreparedAnimationClipPreviewOutcomeData? cachedOutcome)
    {
        resolvedCandidate = null;
        resolvedTargetCacheKey = targetCacheKey;
        cachedOutcome = null;

        if (State.AnimationTargetPreviewCache.TryGet(targetCacheKey, out var cachedTargetOutcome)
            && cachedTargetOutcome?.GlPayload != null)
        {
            cachedOutcome = cachedTargetOutcome.WithCandidatesAndClip(candidates, clip);
            return true;
        }

        resolvedCandidate = ResolveAnimationClipPreviewCandidate(activeCandidate);
        token.ThrowIfCancellationRequested();

        if (resolvedCandidate != null)
        {
            resolvedTargetCacheKey = BuildAnimationTargetCacheKey(
                clip,
                resolvedCandidate,
                showFullModelGroup,
                includeInactiveParts,
                densityPercent,
                boneScale);
        }

        if (!resolvedTargetCacheKey.Equals(targetCacheKey)
            && State.AnimationTargetPreviewCache.TryGet(resolvedTargetCacheKey, out var cachedResolvedOutcome)
            && cachedResolvedOutcome?.GlPayload != null)
        {
            var cacheableResolved = cachedResolvedOutcome.WithoutClipReferences();
            var resolvedBytes = EstimatePreparedAnimationOutcomeBytes(
                cacheableResolved,
                Host.AvatarGlFactory.EstimateGlPayloadBytes);
            if (State.AnimationTargetPreviewCache.MaxEstimatedBytes <= 0
                || resolvedBytes <= State.AnimationTargetPreviewCache.MaxEstimatedBytes)
            {
                State.AnimationTargetPreviewCache.TrySet(targetCacheKey, cacheableResolved, resolvedBytes);
            }

            cachedOutcome = cachedResolvedOutcome.WithCandidatesAndClip(candidates, clip);
            return true;
        }

        return false;
    }

    private PreparedAnimationClipPreviewOutcomeData CacheAnimationTargetOutcome(
        PreparedAnimationClipPreviewOutcomeData outcome,
        AnimationTargetCacheKey targetCacheKey,
        AnimationTargetCacheKey resolvedTargetCacheKey)
    {
        if (outcome.GlPayload != null)
        {
            var cacheableOutcome = outcome.WithoutClipReferences();
            var estimatedBytes = EstimatePreparedAnimationOutcomeBytes(
                cacheableOutcome,
                Host.AvatarGlFactory.EstimateGlPayloadBytes);
            if (State.AnimationTargetPreviewCache.MaxEstimatedBytes <= 0
                || estimatedBytes <= State.AnimationTargetPreviewCache.MaxEstimatedBytes)
            {
                State.AnimationTargetPreviewCache.TrySet(targetCacheKey, cacheableOutcome, estimatedBytes);
                if (!resolvedTargetCacheKey.Equals(targetCacheKey))
                {
                    State.AnimationTargetPreviewCache.TrySet(resolvedTargetCacheKey, cacheableOutcome, estimatedBytes);
                }
            }
        }

        return outcome;
    }

    private static int GetAvailableModelGroupPartCount(PreviewCandidateItem candidate)
    {
        if (!candidate.IsModelGroup)
        {
            return 0;
        }

        return Math.Max(
            candidate.ModelGroupMeshCount,
            Math.Max(
                candidate.ModelGroupMeshInfos.Count,
                Math.Max(candidate.ModelGroupMeshIds.Count, candidate.ModelGroupMeshes.Count)));
    }

    private PreparedAnimationClipPreviewOutcomeData PrepareCandidateWithoutAvatarBackground(
        AnimationClip clip,
        Mesh? avatarMesh,
        PreviewCandidateItem effectiveCandidate,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowMeshFallbackWithoutAvatar,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        if (avatarMesh != null)
        {
            if (TryPrepareAnimationClipWithRendererSkeletonBackground(
                    clip,
                    avatarMesh,
                    effectiveCandidate.MeshId,
                    currentMeshSnapshot,
                    densityPercent,
                    boneScale,
                    showFullModelGroup,
                    includeInactiveParts,
                    allowStaticBindPoseFallback,
                    token,
                    out var fallbackOutcome,
                    candidates,
                    effectiveCandidate)
                && fallbackOutcome != null)
            {
                return fallbackOutcome;
            }

            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = $"AnimationClip: {clip.m_Name} | Mesh target found, but no usable animation tracks matched {avatarMesh.m_Name}."
            };
        }

        if (allowMeshFallbackWithoutAvatar
            && TryPrepareAnimationClipWithRendererSkeletonBackground(
                clip,
                preferredMesh,
                preferredMeshId,
                currentMeshSnapshot,
                densityPercent,
                boneScale,
                showFullModelGroup,
                includeInactiveParts,
                allowStaticBindPoseFallback,
                token,
                out var meshFallbackOutcome,
                candidates,
                effectiveCandidate)
            && meshFallbackOutcome != null)
        {
            return meshFallbackOutcome;
        }

        return new PreparedAnimationClipPreviewOutcomeData
        {
            Candidates = candidates,
            SelectedCandidate = effectiveCandidate,
            StatusMessage = $"AnimationClip: {clip.m_Name} | Non-skeletal or curve-only clip (no compatible Avatar or skeletal mesh target)."
        };
    }

    private PreparedAnimationClipPreviewOutcomeData? TryPrepareAvatarCompositePipelineBackground(
        AnimationClip clip,
        Avatar avatar,
        ref Mesh? avatarMesh,
        ref int availableGroupPartCount,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem effectiveCandidate,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        var meshHasBindPose = avatarMesh?.m_BindPose is { Length: > 0 }
            && avatarMesh.m_Skin is { Length: > 0 }
            && avatarMesh.m_Skin.Length >= avatarMesh.m_VertexCount;
        var shouldUseCompositePipeline = (showFullModelGroup && availableGroupPartCount > 1)
            || !meshHasBindPose
            || avatarMesh == null;

        var avatarSkeletonKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar);
        var defaultSkeleton = Host.MeshPreview.RigCache.GetOrAddSkeleton(
            avatarSkeletonKey,
            () => MeshPreviewSkeletonBuilder.TryBuildAvatarSkeletonFromDefaultPose(
                avatar,
                out var builtSkeleton)
                ? builtSkeleton
                : null,
            out _);

        if (!shouldUseCompositePipeline || defaultSkeleton == null)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        var partSpecs = _services.ModelGroup.BuildCompositeAvatarPartSpecsForCandidate(
            avatar,
            defaultSkeleton,
            effectiveCandidate,
            avatarMesh,
            includeAllGroupParts: showFullModelGroup && availableGroupPartCount > 1,
            includeInactiveParts: includeInactiveParts,
            token,
            out var primaryCompositeMesh,
            out var resolvedGroupPartCount,
            out var hiddenInactivePartCount,
            out var totalInactivePartCount,
            densityPercent: densityPercent);
        availableGroupPartCount = resolvedGroupPartCount > 0 ? resolvedGroupPartCount : availableGroupPartCount;
        if (primaryCompositeMesh != null)
        {
            avatarMesh = primaryCompositeMesh;
        }

        if (partSpecs.Count <= 1
            && !(partSpecs.Count == 1 && !partSpecs[0].IsSkinned)
            && !(partSpecs.Count == 1 && hiddenInactivePartCount > 0)
            && !(partSpecs.Count == 0 && defaultSkeleton.NodeCount >= 2))
        {
            return null;
        }

        var compositeCacheKey = BuildCompositePreviewCacheKey(
            clip,
            avatar,
            avatarMesh,
            effectiveCandidate,
            partSpecs,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback,
            includeInactiveParts);
        if (TryGetPreparedCompositePreview(compositeCacheKey, out var cachedCompositeOutcome)
            && cachedCompositeOutcome != null)
        {
            return cachedCompositeOutcome.WithCandidatesAndClip(candidates, clip);
        }

        var compositeOutcome = PrepareCompositeAvatarAnimationOutcome(
            clip,
            avatar,
            avatarMesh,
            defaultSkeleton,
            partSpecs,
            candidates,
            effectiveCandidate,
            availableGroupPartCount,
            hiddenInactivePartCount,
            totalInactivePartCount,
            includeInactiveParts,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback,
            token);
        if (compositeOutcome != null)
        {
            RememberPreparedCompositePreview(compositeCacheKey, compositeOutcome);
        }

        return compositeOutcome;
    }

    private PreparedAnimationClipPreviewOutcomeData PrepareSingleRigAnimationOutcomeBackground(
        AnimationClip clip,
        Avatar avatar,
        Mesh avatarMesh,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem effectiveCandidate,
        int availableGroupPartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        var avatarKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatar);
        var meshKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(avatarMesh);
        var rigKey = $"{avatarKey}|{meshKey}";
        var rigData = Host.MeshPreview.RigCache.GetOrAddRig(
            rigKey,
            () => PreparedAnimationRigData.TryBuild(rigKey, avatar, avatarMesh),
            out _);

        if (rigData == null)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = "AnimationClip: No suitable mesh with bind poses found."
            };
        }

        var clipKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(clip);
        if (!string.IsNullOrEmpty(clipKey))
        {
            Host.MeshPreview.RigCache.RememberClipTarget(clipKey, rigKey);
        }

        token.ThrowIfCancellationRequested();

        var defaultPose = avatar.m_Avatar?.m_DefaultPose?.m_X ?? avatar.m_Avatar?.m_AvatarSkeletonPose?.m_X;
        var useFullAvatarSkeleton = rigData.HasFullAvatarSkeleton && defaultPose != null && defaultPose.Length > 0;
        var tracks = ExtractSingleRigAnimationTracks(clip, avatar, rigData, useFullAvatarSkeleton);
        var animatedBlendShapes = Scene3DBlendShapes.ExtractFromClip(avatarMesh, clip);
        var hasAnimatedBlendShapes = animatedBlendShapes?.HasAnimatedWeights == true;

        if (tracks.TotalTrackCount == 0 && !hasAnimatedBlendShapes && clip.m_MuscleClip?.m_Clip == null)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = "AnimationClip: No muscle clip data."
            };
        }

        tracks.SortAll();
        token.ThrowIfCancellationRequested();

        return EvaluateAndBuildSingleRigOutcome(
            clip,
            avatar,
            avatarMesh,
            rigData,
            defaultPose,
            useFullAvatarSkeleton,
            tracks,
            animatedBlendShapes,
            hasAnimatedBlendShapes,
            candidates,
            effectiveCandidate,
            availableGroupPartCount,
            includeInactiveParts,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback,
            token);
    }

    private static AnimationTrackSet ExtractSingleRigAnimationTracks(
        AnimationClip clip,
        Avatar avatar,
        PreparedAnimationRigData rigData,
        bool useFullAvatarSkeleton)
    {
        var skeleton = rigData.Skeleton;
        var muscleClip = clip.m_MuscleClip;
        var tracks = new AnimationTrackSet();

        if (muscleClip?.m_Clip != null)
        {
            var innerClip = muscleClip.m_Clip;
            var bindings = clip.m_ClipBindingConstant ?? innerClip.ConvertValueArrayToGenericBinding();
            if (bindings?.genericBindings != null)
            {
                MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                    innerClip,
                    bindings,
                    muscleClip.m_StopTime,
                    useFullAvatarSkeleton ? rigData.TryResolveAvatarNodeBinding : rigData.TryResolveBindingBone,
                    useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                    tracks,
                    updateMaxTimeBeforeBoundsCheck: true);
            }

            if (AssetExportHelper.IsHumanoidAvatar(avatar)
                && muscleClip.m_IndexArray?.Length > HumanoidMuscleDecoder.RootSlotOffset)
            {
                MeshPreviewAnimationEvaluator.ExtractHumanoidMuscleTracks(
                    clip,
                    avatar,
                    skeleton,
                    useFullAvatarSkeleton ? rigData.AvatarNodePathToIdx : rigData.MeshBonePathToIdx,
                    useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                    tracks,
                    targetAvatarNodeIndices: useFullAvatarSkeleton);
            }
        }

        if (tracks.TotalTrackCount == 0)
        {
            var pathMap = useFullAvatarSkeleton ? rigData.AvatarNodePathToIdx : rigData.MeshBonePathToIdx;
            bool TryResolveCurvePath(string? path, out int targetIdx)
            {
                return MeshPreviewSkeletonBuilder.TryResolvePathAlias(pathMap, path, out targetIdx);
            }

            MeshPreviewAnimationEvaluator.ExtractLegacyCurves(
                clip,
                TryResolveCurvePath,
                useFullAvatarSkeleton ? rigData.ShouldUseAvatarNodeBinding : rigData.ShouldUseBinding,
                tracks);
        }

        return tracks;
    }

    private PreparedAnimationClipPreviewOutcomeData EvaluateAndBuildSingleRigOutcome(
        AnimationClip clip,
        Avatar avatar,
        Mesh avatarMesh,
        PreparedAnimationRigData rigData,
        XForm[]? defaultPose,
        bool useFullAvatarSkeleton,
        AnimationTrackSet tracks,
        Scene3DBlendShapes? animatedBlendShapes,
        bool hasAnimatedBlendShapes,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem effectiveCandidate,
        int availableGroupPartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        var skeleton = rigData.Skeleton;
        var referenceMesh = rigData.GetOrBuildReferenceMesh(densityPercent);
        if (tracks.TotalTrackCount == 0 && !hasAnimatedBlendShapes)
        {
            return BuildSingleRigStaticBindPoseOutcome(
                clip,
                avatar,
                avatarMesh,
                rigData,
                referenceMesh,
                candidates,
                effectiveCandidate,
                availableGroupPartCount,
                includeInactiveParts,
                densityPercent,
                boneScale,
                allowStaticBindPoseFallback);
        }

        var sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        var stopTime = clip.m_MuscleClip?.m_StopTime ?? 0f;
        var activeMaxTime = Math.Max(tracks.MaxTime, animatedBlendShapes?.EndTime ?? 0f);
        var maxTime = activeMaxTime > 0 ? activeMaxTime : stopTime > 0 ? stopTime : 1f;

        global::OpenTK.Mathematics.Vector3[][] allFrames;
        global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices;
        int[] renderParentIndices;
        float resolvedSampleRate;

        if (useFullAvatarSkeleton && defaultPose != null)
        {
            MeshPreviewAnimationEvaluator.EvaluateFramesFromAvatarSkeletonTracks(
                avatarMesh,
                skeleton,
                defaultPose,
                rigData.DeformChainMask,
                rigData.WeightedBoneMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out allFrames,
                out allBoneMatrices,
                out renderParentIndices,
                out resolvedSampleRate,
                out _);
        }
        else
        {
            MeshPreviewAnimationEvaluator.EvaluateFramesFromTracks(
                avatarMesh,
                skeleton.RestBonePositions,
                skeleton.MeshParentIndices,
                skeleton.MeshBoneNames,
                skeleton.BindPoseInverses,
                rigData.DeformChainMask,
                rigData.WeightedBoneMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                defaultPose,
                skeleton.MeshBoneToSkelNode,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out allFrames,
                out allBoneMatrices,
                out renderParentIndices,
                out resolvedSampleRate,
                out _);
        }

        token.ThrowIfCancellationRequested();

        var animatedGlPayload = Host.AvatarGlFactory.PrepareAnimatedAvatarGlData(
            avatarMesh,
            allFrames,
            allBoneMatrices,
            renderParentIndices,
            resolvedSampleRate,
            skeleton.MeshBoneNames,
            densityPercent,
            boneScale,
            rigData.SourceVertexData,
            rigData.SourceMeshMin,
            rigData.SourceMeshMax,
            referenceMesh,
            animatedBlendShapes);
        var animatedGlInfo = Host.AvatarGlFactory.InspectGlData(animatedGlPayload, avatarMesh);

        var targetStatus = effectiveCandidate.IsModelGroup
            ? $" | Model group: {(!string.IsNullOrWhiteSpace(effectiveCandidate.ModelGroupName) ? effectiveCandidate.ModelGroupName : effectiveCandidate.ModelGroupId)} ({effectiveCandidate.ModelGroupMeshCount:N0} parts) | Representative mesh: {avatarMesh.m_Name}"
            : $" | Mesh: {avatarMesh.m_Name}";

        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = resolvedSampleRate,
            Candidates = candidates,
            SelectedCandidate = effectiveCandidate,
            Avatar = avatar,
            Mesh = avatarMesh,
            GlPayload = animatedGlPayload,
            GlInfo = animatedGlInfo,
            MaterialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(animatedGlPayload, avatarMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = allFrames.Length,
            StatusMessage = $"Animation Preview | Clip: {clip.m_Name}{targetStatus} | Frames: {allFrames.Length} | FPS: {resolvedSampleRate} | Tracks: {tracks.TotalTrackCount}"
        };
    }

    private PreparedAnimationClipPreviewOutcomeData BuildSingleRigStaticBindPoseOutcome(
        AnimationClip clip,
        Avatar avatar,
        Mesh avatarMesh,
        PreparedAnimationRigData rigData,
        PreviewMeshGeometry? referenceMesh,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem effectiveCandidate,
        int availableGroupPartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback)
    {
        if (!allowStaticBindPoseFallback)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = effectiveCandidate,
                StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks matched skeletal rig {avatar.m_Name} -> {avatarMesh.m_Name}."
            };
        }

        var skeleton = rigData.Skeleton;
        var staticGlPayload = Host.AvatarGlFactory.PrepareStaticAvatarGlData(
            avatarMesh,
            skeleton.RestBonePositions,
            skeleton.MeshParentIndices,
            skeleton.MeshBoneNames,
            densityPercent,
            boneScale,
            rigData.SourceVertexData,
            rigData.SourceMeshMin,
            rigData.SourceMeshMax,
            referenceMesh);
        var staticGlInfo = Host.AvatarGlFactory.InspectGlData(staticGlPayload, avatarMesh);

        return new PreparedAnimationClipPreviewOutcomeData
        {
            Candidates = candidates,
            SelectedCandidate = effectiveCandidate,
            Avatar = avatar,
            Mesh = avatarMesh,
            GlPayload = staticGlPayload,
            GlInfo = staticGlInfo,
            MaterialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(staticGlPayload, avatarMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = 0,
            StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks extracted, showing bind pose | Bones: {skeleton.MeshBoneCount}"
        };
    }

    private PreparedAnimationClipPreviewOutcomeData? PrepareCompositeAvatarAnimationOutcome(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        AvatarDefaultSkeletonData defaultSkeleton,
        IReadOnlyList<AvatarPartSpec> partSpecs,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem activeCandidate,
        int availableGroupPartCount,
        int hiddenInactivePartCount,
        int totalInactivePartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback,
        CancellationToken token)
    {
        var rigDisplayName = !string.IsNullOrWhiteSpace(avatar?.m_Name)
            ? avatar!.m_Name
            : !string.IsNullOrWhiteSpace(activeCandidate.ModelGroupName)
                ? activeCandidate.ModelGroupName
                : primaryMesh?.m_Name ?? "Rig";

        BuildCompositeSkeletonMasks(defaultSkeleton, partSpecs, out var activeNodeMask, out var deformChainMask);
        var tracks = ExtractCompositeAvatarAnimationTracks(clip, avatar, defaultSkeleton, deformChainMask);
        var effectivePartSpecs = EnrichCompositePartsWithBlendShapes(
            clip,
            partSpecs,
            out var hasAnyCompositeBlendShapes,
            out var maxCompositeBlendShapeEndTime);

        if (tracks.TotalTrackCount == 0 && !hasAnyCompositeBlendShapes && clip.m_MuscleClip?.m_Clip == null)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                AvailableGroupPartCount = availableGroupPartCount,
                StatusMessage = "AnimationClip: No muscle clip data."
            };
        }

        tracks.SortAll();
        token.ThrowIfCancellationRequested();

        if (tracks.TotalTrackCount == 0 && !hasAnyCompositeBlendShapes)
        {
            return BuildCompositeStaticRestPoseOutcome(
                clip,
                avatar,
                primaryMesh,
                rigDisplayName,
                defaultSkeleton,
                effectivePartSpecs,
                candidates,
                activeCandidate,
                availableGroupPartCount,
                hiddenInactivePartCount,
                totalInactivePartCount,
                includeInactiveParts,
                densityPercent,
                boneScale,
                allowStaticBindPoseFallback);
        }

        return BuildCompositeAnimatedOutcome(
            clip,
            avatar,
            primaryMesh,
            rigDisplayName,
            defaultSkeleton,
            activeNodeMask,
            deformChainMask,
            tracks,
            maxCompositeBlendShapeEndTime,
            effectivePartSpecs,
            candidates,
            activeCandidate,
            availableGroupPartCount,
            hiddenInactivePartCount,
            totalInactivePartCount,
            includeInactiveParts,
            densityPercent,
            boneScale,
            token);
    }

    private static void BuildCompositeSkeletonMasks(
        AvatarDefaultSkeletonData defaultSkeleton,
        IReadOnlyList<AvatarPartSpec> partSpecs,
        out bool[] activeNodeMask,
        out bool[] deformChainMask)
    {
        var skinnedPartPairs = new List<(Mesh Mesh, int[] BoneToNodeMap)>();
        var rigidAttachNodes = new List<int>();
        for (var i = 0; i < partSpecs.Count; i++)
        {
            var part = partSpecs[i];
            if (part.IsSkinned && part.BoneToSkeletonNodeMap != null)
            {
                skinnedPartPairs.Add((part.Mesh, part.BoneToSkeletonNodeMap));
            }
            else if (!part.IsSkinned && part.RigidAttachNodeIndex >= 0)
            {
                rigidAttachNodes.Add(part.RigidAttachNodeIndex);
            }
        }

        MeshPreviewSkeletonBuilder.BuildCompositeAvatarDeformChainMasks(
            defaultSkeleton,
            skinnedPartPairs,
            rigidAttachNodes,
            out activeNodeMask,
            out deformChainMask);
    }

    private static AnimationTrackSet ExtractCompositeAvatarAnimationTracks(
        AnimationClip clip,
        Avatar? avatar,
        AvatarDefaultSkeletonData defaultSkeleton,
        bool[] deformChainMask)
    {
        bool TryResolveBindingNode(GenericBinding binding, out int nodeIdx) =>
            defaultSkeleton.TryResolveBindingNode(avatar, binding, out nodeIdx);

        bool ShouldUseNode(int nodeIdx) =>
            nodeIdx >= 0 && nodeIdx < deformChainMask.Length && deformChainMask[nodeIdx];

        var muscleClip = clip.m_MuscleClip;
        var tracks = new AnimationTrackSet();
        if (muscleClip?.m_Clip != null)
        {
            var innerClip = muscleClip.m_Clip;
            var bindings = clip.m_ClipBindingConstant ?? innerClip.ConvertValueArrayToGenericBinding();
            if (bindings?.genericBindings != null)
            {
                MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                    innerClip,
                    bindings,
                    muscleClip.m_StopTime,
                    TryResolveBindingNode,
                    ShouldUseNode,
                    tracks,
                    updateMaxTimeBeforeBoundsCheck: true);
            }

            if (avatar != null
                && AssetExportHelper.IsHumanoidAvatar(avatar)
                && muscleClip.m_IndexArray?.Length > HumanoidMuscleDecoder.RootSlotOffset)
            {
                MeshPreviewAnimationEvaluator.ExtractHumanoidMuscleTracksForAvatarSkeleton(
                    clip,
                    avatar,
                    defaultSkeleton,
                    ShouldUseNode,
                    tracks);
            }
        }

        if (tracks.TotalTrackCount == 0)
        {
            MeshPreviewAnimationEvaluator.ExtractLegacyCurves(
                clip,
                defaultSkeleton.TryResolvePathNode,
                ShouldUseNode,
                tracks);
        }

        return tracks;
    }

    private static IReadOnlyList<AvatarPartSpec> EnrichCompositePartsWithBlendShapes(
        AnimationClip clip,
        IReadOnlyList<AvatarPartSpec> partSpecs,
        out bool hasAnyCompositeBlendShapes,
        out float maxCompositeBlendShapeEndTime)
    {
        hasAnyCompositeBlendShapes = false;
        maxCompositeBlendShapeEndTime = 0f;
        if (partSpecs.Count == 0)
        {
            return partSpecs;
        }

        var batchInputs = new (Mesh Mesh, float[]? BaseWeights, string? RendererPath)[partSpecs.Count];
        for (var i = 0; i < partSpecs.Count; i++)
        {
            var spec = partSpecs[i];
            batchInputs[i] = (spec.Mesh, null, spec.GameObjectName);
        }

        var batchBlendShapes = Scene3DBlendShapes.ExtractFromClipBatch(clip, batchInputs);
        List<AvatarPartSpec>? enrichedSpecs = null;
        for (var i = 0; i < partSpecs.Count; i++)
        {
            var spec = partSpecs[i];
            var partBlendShapes = i < batchBlendShapes.Length ? batchBlendShapes[i] : null;
            if (partBlendShapes != null)
            {
                if (partBlendShapes.HasAnimatedWeights)
                {
                    hasAnyCompositeBlendShapes = true;
                    maxCompositeBlendShapeEndTime = Math.Max(maxCompositeBlendShapeEndTime, partBlendShapes.EndTime);
                }

                if (enrichedSpecs == null)
                {
                    enrichedSpecs = new List<AvatarPartSpec>(partSpecs.Count);
                    for (var prev = 0; prev < i; prev++)
                    {
                        enrichedSpecs.Add(partSpecs[prev]);
                    }
                }

                enrichedSpecs.Add(new AvatarPartSpec
                {
                    Mesh = spec.Mesh,
                    MeshAssetId = spec.MeshAssetId,
                    RendererAssetId = spec.RendererAssetId,
                    RendererType = spec.RendererType,
                    GameObjectName = spec.GameObjectName,
                    IsSkinned = spec.IsSkinned,
                    BoneToSkeletonNodeMap = spec.BoneToSkeletonNodeMap,
                    RigidAttachNodeIndex = spec.RigidAttachNodeIndex,
                    RigidLocalOffset = spec.RigidLocalOffset,
                    BlendShapes = partBlendShapes
                });
            }
            else
            {
                enrichedSpecs?.Add(spec);
            }
        }

        return enrichedSpecs ?? partSpecs;
    }

    private PreparedAnimationClipPreviewOutcomeData BuildCompositeStaticRestPoseOutcome(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        string rigDisplayName,
        AvatarDefaultSkeletonData defaultSkeleton,
        IReadOnlyList<AvatarPartSpec> effectivePartSpecs,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem activeCandidate,
        int availableGroupPartCount,
        int hiddenInactivePartCount,
        int totalInactivePartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        bool allowStaticBindPoseFallback)
    {
        if (!allowStaticBindPoseFallback)
        {
            return new PreparedAnimationClipPreviewOutcomeData
            {
                Candidates = candidates,
                SelectedCandidate = activeCandidate,
                AvailableGroupPartCount = availableGroupPartCount,
                StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks matched skeletal rig {rigDisplayName}."
            };
        }

        var staticGlPayload = effectivePartSpecs.Count > 0
            ? Host.AvatarGlFactory.PrepareCompositeStaticAvatarGlData(
                effectivePartSpecs,
                defaultSkeleton.RestWorldPositions,
                defaultSkeleton.RestWorldMatrices,
                defaultSkeleton.ParentIndices,
                defaultSkeleton.NodeNames,
                densityPercent,
                boneScale)
            : Host.AvatarGlFactory.PrepareSkeletonOnlyAvatarGlData(
                defaultSkeleton.RestWorldPositions,
                defaultSkeleton.ParentIndices,
                defaultSkeleton.NodeNames,
                boneScale);
        var staticGlInfo = Host.AvatarGlFactory.InspectGlData(staticGlPayload, primaryMesh);

        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f,
            Candidates = candidates,
            SelectedCandidate = activeCandidate,
            Avatar = avatar,
            Mesh = primaryMesh,
            GlPayload = staticGlPayload,
            GlInfo = staticGlInfo,
            MaterialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(staticGlPayload, primaryMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            HiddenInactivePartCount = hiddenInactivePartCount,
            TotalInactivePartCount = totalInactivePartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = 0,
            StatusMessage = $"AnimationClip: {clip.m_Name} | No animation tracks extracted, showing rest pose | Parts: {staticGlInfo.PartCount} | Bones: {defaultSkeleton.NodeCount}"
        };
    }

    private PreparedAnimationClipPreviewOutcomeData? BuildCompositeAnimatedOutcome(
        AnimationClip clip,
        Avatar? avatar,
        Mesh? primaryMesh,
        string rigDisplayName,
        AvatarDefaultSkeletonData defaultSkeleton,
        bool[] activeNodeMask,
        bool[] deformChainMask,
        AnimationTrackSet tracks,
        float maxCompositeBlendShapeEndTime,
        IReadOnlyList<AvatarPartSpec> effectivePartSpecs,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem activeCandidate,
        int availableGroupPartCount,
        int hiddenInactivePartCount,
        int totalInactivePartCount,
        bool includeInactiveParts,
        float densityPercent,
        float boneScale,
        CancellationToken token)
    {
        var sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        var stopTime = clip.m_MuscleClip?.m_StopTime ?? 0f;
        var activeMaxTime = Math.Max(tracks.MaxTime, maxCompositeBlendShapeEndTime);
        var maxTime = activeMaxTime > 0 ? activeMaxTime : stopTime > 0 ? stopTime : 1f;

        if (!MeshPreviewAnimationEvaluator.EvaluateAvatarSkeletonFrames(
                defaultSkeleton,
                activeNodeMask,
                deformChainMask,
                tracks.PosTracks,
                tracks.RotTracks,
                tracks.ScaleTracks,
                sampleRate,
                maxTime,
                useCeilingFrameCount: false,
                failIfAllTracksFiltered: false,
                out var allNodeFrames,
                out var allNodeWorldMatrices,
                out var renderParentIndices,
                out var resolvedSampleRate,
                out _))
        {
            return null;
        }

        token.ThrowIfCancellationRequested();

        var animatedGlPayload = Host.AvatarGlFactory.PrepareCompositeAnimatedAvatarGlData(
            effectivePartSpecs,
            allNodeFrames,
            allNodeWorldMatrices,
            renderParentIndices,
            resolvedSampleRate,
            defaultSkeleton.NodeNames,
            densityPercent,
            boneScale);

        if (animatedGlPayload == null)
        {
            return null;
        }

        var animatedGlInfo = Host.AvatarGlFactory.InspectGlData(animatedGlPayload, primaryMesh);
        var renderedParts = animatedGlInfo.PartCount;
        var groupLabel = !string.IsNullOrWhiteSpace(activeCandidate.ModelGroupName)
            ? activeCandidate.ModelGroupName
            : rigDisplayName;
        var renderedPartWord = renderedParts == 1 ? "part" : "parts";
        var targetStatus = !includeInactiveParts && hiddenInactivePartCount > 0
            ? $" | Full Object: {groupLabel} ({renderedParts:N0} {renderedPartWord}, {hiddenInactivePartCount:N0} inactive hidden)"
            : renderedParts > 1
                ? $" | Full Object: {groupLabel} ({renderedParts:N0} parts)"
                : animatedGlInfo.IsSkeletonOnly
                    ? $" | Skeleton only: {rigDisplayName}"
                    : $" | Mesh: {primaryMesh?.m_Name ?? rigDisplayName}";

        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = resolvedSampleRate,
            Candidates = candidates,
            SelectedCandidate = activeCandidate,
            Avatar = avatar,
            Mesh = primaryMesh,
            GlPayload = animatedGlPayload,
            GlInfo = animatedGlInfo,
            MaterialParts = _services.ModelGroup.BuildCompositeMaterialPartsFromGlData(animatedGlPayload, primaryMesh),
            AvailableGroupPartCount = availableGroupPartCount,
            HiddenInactivePartCount = hiddenInactivePartCount,
            TotalInactivePartCount = totalInactivePartCount,
            IncludeInactiveParts = includeInactiveParts,
            FrameCount = allNodeFrames.Length,
            StatusMessage = $"Animation Preview | Clip: {clip.m_Name}{targetStatus} | Frames: {allNodeFrames.Length} | FPS: {resolvedSampleRate} | Tracks: {tracks.TotalTrackCount}"
        };
    }

    private bool TryPrepareAnimationClipWithRendererSkeletonBackground(
        AnimationClip clip,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        bool allowStaticBindPoseFallback,
        CancellationToken token,
        out PreparedAnimationClipPreviewOutcomeData? outcome,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        outcome = null;
        var meshes = CollectRendererSkeletonCandidateMeshes(clip, preferredMesh, preferredMeshId, currentMeshSnapshot);

        Mesh? staticMesh = null;
        global::OpenTK.Mathematics.Vector3[]? staticBonePositions = null;
        int[]? staticParentIndices = null;
        string[]? staticBoneNames = null;
        string? lastReason = null;
        var clipBindingPaths = GetCachedOrExtractTransformBindingPaths(clip);

        foreach (var mesh in meshes)
        {
            token.ThrowIfCancellationRequested();
            mesh.EnsureProcessed();
            _services.ModelGroup.EnsureLocalHierarchyObjectsLoadedForMesh(mesh, token);
            var renderer = _services.RigAndAvatar.FindSkinnedRendererForAvatarMesh(null, mesh);
            if (renderer == null && !Host.CanUseLazySemanticRelationCache(Host.GetCurrentCacheFolderPath()))
            {
                _services.Dependencies.EnsureMeshPreviewDependenciesLoaded(mesh, token);
                _services.ModelGroup.EnsureLocalHierarchyObjectsLoadedForMesh(mesh, token);
                renderer = _services.RigAndAvatar.FindSkinnedRendererForAvatarMesh(null, mesh);
            }

            if (renderer == null)
            {
                continue;
            }

            if (TryPrepareTransformHierarchyCompositeBackground(
                    clip,
                    mesh,
                    renderer,
                    clipBindingPaths,
                    densityPercent,
                    boneScale,
                    showFullModelGroup,
                    includeInactiveParts,
                    candidates,
                    selectedCandidate,
                    token,
                    out var transformOutcome,
                    out var shouldReturnTransformResult))
            {
                outcome = transformOutcome;
                return shouldReturnTransformResult;
            }

            if (!MeshPreviewRigAndAvatarService.TryBuildSkeletonFromSkinnedRenderer(
                    null,
                    mesh,
                    renderer,
                    out var bonePositions,
                    out var parentIndices,
                    out var boneNames))
            {
                continue;
            }

            if (staticMesh == null
                && allowStaticBindPoseFallback
                && !MeshPreviewGeometryHelpers.AreSamePreviewObject(mesh, currentMeshSnapshot))
            {
                staticMesh = mesh;
                staticBonePositions = bonePositions;
                staticParentIndices = parentIndices;
                staticBoneNames = boneNames;
            }

            if (TryBuildAnimationFramesFromRendererSkeleton(
                    clip,
                    mesh,
                    renderer,
                    bonePositions,
                    parentIndices,
                    boneNames,
                    out var allFrames,
                    out var allBoneMatrices,
                    out var renderParentIndices,
                    out var sampleRate,
                    out var trackCount,
                    out lastReason))
            {
                token.ThrowIfCancellationRequested();
                outcome = BuildRendererSkeletonAnimatedOutcome(
                    clip,
                    mesh,
                    allFrames,
                    allBoneMatrices,
                    renderParentIndices,
                    sampleRate,
                    boneNames,
                    trackCount,
                    densityPercent,
                    boneScale,
                    candidates,
                    selectedCandidate);
                return true;
            }
        }

        if (allowStaticBindPoseFallback && staticMesh != null && staticBonePositions != null && staticParentIndices != null)
        {
            token.ThrowIfCancellationRequested();
            outcome = BuildRendererSkeletonStaticOutcome(
                clip,
                staticMesh,
                staticBonePositions,
                staticParentIndices,
                staticBoneNames,
                densityPercent,
                boneScale,
                lastReason,
                candidates,
                selectedCandidate);
            return true;
        }

        return false;
    }

    private PreparedAnimationClipPreviewOutcomeData BuildRendererSkeletonAnimatedOutcome(
        AnimationClip clip,
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[][] allFrames,
        global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        int[] renderParentIndices,
        float sampleRate,
        string[] boneNames,
        int trackCount,
        float densityPercent,
        float boneScale,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        var animatedGlPayload = Host.AvatarGlFactory.PrepareAnimatedAvatarGlData(
            mesh,
            allFrames,
            allBoneMatrices,
            renderParentIndices,
            sampleRate,
            boneNames,
            densityPercent,
            boneScale);
        var animatedGlInfo = Host.AvatarGlFactory.InspectGlData(animatedGlPayload, mesh);

        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = sampleRate,
            Candidates = candidates,
            SelectedCandidate = selectedCandidate,
            Avatar = null,
            Mesh = mesh,
            GlPayload = animatedGlPayload,
            GlInfo = animatedGlInfo,
            FrameCount = allFrames.Length,
            StatusMessage = $"Animation Preview | Clip: {clip.m_Name} | Mesh target: {mesh.m_Name} | Frames: {allFrames.Length} | FPS: {sampleRate:0.##} | Tracks: {trackCount}"
        };
    }

    private PreparedAnimationClipPreviewOutcomeData BuildRendererSkeletonStaticOutcome(
        AnimationClip clip,
        Mesh staticMesh,
        global::OpenTK.Mathematics.Vector3[] staticBonePositions,
        int[] staticParentIndices,
        string[]? staticBoneNames,
        float densityPercent,
        float boneScale,
        string? lastReason,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate)
    {
        var staticGlPayload = Host.AvatarGlFactory.PrepareStaticAvatarGlData(
            staticMesh,
            staticBonePositions,
            staticParentIndices,
            staticBoneNames,
            densityPercent,
            boneScale);
        var staticGlInfo = Host.AvatarGlFactory.InspectGlData(staticGlPayload, staticMesh);

        return new PreparedAnimationClipPreviewOutcomeData
        {
            ClipName = clip.m_Name ?? string.Empty,
            SampleRate = clip.m_SampleRate > 0f ? clip.m_SampleRate : 30f,
            Candidates = candidates,
            SelectedCandidate = selectedCandidate,
            Avatar = null,
            Mesh = staticMesh,
            GlPayload = staticGlPayload,
            GlInfo = staticGlInfo,
            FrameCount = 0,
            StatusMessage = $"AnimationClip: {clip.m_Name} | No matching animation tracks for mesh {staticMesh.m_Name}; showing renderer skeleton. {lastReason}"
        };
    }

    private List<Mesh> CollectRendererSkeletonCandidateMeshes(
        AnimationClip clip,
        Mesh? preferredMesh,
        string? preferredMeshId,
        Mesh? currentMeshSnapshot)
    {
        var meshes = new List<Mesh>();
        void AddMesh(Mesh? mesh)
        {
            if (mesh != null && !meshes.Any(existing => MeshPreviewGeometryHelpers.AreSamePreviewObject(existing, mesh)))
            {
                meshes.Add(mesh);
            }
        }

        AddMesh(preferredMesh);
        if (preferredMesh == null && !string.IsNullOrWhiteSpace(preferredMeshId))
        {
            AddMesh(_services.Coordinator.ResolveMeshPreviewCandidate(preferredMeshId));
        }

        if (currentMeshSnapshot != null && IsAnimationClipCompatibleWithMesh(clip, currentMeshSnapshot))
        {
            AddMesh(currentMeshSnapshot);
        }

        if (meshes.Count == 0)
        {
            var firstMeshId = LoadAnimationClipMeshAssetIdsForPreview(clip).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstMeshId))
            {
                AddMesh(_services.Coordinator.ResolveMeshPreviewCandidate(firstMeshId));
            }
        }

        return meshes;
    }

    private bool TryPrepareTransformHierarchyCompositeBackground(
        AnimationClip clip,
        Mesh mesh,
        SkinnedMeshRenderer renderer,
        HashSet<uint> clipBindingPaths,
        float densityPercent,
        float boneScale,
        bool showFullModelGroup,
        bool includeInactiveParts,
        IReadOnlyList<PreviewCandidateItem>? candidates,
        PreviewCandidateItem? selectedCandidate,
        CancellationToken token,
        out PreparedAnimationClipPreviewOutcomeData? outcome,
        out bool result)
    {
        outcome = null;
        result = false;

        // Primary path for Avatar-less Generic Transform rigs (including rigs with zeroed Mesh.m_BoneNameHashes,
        // nested Animators, intermediate non-SMR bones, and multi-SMR character ModelGroups).
        if (!MeshPreviewRigAndAvatarService.TryBuildTransformHierarchySkeletonForMesh(
                mesh,
                renderer,
                clipBindingPaths,
                out var transformSkeleton,
                out var transformPathIdToNodeIdx))
        {
            return false;
        }

        token.ThrowIfCancellationRequested();
        var effectiveCandidate = AttachLocalModelGroupToCandidateIfNeeded(
            clip,
            mesh,
            selectedCandidate,
            showFullModelGroup,
            token);

        var availableParts = effectiveCandidate.IsModelGroup
            ? Math.Max(effectiveCandidate.ModelGroupMeshCount, effectiveCandidate.ModelGroupMeshInfos.Count)
            : 1;
        var partSpecs = _services.ModelGroup.BuildCompositeAvatarPartSpecsForCandidate(
            avatar: null,
            transformSkeleton,
            effectiveCandidate,
            mesh,
            includeAllGroupParts: showFullModelGroup && availableParts > 1,
            includeInactiveParts: includeInactiveParts,
            token,
            out var primaryCompositeMesh,
            out var resolvedGroupPartCount,
            out var hiddenInactivePartCount,
            out var totalInactivePartCount,
            transformPathIdToNodeIdx,
            densityPercent: densityPercent);
        availableParts = resolvedGroupPartCount > 0 ? resolvedGroupPartCount : availableParts;

        if (partSpecs.Count == 0)
        {
            return false;
        }

        var compositePrimaryMesh = primaryCompositeMesh ?? mesh;
        var compositeCacheKey = BuildCompositePreviewCacheKey(
            clip,
            avatar: null,
            compositePrimaryMesh,
            effectiveCandidate,
            partSpecs,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback: false,
            includeInactiveParts: includeInactiveParts);
        if (TryGetPreparedCompositePreview(compositeCacheKey, out var cachedCompositeOutcome)
            && cachedCompositeOutcome != null)
        {
            outcome = cachedCompositeOutcome.WithCandidatesAndClip(candidates, clip);
            result = outcome.FrameCount > 0 && outcome.GlPayload != null;
            return true;
        }

        var compositeOutcome = PrepareCompositeAvatarAnimationOutcome(
            clip,
            avatar: null,
            compositePrimaryMesh,
            transformSkeleton,
            partSpecs,
            candidates,
            effectiveCandidate,
            availableParts,
            hiddenInactivePartCount,
            totalInactivePartCount,
            includeInactiveParts,
            densityPercent,
            boneScale,
            allowStaticBindPoseFallback: false,
            token);
        if (compositeOutcome != null && compositeOutcome.FrameCount > 0 && compositeOutcome.GlPayload != null)
        {
            RememberPreparedCompositePreview(compositeCacheKey, compositeOutcome);
            outcome = compositeOutcome;
            result = true;
            return true;
        }

        return false;
    }

    private PreviewCandidateItem AttachLocalModelGroupToCandidateIfNeeded(
        AnimationClip clip,
        Mesh mesh,
        PreviewCandidateItem? selectedCandidate,
        bool showFullModelGroup,
        CancellationToken token)
    {
        var effectiveCandidate = selectedCandidate ?? new PreviewCandidateItem
        {
            AnimationClip = clip,
            Mesh = mesh,
            MeshId = MeshPreviewGeometryHelpers.GetPreviewObjectKey(mesh)
        };

        if (!showFullModelGroup || effectiveCandidate.IsModelGroup || mesh.assetsFile == null)
        {
            return effectiveCandidate;
        }

        var localMeshCandidates = _services.ModelGroup.BuildMeshPreviewCandidates(mesh, token);
        var localGroup = localMeshCandidates.FirstOrDefault(c => c.IsModelGroup && c.ModelGroupMeshInfos.Count > 1);
        if (localGroup == null)
        {
            return effectiveCandidate;
        }

        return new PreviewCandidateItem
        {
            AnimationClip = clip,
            Mesh = mesh,
            MeshId = effectiveCandidate.MeshId,
            ModelGroupId = localGroup.ModelGroupId,
            ModelGroupName = localGroup.ModelGroupName,
            ModelGroupKind = localGroup.ModelGroupKind,
            ModelGroupMeshIds = localGroup.ModelGroupMeshIds,
            ModelGroupMeshInfos = localGroup.ModelGroupMeshInfos,
            ModelGroupTransforms = localGroup.ModelGroupTransforms,
            ModelGroupMeshCount = localGroup.ModelGroupMeshCount,
            ModelGroupConfidence = localGroup.ModelGroupConfidence,
            Label = effectiveCandidate.Label
        };
    }

    public static string BuildAnimationClipCurveSummaryText(AnimationClip clip, string? statusNote = null)
    {
        var sb = new StringBuilder();
        var clipName = !string.IsNullOrWhiteSpace(clip.m_Name) ? clip.m_Name : "Unnamed AnimationClip";
        sb.AppendLine($"AnimationClip: {clipName} (PathID: {clip.m_PathID})");
        sb.AppendLine(new string('=', 50));

        var sampleRate = clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 30f;
        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        var bindings = ResolveClipBindingsSafe(clip, innerClip);

        var isHumanoid = IsHumanoidMuscleClip(clip);
        var clipKind = clip.m_Legacy
            ? "Legacy"
            : isHumanoid
                ? "Humanoid"
                : "Generic / Property Curves";
        var duration = ResolveClipDurationSeconds(clip, muscleClip);

        sb.AppendLine($"Type: {clipKind}");
        sb.AppendLine($"Duration: {duration.ToString("0.###", CultureInfo.InvariantCulture)} s");
        sb.AppendLine($"Sample Rate: {sampleRate.ToString("0.##", CultureInfo.InvariantCulture)} FPS");
        sb.AppendLine($"Loop Time: {(muscleClip?.m_LoopTime == true ? "Yes" : "No")}");
        sb.AppendLine($"Compressed: {(clip.m_Compressed ? "Yes" : "No")}");

        AppendClipCurveSummaryLines(sb, clip, innerClip);
        AppendClipBindingSummaryLines(sb, bindings);
        AppendClipFloatAndEventSummaryLines(sb, clip);

        if (!string.IsNullOrWhiteSpace(statusNote))
        {
            sb.AppendLine();
            sb.AppendLine($"Note: {statusNote}");
        }

        return sb.ToString();
    }

    private static AnimationClipBindingConstant? ResolveClipBindingsSafe(AnimationClip clip, Clip? innerClip)
    {
        var bindings = clip.m_ClipBindingConstant;
        if (bindings == null && innerClip?.m_Binding != null)
        {
            try
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }
            catch
            {
                bindings = null;
            }
        }

        return bindings;
    }

    private static float ResolveClipDurationSeconds(AnimationClip clip, ClipMuscleConstant? muscleClip)
    {
        var startTime = muscleClip != null && float.IsFinite(muscleClip.m_StartTime) ? muscleClip.m_StartTime : 0f;
        var stopTime = muscleClip != null && float.IsFinite(muscleClip.m_StopTime) ? muscleClip.m_StopTime : 0f;
        var duration = stopTime > startTime ? stopTime - startTime : 0f;
        if (duration > 0f)
        {
            return duration;
        }

        foreach (var c in clip.m_PositionCurves ?? Array.Empty<Vector3Curve>())
        {
            if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
        }

        foreach (var c in clip.m_RotationCurves ?? Array.Empty<QuaternionCurve>())
        {
            if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
        }

        foreach (var c in clip.m_EulerCurves ?? Array.Empty<Vector3Curve>())
        {
            if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
        }

        foreach (var c in clip.m_ScaleCurves ?? Array.Empty<Vector3Curve>())
        {
            if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
        }

        foreach (var c in clip.m_FloatCurves ?? Array.Empty<FloatCurve>())
        {
            if (c?.curve?.m_Curve is { Length: > 0 } kfs) duration = Math.Max(duration, kfs[^1].time);
        }

        return duration;
    }

    private static void AppendClipCurveSummaryLines(StringBuilder sb, AnimationClip clip, Clip? innerClip)
    {
        var posCount = clip.m_PositionCurves?.Length ?? 0;
        var rotCount = clip.m_RotationCurves?.Length ?? 0;
        var compRotCount = clip.m_CompressedRotationCurves?.Length ?? 0;
        var eulerCount = clip.m_EulerCurves?.Length ?? 0;
        var scaleCount = clip.m_ScaleCurves?.Length ?? 0;
        var floatCount = clip.m_FloatCurves?.Length ?? 0;
        var pptrCount = clip.m_PPtrCurves?.Length ?? 0;
        var streamedCount = (int)(innerClip?.m_StreamedClip?.curveCount ?? 0);
        var denseCount = (int)(innerClip?.m_DenseClip?.m_CurveCount ?? 0);
        var denseFrames = innerClip?.m_DenseClip?.m_FrameCount ?? 0;
        var constantCount = innerClip?.m_ConstantClip?.data?.Length ?? 0;
        var totalCurves = posCount + rotCount + compRotCount + eulerCount + scaleCount + floatCount + pptrCount
            + streamedCount + denseCount + constantCount;

        sb.AppendLine();
        sb.AppendLine($"Curves Summary (Total channels: {totalCurves}):");
        if (totalCurves == 0)
        {
            sb.AppendLine("  - No animation curves or property bindings stored in this clip.");
        }

        if (streamedCount > 0 || denseCount > 0 || constantCount > 0)
        {
            sb.AppendLine($"  - Streamed Channels: {streamedCount}");
            sb.AppendLine($"  - Dense Channels: {denseCount} ({denseFrames} frames)");
            sb.AppendLine($"  - Constant Channels: {constantCount}");
        }

        if (posCount > 0 || rotCount > 0 || compRotCount > 0 || eulerCount > 0 || scaleCount > 0 || floatCount > 0 || pptrCount > 0)
        {
            if (posCount > 0) sb.AppendLine($"  - Position Curves: {posCount}");
            if (rotCount > 0) sb.AppendLine($"  - Rotation Curves: {rotCount}");
            if (compRotCount > 0) sb.AppendLine($"  - Compressed Rotation Curves: {compRotCount}");
            if (eulerCount > 0) sb.AppendLine($"  - Euler Curves: {eulerCount}");
            if (scaleCount > 0) sb.AppendLine($"  - Scale Curves: {scaleCount}");
            if (floatCount > 0) sb.AppendLine($"  - Float Curves: {floatCount}");
            if (pptrCount > 0) sb.AppendLine($"  - PPtr Curves: {pptrCount}");
        }
    }

    private static void AppendClipBindingSummaryLines(StringBuilder sb, AnimationClipBindingConstant? bindings)
    {
        if (bindings?.genericBindings is not { Length: > 0 } genericBindings)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"Animated Bindings ({genericBindings.Length}):");
        foreach (var b in genericBindings.Take(48))
        {
            var target = b.path == 0 ? "<root>" : $"pathHash={b.path}";
            var prop = b.typeID == ClassIDType.Transform
                ? b.attribute switch
                {
                    1 => "m_LocalPosition",
                    2 => "m_LocalRotation",
                    3 => "m_LocalScale",
                    4 => "localEulerAnglesRaw",
                    _ => $"attr_{b.attribute}"
                }
                : b.attribute switch
                {
                    2086281974 => "m_IsActive",
                    2015549526 => "m_Sprite",
                    _ => $"attr_{b.attribute}"
                };
            sb.AppendLine($"  - [{b.typeID}] {target} -> {prop}");
        }

        if (genericBindings.Length > 48)
        {
            sb.AppendLine($"  ... {genericBindings.Length - 48} more bindings");
        }
    }

    private static void AppendClipFloatAndEventSummaryLines(StringBuilder sb, AnimationClip clip)
    {
        var floatCount = clip.m_FloatCurves?.Length ?? 0;
        if (floatCount > 0 && clip.m_FloatCurves != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Float Property Curves ({floatCount}):");
            foreach (var fc in clip.m_FloatCurves.Take(32))
            {
                if (fc == null) continue;
                var target = string.IsNullOrWhiteSpace(fc.path) ? "<root>" : fc.path;
                var keyCount = fc.curve?.m_Curve?.Length ?? 0;
                sb.AppendLine($"  - [{fc.classID}] {target} -> {fc.attribute} ({keyCount} keys)");
            }

            if (floatCount > 32)
            {
                sb.AppendLine($"  ... {floatCount - 32} more float curves");
            }
        }

        if (clip.m_Events is { Length: > 0 } events)
        {
            sb.AppendLine();
            sb.AppendLine($"Animation Events ({events.Length}):");
            foreach (var ev in events.Take(16))
            {
                if (ev == null) continue;
                sb.AppendLine($"  - t={ev.time.ToString("0.###", CultureInfo.InvariantCulture)}s: {ev.functionName}({ev.data})");
            }
        }
    }

    private static bool TryBuildAnimationFramesFromRendererSkeleton(
        AnimationClip clip,
        Mesh mesh,
        SkinnedMeshRenderer? renderer,
        global::OpenTK.Mathematics.Vector3[] restBonePositions,
        int[] meshParentIndices,
        string[] meshBoneNames,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out float sampleRate,
        out int trackCount,
        out string reason)
    {
        allFrames = Array.Empty<global::OpenTK.Mathematics.Vector3[]>();
        allBoneMatrices = Array.Empty<global::OpenTK.Mathematics.Matrix4[]>();
        renderParentIndices = Array.Empty<int>();
        sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30f;
        trackCount = 0;
        reason = string.Empty;

        if (mesh.m_BindPose == null || mesh.m_BindPose.Length == 0)
        {
            reason = "Mesh has no bind poses.";
            return false;
        }

        var meshBoneCount = Math.Min(mesh.m_BindPose.Length, Math.Min(restBonePositions.Length, meshParentIndices.Length));
        if (meshBoneCount == 0)
        {
            reason = "Renderer skeleton has no bones.";
            return false;
        }

        var bindPoseInverses = MeshPreviewSkeletonBuilder.BuildBindPoseInverses(mesh.m_BindPose, meshBoneCount, out _);
        var meshBoneHashToIdx = BuildRendererBoneHashLookup(mesh, renderer, meshBoneCount);
        var meshBonePathToIdx = MeshPreviewSkeletonBuilder.BuildBonePathAliasMap(meshBoneNames, meshBoneCount);
        MeshPreviewSkeletonBuilder.BuildSkinWeightMasks(
            mesh,
            meshBoneCount,
            meshParentIndices,
            out var weightedBoneMask,
            out var deformChainMask);

        bool TryResolveCurvePath(string? path, out int meshBoneIdx)
        {
            return MeshPreviewSkeletonBuilder.TryResolvePathAlias(meshBonePathToIdx, path, out meshBoneIdx);
        }

        bool TryResolveBindingBone(GenericBinding binding, out int meshBoneIdx)
        {
            return meshBoneHashToIdx.TryGetValue(binding.path, out meshBoneIdx);
        }

        bool ShouldUseBinding(int meshBoneIdx)
        {
            return MeshPreviewSkeletonBuilder.ShouldUseAnimationBinding(
                meshBoneIdx,
                meshBoneCount,
                deformChainMask,
                weightedBoneMask,
                meshBoneNames);
        }

        var tracks = new AnimationTrackSet();
        MeshPreviewAnimationEvaluator.ExtractLegacyCurves(clip, TryResolveCurvePath, ShouldUseBinding, tracks);

        var muscleClip = clip.m_MuscleClip;
        var innerClip = muscleClip?.m_Clip;
        AnimationClipBindingConstant? bindings = null;
        if (innerClip != null)
        {
            bindings = clip.m_ClipBindingConstant;
            if (bindings == null && innerClip.m_Binding != null)
            {
                bindings = innerClip.ConvertValueArrayToGenericBinding();
            }
        }

        if (innerClip != null && bindings?.genericBindings != null)
        {
            MeshPreviewAnimationEvaluator.ExtractMuscleClipTracks(
                innerClip,
                bindings,
                muscleClip?.m_StopTime,
                TryResolveBindingBone,
                ShouldUseBinding,
                tracks);
        }

        tracks.SortAll();
        trackCount = tracks.TotalTrackCount;
        if (trackCount == 0)
        {
            reason = bindings?.genericBindings != null
                ? "Clip bindings did not match renderer bone hashes/names."
                : "Clip has no readable transform binding table.";
            return false;
        }

        return BuildAnimationFramesFromTracks(
            mesh,
            restBonePositions,
            meshParentIndices,
            meshBoneNames,
            bindPoseInverses,
            deformChainMask,
            weightedBoneMask,
            tracks.PosTracks,
            tracks.RotTracks,
            tracks.ScaleTracks,
            sampleRate,
            tracks.MaxTime > 0f ? tracks.MaxTime : muscleClip?.m_StopTime ?? 1f,
            out allFrames,
            out allBoneMatrices,
            out renderParentIndices,
            out reason);
    }

    private static Dictionary<uint, int> BuildRendererBoneHashLookup(
        Mesh mesh,
        SkinnedMeshRenderer? renderer,
        int meshBoneCount)
    {
        var meshBoneHashToIdx = new Dictionary<uint, int>();
        if (mesh.m_BoneNameHashes != null)
        {
            for (var i = 0; i < Math.Min(mesh.m_BoneNameHashes.Length, meshBoneCount); i++)
            {
                if (mesh.m_BoneNameHashes[i] != 0)
                {
                    meshBoneHashToIdx[mesh.m_BoneNameHashes[i]] = i;
                }
            }
        }

        if (meshBoneHashToIdx.Count > 0 || renderer?.m_Bones == null || renderer.assetsFile == null)
        {
            return meshBoneHashToIdx;
        }

        var animatorRoots = MeshPreviewRigAndAvatarService.CollectAncestorAndFileAnimatorRoots(renderer.assetsFile, renderer);
        var animatorRootIds = new HashSet<long>(animatorRoots.Select(t => t.m_PathID));
        var pathSegments = new List<string>(24);
        var pathIds = new List<long>(24);
        var visited = new HashSet<long>();
        var limit = Math.Min(meshBoneCount, renderer.m_Bones.Length);

        for (var i = 0; i < limit; i++)
        {
            var boneTr = SemanticGraphService.ResolveTransformBackground(renderer.assetsFile, renderer.m_Bones[i]);
            if (boneTr == null)
            {
                continue;
            }

            pathSegments.Clear();
            pathIds.Clear();
            visited.Clear();
            for (var cur = boneTr; cur != null && visited.Add(cur.m_PathID) && pathSegments.Count < 64;)
            {
                var curFile = cur.assetsFile ?? renderer.assetsFile;
                var go = SemanticGraphService.ResolveGameObjectBackground(curFile, cur.m_GameObject);
                pathSegments.Add(go?.m_Name ?? string.Empty);
                pathIds.Add(cur.m_PathID);
                if (cur.m_Father == null || cur.m_Father.IsNull)
                {
                    break;
                }

                cur = SemanticGraphService.ResolveTransformBackground(curFile, cur.m_Father);
            }

            for (var a = 1; a < pathIds.Count; a++)
            {
                if (!animatorRootIds.Contains(pathIds[a]))
                {
                    continue;
                }

                var rel = string.Join("/", Enumerable.Range(0, a).Reverse().Select(k => pathSegments[k]));
                var h = SemanticGraphService.ComputeUnityBonePathHash(rel);
                if (h != 0)
                {
                    meshBoneHashToIdx.TryAdd(h, i);
                }
            }
        }

        return meshBoneHashToIdx;
    }

    private static bool BuildAnimationFramesFromTracks(
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[] restBonePositions,
        int[] meshParentIndices,
        string[] meshBoneNames,
        global::OpenTK.Mathematics.Matrix4[] bindPoseInverses,
        bool[] deformChainMask,
        bool[] weightedBoneMask,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> posTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> rotTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> scaleTracks,
        float sampleRate,
        float maxTime,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out string reason)
    {
        return MeshPreviewAnimationEvaluator.EvaluateFramesFromTracks(
            mesh,
            restBonePositions,
            meshParentIndices,
            meshBoneNames,
            bindPoseInverses,
            deformChainMask,
            weightedBoneMask,
            posTracks,
            rotTracks,
            scaleTracks,
            sampleRate,
            maxTime,
            avatarDefaultPose: null,
            meshBoneToSkelNode: null,
            useCeilingFrameCount: true,
            failIfAllTracksFiltered: true,
            out allFrames,
            out allBoneMatrices,
            out renderParentIndices,
            out _,
            out reason);
    }
}
