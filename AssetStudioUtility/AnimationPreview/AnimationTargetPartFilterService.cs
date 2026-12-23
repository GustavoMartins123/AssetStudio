using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace AssetStudio.AnimationPreview
{
    public enum AnimationTargetScopeMode
    {
        SingleRootActiveOnly = 0,
        SingleRootAllParts = 1,
        BroadModelGroup = 2
    }

    public sealed record AnimationTargetPartFilterOptions
    {
        public static AnimationTargetPartFilterOptions Default { get; } = new();

        public static AnimationTargetPartFilterOptions AllParts { get; } = new()
        {
            ScopeMode = AnimationTargetScopeMode.SingleRootAllParts,
            IncludeInactiveGameObjects = true,
            IncludeDisabledRenderers = true
        };

        public AnimationTargetScopeMode ScopeMode { get; init; } = AnimationTargetScopeMode.SingleRootActiveOnly;
        public bool IncludeInactiveGameObjects { get; init; }
        public bool IncludeDisabledRenderers { get; init; }
        public bool RequireTrackMatchWhenAvailable { get; init; }

        public bool EffectiveIncludeInactive =>
            IncludeInactiveGameObjects || ScopeMode == AnimationTargetScopeMode.SingleRootAllParts;
    }

    public sealed record AnimationTargetPartResolution
    {
        public string RootGameObjectName { get; init; } = string.Empty;
        public long RootGameObjectPathId { get; init; }
        public IReadOnlyList<Renderer> SelectedRenderers { get; init; } = Array.Empty<Renderer>();
        public int ActivePartCount { get; init; }
        public int InactiveSkippedCount { get; init; }
        public int DisabledRendererSkippedCount { get; init; }
        public int TotalHierarchyPartCount { get; init; }
        public int TrackMatchedPathCount { get; init; }
        public int TotalClipTrackPaths { get; init; }
        public AnimationTargetScopeMode ScopeMode { get; init; } = AnimationTargetScopeMode.SingleRootActiveOnly;
    }

    public sealed record AnimationTargetCandidateSummary
    {
        public string CandidateId { get; init; } = string.Empty;
        public string DisplayLabel { get; init; } = string.Empty;
        public AnimationTargetScopeMode ScopeMode { get; init; } = AnimationTargetScopeMode.SingleRootActiveOnly;
        public long RootGameObjectPathId { get; init; }
        public int ActivePartCount { get; init; }
        public int TotalPartCount { get; init; }
        public int MatchedTrackCount { get; init; }
        public int TotalTrackCount { get; init; }
        public bool HasDirectControllerLink { get; init; }
        public double Score { get; init; }
        public string Reason { get; init; } = string.Empty;
    }

    public sealed record AnimationTargetBroadGroupCandidate(
        string CandidateId,
        string DisplayLabel,
        IReadOnlyList<Renderer> Renderers,
        Avatar? Avatar = null,
        bool HasDirectControllerLink = false);

    public sealed class AnimationClipTrackSignature
    {
        public static AnimationClipTrackSignature Empty { get; } = new(
            new HashSet<uint>(),
            new HashSet<string>(StringComparer.Ordinal),
            0);

        public IReadOnlySet<uint> PathHashes { get; }
        public IReadOnlySet<string> PathStrings { get; }
        public int TotalTrackPaths { get; }
        public bool HasTracks => TotalTrackPaths > 0;

        internal AnimationClipTrackSignature(
            HashSet<uint> pathHashes,
            HashSet<string> pathStrings,
            int totalTrackPaths)
        {
            PathHashes = pathHashes;
            PathStrings = pathStrings;
            TotalTrackPaths = totalTrackPaths;
        }
    }

    public sealed class AnimationTargetPartFilterService
    {
        private sealed class RootIdentityComparer : IEqualityComparer<(SerializedFile? File, long PathId)>
        {
            public static readonly RootIdentityComparer Instance = new();

            public bool Equals((SerializedFile? File, long PathId) x, (SerializedFile? File, long PathId) y) =>
                x.PathId == y.PathId && ReferenceEquals(x.File, y.File);

            public int GetHashCode((SerializedFile? File, long PathId) obj) =>
                HashCode.Combine(RuntimeHelpers.GetHashCode(obj.File), obj.PathId);
        }

        public static uint ComputeUnityPathHash(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return 0u;
            }

            int maxByteCount = Encoding.UTF8.GetMaxByteCount(path.Length);
            if (maxByteCount <= 512)
            {
                Span<byte> buffer = stackalloc byte[512];
                int written = Encoding.UTF8.GetBytes(path.AsSpan(), buffer);
                return SevenZip.CRC.CalculateDigest(buffer.Slice(0, written));
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
            try
            {
                int written = Encoding.UTF8.GetBytes(path.AsSpan(), rented);
                return SevenZip.CRC.CalculateDigest(rented.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public AnimationClipTrackSignature ExtractClipTracks(AnimationClip? clip, Avatar? avatar = null)
        {
            if (clip == null)
            {
                return AnimationClipTrackSignature.Empty;
            }

            var hashes = new HashSet<uint>();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var hasRootPathTrack = false;

            void AddPathString(string? rawPath)
            {
                if (rawPath == null)
                {
                    return;
                }

                var normalized = NormalizePath(rawPath);
                if (normalized.Length == 0)
                {
                    hasRootPathTrack = true;
                    hashes.Add(0u);
                    paths.Add(string.Empty);
                    return;
                }

                paths.Add(normalized);
                hashes.Add(ComputeUnityPathHash(normalized));
            }

            var bindings = clip.m_ClipBindingConstant?.genericBindings;
            if (bindings != null)
            {
                Dictionary<uint, string>? tosMap = null;
                var tos = avatar?.m_TOS;
                for (int i = 0; i < bindings.Length; i++)
                {
                    var binding = bindings[i];
                    if (binding == null)
                    {
                        continue;
                    }

                    var pathHash = binding.path;
                    hashes.Add(pathHash);
                    if (pathHash == 0u)
                    {
                        hasRootPathTrack = true;
                        paths.Add(string.Empty);
                    }
                    else if (tos != null && tos.Length > 0)
                    {
                        tosMap ??= BuildTosLookup(tos);
                        if (tosMap.TryGetValue(pathHash, out var resolved) && !string.IsNullOrEmpty(resolved))
                        {
                            paths.Add(NormalizePath(resolved));
                        }
                    }
                }
            }

            if (clip.m_RotationCurves != null)
            {
                for (int i = 0; i < clip.m_RotationCurves.Length; i++)
                {
                    AddPathString(clip.m_RotationCurves[i]?.path);
                }
            }

            if (clip.m_CompressedRotationCurves != null)
            {
                for (int i = 0; i < clip.m_CompressedRotationCurves.Length; i++)
                {
                    AddPathString(clip.m_CompressedRotationCurves[i]?.m_Path);
                }
            }

            if (clip.m_EulerCurves != null)
            {
                for (int i = 0; i < clip.m_EulerCurves.Length; i++)
                {
                    AddPathString(clip.m_EulerCurves[i]?.path);
                }
            }

            if (clip.m_PositionCurves != null)
            {
                for (int i = 0; i < clip.m_PositionCurves.Length; i++)
                {
                    AddPathString(clip.m_PositionCurves[i]?.path);
                }
            }

            if (clip.m_ScaleCurves != null)
            {
                for (int i = 0; i < clip.m_ScaleCurves.Length; i++)
                {
                    AddPathString(clip.m_ScaleCurves[i]?.path);
                }
            }

            if (clip.m_FloatCurves != null)
            {
                for (int i = 0; i < clip.m_FloatCurves.Length; i++)
                {
                    AddPathString(clip.m_FloatCurves[i]?.path);
                }
            }

            if (clip.m_PPtrCurves != null)
            {
                for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
                {
                    AddPathString(clip.m_PPtrCurves[i]?.path);
                }
            }

            if (clip.m_DiscreteCurves != null)
            {
                for (int i = 0; i < clip.m_DiscreteCurves.Length; i++)
                {
                    AddPathString(clip.m_DiscreteCurves[i]?.Path);
                }
            }

            var totalDistinct = hashes.Count;
            if (totalDistinct == 0 && hasRootPathTrack)
            {
                totalDistinct = 1;
            }

            return totalDistinct == 0
                ? AnimationClipTrackSignature.Empty
                : new AnimationClipTrackSignature(hashes, paths, totalDistinct);
        }

        public bool IsGameObjectActiveInHierarchy(GameObject? gameObject, Transform? stopAtRoot = null)
        {
            if (gameObject == null)
            {
                return false;
            }

            if (!gameObject.m_IsActive)
            {
                return false;
            }

            var currentTransform = GetGameObjectTransform(gameObject);
            if (currentTransform == null)
            {
                return gameObject.m_IsActive;
            }

            return IsTransformActiveInHierarchy(currentTransform, stopAtRoot);
        }

        public bool IsTransformActiveInHierarchy(Transform? transform, Transform? stopAtRoot = null)
        {
            if (transform == null)
            {
                return false;
            }

            HashSet<Transform>? visited = null;
            var current = transform;
            var depth = 0;

            while (current != null)
            {
                if (depth > 16)
                {
                    visited ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                    if (!visited.Add(current))
                    {
                        break;
                    }
                }

                if (current.m_GameObject != null && current.m_GameObject.TryGet(out var go) && !go.m_IsActive)
                {
                    return false;
                }

                if (stopAtRoot != null && ReferenceEquals(current, stopAtRoot))
                {
                    break;
                }

                if (current.m_Father == null || !current.m_Father.TryGet(out var parent) || ReferenceEquals(parent, current))
                {
                    break;
                }

                current = parent;
                depth++;
            }

            return true;
        }

        public bool IsRendererEligible(
            Renderer? renderer,
            Transform? rootTransform,
            AnimationTargetPartFilterOptions? options,
            out bool skippedDueToInactiveHierarchy,
            out bool skippedDueToDisabledRenderer)
        {
            skippedDueToInactiveHierarchy = false;
            skippedDueToDisabledRenderer = false;

            if (renderer == null)
            {
                return false;
            }

            var effectiveOptions = options ?? AnimationTargetPartFilterOptions.Default;

            if (renderer.m_GameObject != null && renderer.m_GameObject.TryGet(out var ownerGo))
            {
                var activeInHierarchy = IsGameObjectActiveInHierarchy(ownerGo, rootTransform);
                if (!activeInHierarchy && !effectiveOptions.EffectiveIncludeInactive)
                {
                    skippedDueToInactiveHierarchy = true;
                    return false;
                }
            }

            if (!renderer.m_Enabled && !effectiveOptions.IncludeDisabledRenderers)
            {
                skippedDueToDisabledRenderer = true;
                return false;
            }

            return true;
        }

        public AnimationTargetPartResolution ResolveRootParts(
            GameObject rootGameObject,
            AnimationClip? clip = null,
            AnimationTargetPartFilterOptions? options = null,
            Avatar? avatar = null)
        {
            return ResolveRootPartsCore(
                rootGameObject,
                clip,
                options,
                avatar,
                checkDirectClipLink: false,
                out _);
        }

        private AnimationTargetPartResolution ResolveRootPartsCore(
            GameObject rootGameObject,
            AnimationClip? clip,
            AnimationTargetPartFilterOptions? options,
            Avatar? avatar,
            bool checkDirectClipLink,
            out bool hasDirectClipLink)
        {
            if (rootGameObject == null)
            {
                throw new ArgumentNullException(nameof(rootGameObject));
            }

            hasDirectClipLink = false;
            var effectiveOptions = options ?? AnimationTargetPartFilterOptions.Default;
            var rootTransform = GetGameObjectTransform(rootGameObject);
            var resolvedAvatar = avatar;
            if (resolvedAvatar == null
                && rootGameObject.m_Animator?.m_Avatar != null
                && rootGameObject.m_Animator.m_Avatar.TryGet(out var directAvatar))
            {
                resolvedAvatar = directAvatar;
            }

            var trackSignature = ExtractClipTracks(clip, resolvedAvatar);
            var trackActive = trackSignature.HasTracks;
            var shouldScanDirectLink = checkDirectClipLink && clip != null;

            var selectedRenderers = new List<Renderer>();
            var trackMatchedRenderers = effectiveOptions.RequireTrackMatchWhenAvailable && trackActive
                ? new List<Renderer>()
                : null;
            var seenRenderers = new HashSet<Renderer>(ReferenceEqualityComparer.Instance);
            var matchedTrackHashes = new HashSet<uint>();
            var visitedTransforms = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
            List<SkinnedMeshRenderer>? deferredSkinned = null;
            var needAvatarSearch = resolvedAvatar == null && trackActive;

            var activePartCount = 0;
            var inactiveSkippedCount = 0;
            var disabledSkippedCount = 0;
            var totalHierarchyParts = 0;
            var directLinkFound = false;
            var avatarDiscoveredLate = false;

            if (rootTransform == null)
            {
                if (shouldScanDirectLink)
                {
                    directLinkFound = CheckGameObjectDirectClipLink(rootGameObject, clip!);
                }

                EvaluateNode(
                    rootGameObject,
                    string.Empty,
                    rootGameObject.m_IsActive,
                    ancestorTrackMatched: false);
            }
            else
            {
                var stack = new Stack<(Transform Transform, string RelativePath, bool ParentActive, bool AncestorTrackMatched)>();
                stack.Push((rootTransform, string.Empty, true, false));

                while (stack.Count > 0)
                {
                    var (currentTransform, relativePath, parentActive, ancestorTrackMatched) = stack.Pop();
                    if (!visitedTransforms.Add(currentTransform))
                    {
                        continue;
                    }

                    GameObject? currentGo = null;
                    if (currentTransform.m_GameObject != null)
                    {
                        currentTransform.m_GameObject.TryGet(out currentGo);
                    }
                    else if (ReferenceEquals(currentTransform, rootTransform))
                    {
                        currentGo = rootGameObject;
                    }

                    if (currentGo != null)
                    {
                        if (needAvatarSearch
                            && currentGo.m_Animator?.m_Avatar != null
                            && currentGo.m_Animator.m_Avatar.TryGet(out var childAvatar))
                        {
                            resolvedAvatar = childAvatar;
                            needAvatarSearch = false;
                            avatarDiscoveredLate = true;
                        }

                        if (shouldScanDirectLink && !directLinkFound)
                        {
                            directLinkFound = CheckGameObjectDirectClipLink(currentGo, clip!);
                        }
                    }

                    var selfActive = currentGo?.m_IsActive ?? true;
                    var effectiveActive = parentActive && selfActive;
                    var nodeTrackMatched = EvaluateNode(
                        currentGo,
                        relativePath,
                        effectiveActive,
                        ancestorTrackMatched);

                    var children = currentTransform.m_Children;
                    if (children != null && children.Length > 0)
                    {
                        for (int i = children.Length - 1; i >= 0; i--)
                        {
                            var childPtr = children[i];
                            if (childPtr == null || !childPtr.TryGet(out var childTransform))
                            {
                                continue;
                            }

                            var childPath = string.Empty;
                            if (trackActive)
                            {
                                var childName = string.Empty;
                                if (childTransform.m_GameObject != null && childTransform.m_GameObject.TryGet(out var childGo))
                                {
                                    childName = childGo.m_Name ?? string.Empty;
                                }

                                childPath = string.IsNullOrEmpty(relativePath)
                                    ? childName
                                    : string.IsNullOrEmpty(childName)
                                        ? relativePath
                                        : string.Concat(relativePath, "/", childName);
                            }

                            stack.Push((childTransform, childPath, effectiveActive, ancestorTrackMatched || nodeTrackMatched));
                        }
                    }
                }
            }

            if (trackActive && avatarDiscoveredLate && resolvedAvatar?.m_TOS != null && resolvedAvatar.m_TOS.Length > 0)
            {
                var resolutionWithAvatar = ResolveRootPartsCore(
                    rootGameObject,
                    clip,
                    effectiveOptions,
                    resolvedAvatar,
                    checkDirectClipLink: shouldScanDirectLink && !directLinkFound,
                    out var secondPassDirectLink);
                hasDirectClipLink = directLinkFound || secondPassDirectLink;
                return resolutionWithAvatar;
            }

            if (deferredSkinned != null && trackActive)
            {
                for (int i = 0; i < deferredSkinned.Count; i++)
                {
                    var smr = deferredSkinned[i];
                    if (DoesSkinnedRendererMatchClip(smr, rootTransform, trackSignature))
                    {
                        trackMatchedRenderers!.Add(smr);
                    }
                }
            }

            if (trackActive && resolvedAvatar?.m_TOS != null)
            {
                for (int i = 0; i < resolvedAvatar.m_TOS.Length; i++)
                {
                    var entry = resolvedAvatar.m_TOS[i];
                    if (entry.Key != 0u && trackSignature.PathHashes.Contains(entry.Key))
                    {
                        matchedTrackHashes.Add(entry.Key);
                    }
                }
            }

            IReadOnlyList<Renderer> finalRenderers = selectedRenderers;
            if (trackMatchedRenderers != null && trackMatchedRenderers.Count > 0)
            {
                finalRenderers = trackMatchedRenderers;
            }

            hasDirectClipLink = directLinkFound;

            return new AnimationTargetPartResolution
            {
                RootGameObjectName = rootGameObject.m_Name ?? string.Empty,
                RootGameObjectPathId = rootGameObject.m_PathID,
                SelectedRenderers = finalRenderers,
                ActivePartCount = activePartCount,
                InactiveSkippedCount = inactiveSkippedCount,
                DisabledRendererSkippedCount = disabledSkippedCount,
                TotalHierarchyPartCount = totalHierarchyParts,
                TrackMatchedPathCount = matchedTrackHashes.Count,
                TotalClipTrackPaths = trackSignature.TotalTrackPaths,
                ScopeMode = effectiveOptions.ScopeMode
            };

            bool EvaluateNode(
                GameObject? go,
                string relativePath,
                bool effectiveActive,
                bool ancestorTrackMatched)
            {
                var nodeMatched = false;
                if (trackActive)
                {
                    var pathHash = ComputeUnityPathHash(relativePath);
                    if (trackSignature.PathHashes.Contains(pathHash)
                        || trackSignature.PathStrings.Contains(relativePath))
                    {
                        matchedTrackHashes.Add(pathHash);
                        nodeMatched = true;
                    }
                    else if (!string.IsNullOrEmpty(relativePath))
                    {
                        var leafName = GetLeafSegment(relativePath);
                        if (!ReferenceEquals(leafName, relativePath) && trackSignature.PathStrings.Contains(leafName))
                        {
                            matchedTrackHashes.Add(ComputeUnityPathHash(leafName));
                            nodeMatched = true;
                        }
                    }
                }

                if (go == null)
                {
                    return nodeMatched;
                }

                CollectRenderersForGameObject(go, seenRenderers, out var nodeRenderers);
                if (nodeRenderers == null || nodeRenderers.Count == 0)
                {
                    return nodeMatched;
                }

                for (int i = 0; i < nodeRenderers.Count; i++)
                {
                    var renderer = nodeRenderers[i];
                    totalHierarchyParts++;

                    if (effectiveActive && renderer.m_Enabled)
                    {
                        activePartCount++;
                    }

                    if (!effectiveActive && !effectiveOptions.EffectiveIncludeInactive)
                    {
                        inactiveSkippedCount++;
                        continue;
                    }

                    if (!renderer.m_Enabled && !effectiveOptions.IncludeDisabledRenderers)
                    {
                        disabledSkippedCount++;
                        continue;
                    }

                    selectedRenderers.Add(renderer);

                    if (trackMatchedRenderers != null)
                    {
                        if (nodeMatched || ancestorTrackMatched)
                        {
                            trackMatchedRenderers.Add(renderer);
                        }
                        else if (renderer is SkinnedMeshRenderer smr)
                        {
                            deferredSkinned ??= new List<SkinnedMeshRenderer>();
                            deferredSkinned.Add(smr);
                        }
                    }
                }

                return nodeMatched;
            }
        }

        public AnimationTargetPartResolution ResolveBroadModelGroup(
            string groupName,
            IReadOnlyList<Renderer> renderers,
            AnimationClip? clip = null,
            AnimationTargetPartFilterOptions? options = null,
            Avatar? avatar = null)
        {
            if (renderers == null)
            {
                throw new ArgumentNullException(nameof(renderers));
            }

            var effectiveOptions = (options ?? AnimationTargetPartFilterOptions.Default) with
            {
                ScopeMode = AnimationTargetScopeMode.BroadModelGroup
            };
            var trackSignature = ExtractClipTracks(clip, avatar);

            var selected = new List<Renderer>(renderers.Count);
            var seen = new HashSet<Renderer>(ReferenceEqualityComparer.Instance);
            var matchedHashes = new HashSet<uint>();

            var activePartCount = 0;
            var inactiveSkippedCount = 0;
            var disabledSkippedCount = 0;
            var totalParts = 0;
            long firstRootPathId = 0;

            for (int i = 0; i < renderers.Count; i++)
            {
                var renderer = renderers[i];
                if (renderer == null || !seen.Add(renderer))
                {
                    continue;
                }

                totalParts++;

                GameObject? ownerGo = null;
                if (renderer.m_GameObject != null)
                {
                    renderer.m_GameObject.TryGet(out ownerGo);
                }

                var activeInHierarchy = ownerGo == null || IsGameObjectActiveInHierarchy(ownerGo);
                if (firstRootPathId == 0 && ownerGo != null)
                {
                    var topRoot = FindTopRootGameObject(ownerGo);
                    firstRootPathId = topRoot?.m_PathID ?? ownerGo.m_PathID;
                }

                if (activeInHierarchy && renderer.m_Enabled)
                {
                    activePartCount++;
                }

                if (!activeInHierarchy && !effectiveOptions.EffectiveIncludeInactive)
                {
                    inactiveSkippedCount++;
                    continue;
                }

                if (!renderer.m_Enabled && !effectiveOptions.IncludeDisabledRenderers)
                {
                    disabledSkippedCount++;
                    continue;
                }

                selected.Add(renderer);

                if (trackSignature.HasTracks && ownerGo != null)
                {
                    var relativePath = BuildRelativePathFromTopRoot(ownerGo);
                    var hash = ComputeUnityPathHash(relativePath);
                    if (trackSignature.PathHashes.Contains(hash) || trackSignature.PathStrings.Contains(relativePath))
                    {
                        matchedHashes.Add(hash);
                    }
                }
            }

            if (trackSignature.HasTracks && avatar?.m_TOS != null)
            {
                for (int i = 0; i < avatar.m_TOS.Length; i++)
                {
                    var entry = avatar.m_TOS[i];
                    if (entry.Key != 0u && trackSignature.PathHashes.Contains(entry.Key))
                    {
                        matchedHashes.Add(entry.Key);
                    }
                }
            }

            return new AnimationTargetPartResolution
            {
                RootGameObjectName = groupName ?? string.Empty,
                RootGameObjectPathId = firstRootPathId,
                SelectedRenderers = selected,
                ActivePartCount = activePartCount,
                InactiveSkippedCount = inactiveSkippedCount,
                DisabledRendererSkippedCount = disabledSkippedCount,
                TotalHierarchyPartCount = totalParts,
                TrackMatchedPathCount = matchedHashes.Count,
                TotalClipTrackPaths = trackSignature.TotalTrackPaths,
                ScopeMode = AnimationTargetScopeMode.BroadModelGroup
            };
        }

        public IReadOnlyList<AnimationTargetCandidateSummary> RankCandidates(
            AnimationClip? clip,
            IReadOnlyList<GameObject> candidateRoots,
            AnimationTargetPartFilterOptions? options = null,
            IReadOnlyList<AnimationTargetBroadGroupCandidate>? broadGroupCandidates = null)
        {
            if (candidateRoots == null)
            {
                throw new ArgumentNullException(nameof(candidateRoots));
            }

            var effectiveOptions = options ?? AnimationTargetPartFilterOptions.Default;
            var results = new List<AnimationTargetCandidateSummary>(
                candidateRoots.Count + (broadGroupCandidates?.Count ?? 0));
            var seenRoots = new HashSet<(SerializedFile? File, long PathId)>(RootIdentityComparer.Instance);

            for (int i = 0; i < candidateRoots.Count; i++)
            {
                var root = candidateRoots[i];
                if (root == null || !seenRoots.Add((root.assetsFile, root.m_PathID)))
                {
                    continue;
                }

                var resolution = ResolveRootPartsCore(
                    root,
                    clip,
                    effectiveOptions,
                    avatar: null,
                    checkDirectClipLink: clip != null,
                    out var hasDirectLink);
                var score = ComputeCandidateScore(
                    hasDirectLink,
                    resolution.TrackMatchedPathCount,
                    resolution.TotalClipTrackPaths,
                    resolution.ActivePartCount,
                    resolution.TotalHierarchyPartCount,
                    effectiveOptions.ScopeMode);

                var rootName = string.IsNullOrWhiteSpace(root.m_Name)
                    ? $"GameObject_{root.m_PathID.ToString(CultureInfo.InvariantCulture)}"
                    : root.m_Name;

                var candidateId = BuildRootCandidateId(root);
                var displayLabel = $"{rootName} ({resolution.SelectedRenderers.Count} active/{resolution.TotalHierarchyPartCount} parts)";
                var reason = BuildCandidateReason(
                    hasDirectLink,
                    resolution.TrackMatchedPathCount,
                    resolution.TotalClipTrackPaths,
                    resolution.ActivePartCount,
                    resolution.TotalHierarchyPartCount,
                    effectiveOptions.ScopeMode);

                results.Add(new AnimationTargetCandidateSummary
                {
                    CandidateId = candidateId,
                    DisplayLabel = displayLabel,
                    ScopeMode = effectiveOptions.ScopeMode,
                    RootGameObjectPathId = root.m_PathID,
                    ActivePartCount = resolution.ActivePartCount,
                    TotalPartCount = resolution.TotalHierarchyPartCount,
                    MatchedTrackCount = resolution.TrackMatchedPathCount,
                    TotalTrackCount = resolution.TotalClipTrackPaths,
                    HasDirectControllerLink = hasDirectLink,
                    Score = score,
                    Reason = reason
                });
            }

            if (broadGroupCandidates != null)
            {
                var seenGroupIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < broadGroupCandidates.Count; i++)
                {
                    var group = broadGroupCandidates[i];
                    if (group == null || string.IsNullOrWhiteSpace(group.CandidateId) || !seenGroupIds.Add(group.CandidateId))
                    {
                        continue;
                    }

                    var resolution = ResolveBroadModelGroup(
                        group.DisplayLabel,
                        group.Renderers,
                        clip,
                        effectiveOptions,
                        group.Avatar);

                    var score = ComputeCandidateScore(
                        group.HasDirectControllerLink,
                        resolution.TrackMatchedPathCount,
                        resolution.TotalClipTrackPaths,
                        resolution.ActivePartCount,
                        resolution.TotalHierarchyPartCount,
                        AnimationTargetScopeMode.BroadModelGroup);

                    var reason = BuildCandidateReason(
                        group.HasDirectControllerLink,
                        resolution.TrackMatchedPathCount,
                        resolution.TotalClipTrackPaths,
                        resolution.ActivePartCount,
                        resolution.TotalHierarchyPartCount,
                        AnimationTargetScopeMode.BroadModelGroup);

                    results.Add(new AnimationTargetCandidateSummary
                    {
                        CandidateId = group.CandidateId,
                        DisplayLabel = group.DisplayLabel,
                        ScopeMode = AnimationTargetScopeMode.BroadModelGroup,
                        RootGameObjectPathId = resolution.RootGameObjectPathId,
                        ActivePartCount = resolution.ActivePartCount,
                        TotalPartCount = resolution.TotalHierarchyPartCount,
                        MatchedTrackCount = resolution.TrackMatchedPathCount,
                        TotalTrackCount = resolution.TotalClipTrackPaths,
                        HasDirectControllerLink = group.HasDirectControllerLink,
                        Score = score,
                        Reason = reason
                    });
                }
            }

            results.Sort(CompareCandidates);
            return results;
        }

        public bool HasDirectControllerOrAnimationLink(GameObject rootGameObject, AnimationClip clip)
        {
            if (rootGameObject == null || clip == null)
            {
                return false;
            }

            var rootTransform = GetGameObjectTransform(rootGameObject);
            if (rootTransform == null)
            {
                return CheckGameObjectDirectClipLink(rootGameObject, clip);
            }

            var visited = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<Transform>();
            stack.Push(rootTransform);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!visited.Add(current))
                {
                    continue;
                }

                if (current.m_GameObject != null
                    && current.m_GameObject.TryGet(out var go)
                    && CheckGameObjectDirectClipLink(go, clip))
                {
                    return true;
                }

                var children = current.m_Children;
                if (children != null)
                {
                    for (int i = 0; i < children.Length; i++)
                    {
                        if (children[i] != null && children[i].TryGet(out var child))
                        {
                            stack.Push(child);
                        }
                    }
                }
            }

            return false;
        }

        private static bool CheckGameObjectDirectClipLink(GameObject go, AnimationClip clip)
        {
            if (go.m_Animator != null && AnimatorReferencesClip(go.m_Animator, clip))
            {
                return true;
            }

            if (go.m_Animation != null && LegacyAnimationReferencesClip(go.m_Animation, clip))
            {
                return true;
            }

            var components = go.m_Components;
            if (components != null)
            {
                for (int i = 0; i < components.Length; i++)
                {
                    var compPtr = components[i];
                    if (compPtr == null || !compPtr.TryGet(out var component))
                    {
                        continue;
                    }

                    if (component is Animator animator && AnimatorReferencesClip(animator, clip))
                    {
                        return true;
                    }

                    if (component is Animation animation && LegacyAnimationReferencesClip(animation, clip))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool AnimatorReferencesClip(Animator animator, AnimationClip clip)
        {
            if (animator.m_Controller == null || !animator.m_Controller.TryGet(out var runtimeController))
            {
                return false;
            }

            return RuntimeControllerReferencesClip(runtimeController, clip);
        }

        private static bool RuntimeControllerReferencesClip(RuntimeAnimatorController controller, AnimationClip clip)
        {
            HashSet<RuntimeAnimatorController>? visited = null;
            RuntimeAnimatorController? current = controller;
            int hops = 0;

            while (current != null)
            {
                if (hops > 8)
                {
                    visited ??= new HashSet<RuntimeAnimatorController>(ReferenceEqualityComparer.Instance);
                    if (!visited.Add(current))
                    {
                        return false;
                    }
                }

                if (current is AnimatorController animatorController && animatorController.m_AnimationClips != null)
                {
                    for (int i = 0; i < animatorController.m_AnimationClips.Length; i++)
                    {
                        var clipPtr = animatorController.m_AnimationClips[i];
                        if (clipPtr != null && IsSameClip(clipPtr, clip))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                if (current is AnimatorOverrideController overrideController)
                {
                    if (overrideController.m_Clips != null)
                    {
                        for (int i = 0; i < overrideController.m_Clips.Length; i++)
                        {
                            var pair = overrideController.m_Clips[i];
                            if (pair == null)
                            {
                                continue;
                            }

                            if ((pair.m_OverrideClip != null && IsSameClip(pair.m_OverrideClip, clip))
                                || (pair.m_OriginalClip != null && IsSameClip(pair.m_OriginalClip, clip)))
                            {
                                return true;
                            }
                        }
                    }

                    if (overrideController.m_Controller != null
                        && overrideController.m_Controller.TryGet(out var baseController)
                        && !ReferenceEquals(baseController, overrideController))
                    {
                        current = baseController;
                        hops++;
                        continue;
                    }
                }

                return false;
            }

            return false;
        }

        private static bool LegacyAnimationReferencesClip(Animation animation, AnimationClip clip)
        {
            if (animation.m_Animations == null)
            {
                return false;
            }

            for (int i = 0; i < animation.m_Animations.Length; i++)
            {
                var clipPtr = animation.m_Animations[i];
                if (clipPtr != null && IsSameClip(clipPtr, clip))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSameClip(PPtr<AnimationClip> clipPtr, AnimationClip targetClip)
        {
            if (clipPtr.TryGet(out var resolved))
            {
                if (ReferenceEquals(resolved, targetClip))
                {
                    return true;
                }

                if (resolved.m_PathID == targetClip.m_PathID
                    && ReferenceEquals(resolved.assetsFile, targetClip.assetsFile))
                {
                    return true;
                }
            }

            return clipPtr.m_PathID != 0
                && clipPtr.m_PathID == targetClip.m_PathID
                && clipPtr.m_FileID == 0
                && clipPtr.TryGetAssetsFile(out var ptrFile)
                && ReferenceEquals(ptrFile, targetClip.assetsFile);
        }

        private static double ComputeCandidateScore(
            bool hasDirectControllerLink,
            int matchedTrackCount,
            int totalTrackCount,
            int activePartCount,
            int totalPartCount,
            AnimationTargetScopeMode scopeMode)
        {
            double score = 0.0;

            if (hasDirectControllerLink)
            {
                score += 1000.0;
            }

            if (totalTrackCount > 0 && matchedTrackCount > 0)
            {
                var coverage = Math.Min(1.0, (double)matchedTrackCount / totalTrackCount);
                score += coverage * 500.0;
                score += Math.Min(matchedTrackCount, 128) * 1.5;
            }

            if (activePartCount > 0)
            {
                score += 50.0;
                score += Math.Min(activePartCount, 32) * 0.25;
            }
            else if (totalPartCount > 0)
            {
                score += 10.0;
            }
            else if (!hasDirectControllerLink)
            {
                score -= 100.0;
            }

            score += scopeMode switch
            {
                AnimationTargetScopeMode.SingleRootActiveOnly => 15.0,
                AnimationTargetScopeMode.SingleRootAllParts => 8.0,
                AnimationTargetScopeMode.BroadModelGroup => 0.0,
                _ => 0.0
            };

            return Math.Round(score, 2);
        }

        private static string BuildCandidateReason(
            bool hasDirectControllerLink,
            int matchedTrackCount,
            int totalTrackCount,
            int activePartCount,
            int totalPartCount,
            AnimationTargetScopeMode scopeMode)
        {
            var sb = new StringBuilder(96);

            if (hasDirectControllerLink)
            {
                sb.Append("Direct controller link");
            }

            if (totalTrackCount > 0)
            {
                if (sb.Length > 0)
                {
                    sb.Append("; ");
                }

                sb.Append(matchedTrackCount.ToString(CultureInfo.InvariantCulture));
                sb.Append('/');
                sb.Append(totalTrackCount.ToString(CultureInfo.InvariantCulture));
                sb.Append(" tracks matched");
            }

            if (sb.Length > 0)
            {
                sb.Append("; ");
            }

            sb.Append(activePartCount.ToString(CultureInfo.InvariantCulture));
            sb.Append('/');
            sb.Append(totalPartCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(" active parts");

            if (scopeMode == AnimationTargetScopeMode.BroadModelGroup)
            {
                sb.Append("; broad model group");
            }

            return sb.ToString();
        }

        private static int CompareCandidates(AnimationTargetCandidateSummary a, AnimationTargetCandidateSummary b)
        {
            var scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0)
            {
                return scoreCmp;
            }

            var linkCmp = b.HasDirectControllerLink.CompareTo(a.HasDirectControllerLink);
            if (linkCmp != 0)
            {
                return linkCmp;
            }

            var trackCmp = b.MatchedTrackCount.CompareTo(a.MatchedTrackCount);
            if (trackCmp != 0)
            {
                return trackCmp;
            }

            var partCmp = b.ActivePartCount.CompareTo(a.ActivePartCount);
            if (partCmp != 0)
            {
                return partCmp;
            }

            var labelCmp = StringComparer.Ordinal.Compare(a.DisplayLabel, b.DisplayLabel);
            if (labelCmp != 0)
            {
                return labelCmp;
            }

            return a.RootGameObjectPathId.CompareTo(b.RootGameObjectPathId);
        }

        private static string BuildRootCandidateId(GameObject root)
        {
            var fileName = root.assetsFile?.fileName;
            return string.IsNullOrEmpty(fileName)
                ? $"root:{root.m_PathID.ToString(CultureInfo.InvariantCulture)}"
                : $"root:{fileName}:{root.m_PathID.ToString(CultureInfo.InvariantCulture)}";
        }

        private static Transform? GetGameObjectTransform(GameObject go)
        {
            if (go.m_Transform != null)
            {
                return go.m_Transform;
            }

            var components = go.m_Components;
            if (components != null)
            {
                for (int i = 0; i < components.Length; i++)
                {
                    if (components[i] != null && components[i].TryGet(out var component) && component is Transform t)
                    {
                        return t;
                    }
                }
            }

            return null;
        }

        private static void CollectRenderersForGameObject(
            GameObject go,
            HashSet<Renderer> seenRenderers,
            out List<Renderer>? nodeRenderers)
        {
            nodeRenderers = null;

            if (go.m_SkinnedMeshRenderer != null && seenRenderers.Add(go.m_SkinnedMeshRenderer))
            {
                nodeRenderers ??= new List<Renderer>(2);
                nodeRenderers.Add(go.m_SkinnedMeshRenderer);
            }

            if (go.m_MeshRenderer != null && seenRenderers.Add(go.m_MeshRenderer))
            {
                nodeRenderers ??= new List<Renderer>(2);
                nodeRenderers.Add(go.m_MeshRenderer);
            }

            var components = go.m_Components;
            if (components != null)
            {
                for (int i = 0; i < components.Length; i++)
                {
                    var compPtr = components[i];
                    if (compPtr != null
                        && compPtr.TryGet(out var component)
                        && component is Renderer renderer
                        && seenRenderers.Add(renderer))
                    {
                        nodeRenderers ??= new List<Renderer>(2);
                        nodeRenderers.Add(renderer);
                    }
                }
            }
        }

        private static bool DoesSkinnedRendererMatchClip(
            SkinnedMeshRenderer smr,
            Transform? rootTransform,
            AnimationClipTrackSignature trackSignature)
        {
            var bones = smr.m_Bones;
            if (bones == null || bones.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < bones.Length; i++)
            {
                var bonePtr = bones[i];
                if (bonePtr == null || !bonePtr.TryGet(out var boneTransform))
                {
                    continue;
                }

                var relPath = BuildRelativePath(boneTransform, rootTransform);
                if (relPath == null)
                {
                    continue;
                }

                var hash = ComputeUnityPathHash(relPath);
                if (trackSignature.PathHashes.Contains(hash) || trackSignature.PathStrings.Contains(relPath))
                {
                    return true;
                }
            }

            return false;
        }

        private static string? BuildRelativePath(Transform target, Transform? rootTransform)
        {
            var segments = new List<string>(8);
            HashSet<Transform>? visited = null;
            var current = target;
            var depth = 0;
            var reachedRoot = rootTransform == null;

            while (current != null)
            {
                if (rootTransform != null && ReferenceEquals(current, rootTransform))
                {
                    reachedRoot = true;
                    break;
                }

                if (depth > 16)
                {
                    visited ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                    if (!visited.Add(current))
                    {
                        break;
                    }
                }

                if (current.m_GameObject != null && current.m_GameObject.TryGet(out var go) && !string.IsNullOrEmpty(go.m_Name))
                {
                    segments.Add(go.m_Name);
                }

                if (current.m_Father == null || !current.m_Father.TryGet(out var parent) || ReferenceEquals(parent, current))
                {
                    break;
                }

                current = parent;
                depth++;
            }

            if (!reachedRoot)
            {
                return null;
            }

            if (segments.Count == 0)
            {
                return string.Empty;
            }

            segments.Reverse();
            return string.Join("/", segments);
        }

        private static string BuildRelativePathFromTopRoot(GameObject go)
        {
            var transform = GetGameObjectTransform(go);
            if (transform == null)
            {
                return go.m_Name ?? string.Empty;
            }

            var segments = new List<string>(8);
            HashSet<Transform>? visited = null;
            var current = transform;
            var depth = 0;

            while (current != null)
            {
                if (depth > 16)
                {
                    visited ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                    if (!visited.Add(current))
                    {
                        break;
                    }
                }

                if (current.m_Father == null || !current.m_Father.TryGet(out var parent) || ReferenceEquals(parent, current))
                {
                    break;
                }

                if (current.m_GameObject != null && current.m_GameObject.TryGet(out var currentGo) && !string.IsNullOrEmpty(currentGo.m_Name))
                {
                    segments.Add(currentGo.m_Name);
                }

                current = parent;
                depth++;
            }

            if (segments.Count == 0)
            {
                return string.Empty;
            }

            segments.Reverse();
            return string.Join("/", segments);
        }

        private static GameObject? FindTopRootGameObject(GameObject go)
        {
            var transform = GetGameObjectTransform(go);
            if (transform == null)
            {
                return go;
            }

            HashSet<Transform>? visited = null;
            var current = transform;
            var depth = 0;
            while (current.m_Father != null
                && current.m_Father.TryGet(out var parent)
                && !ReferenceEquals(parent, current))
            {
                if (depth > 16)
                {
                    visited ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                    if (!visited.Add(parent))
                    {
                        break;
                    }
                }

                current = parent;
                depth++;
            }

            return current.m_GameObject != null && current.m_GameObject.TryGet(out var rootGo)
                ? rootGo
                : go;
        }

        private static Dictionary<uint, string> BuildTosLookup(KeyValuePair<uint, string>[] tos)
        {
            var map = new Dictionary<uint, string>(tos.Length);
            for (int i = 0; i < tos.Length; i++)
            {
                map.TryAdd(tos[i].Key, tos[i].Value);
            }

            return map;
        }

        private static string NormalizePath(string path)
        {
            return path.Replace('\\', '/').Trim('/');
        }

        private static string GetLeafSegment(string normalizedPath)
        {
            var slashIdx = normalizedPath.LastIndexOf('/');
            return slashIdx >= 0 && slashIdx + 1 < normalizedPath.Length
                ? normalizedPath.Substring(slashIdx + 1)
                : normalizedPath;
        }
    }
}
