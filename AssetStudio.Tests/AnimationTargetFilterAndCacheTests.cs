using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.AnimationPreview;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class AnimationTargetFilterAndCacheTests
    {
        [Fact]
        public void ResolveRootParts_ExcludesInheritedInactiveChildrenByDefault_AndRestoresWhenIncludeInactiveEnabled()
        {
            var scene = new SyntheticSceneBuilder();
            var root = scene.AddGameObject("CharacterRoot", isActive: true);
            var body = scene.AddGameObject("Body", isActive: true, parent: root);
            var bodyRenderer = scene.AddSkinnedMeshRenderer(body, enabled: true);

            var inactiveOutfitContainer = scene.AddGameObject("AlternateOutfitGroup", isActive: false, parent: root);
            var activeChildUnderInactiveParent = scene.AddGameObject("AlternateCloak", isActive: true, parent: inactiveOutfitContainer);
            var cloakRenderer = scene.AddSkinnedMeshRenderer(activeChildUnderInactiveParent, enabled: true);

            var nestedAccessory = scene.AddGameObject("AlternateHat", isActive: true, parent: activeChildUnderInactiveParent);
            var hatRenderer = scene.AddMeshRenderer(nestedAccessory, enabled: true);

            var service = new AnimationTargetPartFilterService();

            var activeOnly = service.ResolveRootParts(root, options: AnimationTargetPartFilterOptions.Default);

            Assert.Equal("CharacterRoot", activeOnly.RootGameObjectName);
            Assert.Equal(root.m_PathID, activeOnly.RootGameObjectPathId);
            Assert.Equal(AnimationTargetScopeMode.SingleRootActiveOnly, activeOnly.ScopeMode);
            Assert.Equal(3, activeOnly.TotalHierarchyPartCount);
            Assert.Equal(1, activeOnly.ActivePartCount);
            Assert.Equal(2, activeOnly.InactiveSkippedCount);
            Assert.Equal(0, activeOnly.DisabledRendererSkippedCount);
            Assert.Single(activeOnly.SelectedRenderers);
            Assert.Same(bodyRenderer, activeOnly.SelectedRenderers[0]);
            Assert.False(service.IsGameObjectActiveInHierarchy(activeChildUnderInactiveParent, root.m_Transform));
            Assert.False(service.IsGameObjectActiveInHierarchy(nestedAccessory, root.m_Transform));

            var withInactive = service.ResolveRootParts(
                root,
                options: new AnimationTargetPartFilterOptions
                {
                    ScopeMode = AnimationTargetScopeMode.SingleRootActiveOnly,
                    IncludeInactiveGameObjects = true,
                    IncludeDisabledRenderers = false
                });

            Assert.Equal(3, withInactive.SelectedRenderers.Count);
            Assert.Equal(0, withInactive.InactiveSkippedCount);
            Assert.Contains(bodyRenderer, withInactive.SelectedRenderers);
            Assert.Contains(cloakRenderer, withInactive.SelectedRenderers);
            Assert.Contains(hatRenderer, withInactive.SelectedRenderers);

            var allPartsMode = service.ResolveRootParts(root, options: AnimationTargetPartFilterOptions.AllParts);
            Assert.Equal(AnimationTargetScopeMode.SingleRootAllParts, allPartsMode.ScopeMode);
            Assert.Equal(3, allPartsMode.SelectedRenderers.Count);
            Assert.Equal(0, allPartsMode.InactiveSkippedCount);
        }

        [Fact]
        public void ResolveRootParts_FiltersDisabledRenderersByDefault_AndIncludesWhenEnabled()
        {
            var scene = new SyntheticSceneBuilder();
            var root = scene.AddGameObject("HeroRoot", isActive: true);
            var activePart = scene.AddGameObject("Armor", isActive: true, parent: root);
            var enabledRenderer = scene.AddMeshRenderer(activePart, enabled: true);

            var hiddenWeapon = scene.AddGameObject("SheathedWeapon", isActive: true, parent: root);
            var disabledRenderer = scene.AddMeshRenderer(hiddenWeapon, enabled: false);

            var service = new AnimationTargetPartFilterService();

            var defaultResolution = service.ResolveRootParts(root);
            Assert.Equal(2, defaultResolution.TotalHierarchyPartCount);
            Assert.Equal(1, defaultResolution.ActivePartCount);
            Assert.Equal(0, defaultResolution.InactiveSkippedCount);
            Assert.Equal(1, defaultResolution.DisabledRendererSkippedCount);
            Assert.Single(defaultResolution.SelectedRenderers);
            Assert.Same(enabledRenderer, defaultResolution.SelectedRenderers[0]);

            var includeDisabled = service.ResolveRootParts(
                root,
                options: new AnimationTargetPartFilterOptions
                {
                    IncludeDisabledRenderers = true
                });

            Assert.Equal(2, includeDisabled.SelectedRenderers.Count);
            Assert.Equal(0, includeDisabled.DisabledRendererSkippedCount);
            Assert.Contains(enabledRenderer, includeDisabled.SelectedRenderers);
            Assert.Contains(disabledRenderer, includeDisabled.SelectedRenderers);
        }

        [Fact]
        public void ResolveRootParts_SingleRootScopingPreventsCrossRootPollution_WhileRankCandidatesPreservesAlternatives()
        {
            var scene = new SyntheticSceneBuilder();

            var primaryRoot = scene.AddGameObject("AvatarPrimary", isActive: true);
            var primaryHips = scene.AddGameObject("Armature", isActive: true, parent: primaryRoot);
            var primarySpine = scene.AddGameObject("Spine", isActive: true, parent: primaryHips);
            var primaryMesh = scene.AddSkinnedMeshRenderer(primarySpine, enabled: true);

            var secondaryRoot = scene.AddGameObject("AvatarVariantB", isActive: true);
            var secondaryHips = scene.AddGameObject("Armature", isActive: true, parent: secondaryRoot);
            var secondarySpine = scene.AddGameObject("Spine", isActive: true, parent: secondaryHips);
            var secondaryMesh = scene.AddSkinnedMeshRenderer(secondarySpine, enabled: true);

            var unrelatedPropRoot = scene.AddGameObject("EnvironmentCrate", isActive: true);
            var crateMesh = scene.AddMeshRenderer(unrelatedPropRoot, enabled: true);

            var clip = scene.AddAnimationClip("WalkCycle", genericBindingPaths: new[] { "Armature", "Armature/Spine" });
            scene.AttachAnimatorController(primaryRoot, clip);

            var service = new AnimationTargetPartFilterService();

            // Single-root resolution must strictly contain only primaryRoot's subtree renderers.
            var singleRootResolution = service.ResolveRootParts(primaryRoot, clip);
            Assert.Single(singleRootResolution.SelectedRenderers);
            Assert.Same(primaryMesh, singleRootResolution.SelectedRenderers[0]);
            Assert.DoesNotContain(secondaryMesh, singleRootResolution.SelectedRenderers);
            Assert.DoesNotContain(crateMesh, singleRootResolution.SelectedRenderers);

            // Broad model group is explicit opt-in and can include multiple roots while still respecting active/enabled filters.
            var broadGroup = new AnimationTargetBroadGroupCandidate(
                CandidateId: "group:all_avatars",
                DisplayLabel: "Broad Group: All Avatars",
                Renderers: new Renderer[] { primaryMesh, secondaryMesh });

            var ranked = service.RankCandidates(
                clip,
                new[] { unrelatedPropRoot, secondaryRoot, primaryRoot },
                AnimationTargetPartFilterOptions.Default,
                new[] { broadGroup });

            Assert.Equal(4, ranked.Count);
            Assert.Equal(primaryRoot.m_PathID, ranked[0].RootGameObjectPathId);
            Assert.True(ranked[0].HasDirectControllerLink);
            Assert.Equal(2, ranked[0].MatchedTrackCount);
            Assert.Equal(2, ranked[0].TotalTrackCount);
            Assert.Equal(AnimationTargetScopeMode.SingleRootActiveOnly, ranked[0].ScopeMode);

            // Secondary matching root is preserved and ranked ahead of unrelated prop.
            var secondaryIdx = ranked.ToList().FindIndex(c => c.RootGameObjectPathId == secondaryRoot.m_PathID);
            var propIdx = ranked.ToList().FindIndex(c => c.RootGameObjectPathId == unrelatedPropRoot.m_PathID);
            var broadIdx = ranked.ToList().FindIndex(c => c.ScopeMode == AnimationTargetScopeMode.BroadModelGroup);

            Assert.True(secondaryIdx > 0);
            Assert.True(propIdx > secondaryIdx);
            Assert.True(broadIdx >= 0);
        }

        [Fact]
        public void RankCandidates_PrioritizesDirectControllerLinkAndHighestTrackCoverage_AcrossGenericAndLegacyClips()
        {
            var scene = new SyntheticSceneBuilder();

            var rootFullMatchNoLink = scene.AddGameObject("RigFullMatch", isActive: true);
            var fullArm = scene.AddGameObject("Armature", isActive: true, parent: rootFullMatchNoLink);
            var fullPelvis = scene.AddGameObject("Pelvis", isActive: true, parent: fullArm);
            var fullHead = scene.AddGameObject("Head", isActive: true, parent: fullPelvis);
            scene.AddSkinnedMeshRenderer(fullHead, enabled: true);

            var rootPartialMatch = scene.AddGameObject("RigPartialMatch", isActive: true);
            var partialArm = scene.AddGameObject("Armature", isActive: true, parent: rootPartialMatch);
            scene.AddSkinnedMeshRenderer(partialArm, enabled: true);

            var rootDirectLink = scene.AddGameObject("RigDirectController", isActive: true);
            var linkedArm = scene.AddGameObject("Armature", isActive: true, parent: rootDirectLink);
            var linkedPelvis = scene.AddGameObject("Pelvis", isActive: true, parent: linkedArm);
            var linkedHead = scene.AddGameObject("Head", isActive: true, parent: linkedPelvis);
            scene.AddSkinnedMeshRenderer(linkedHead, enabled: true);

            var clip = scene.AddAnimationClip(
                "IdleClip",
                genericBindingPaths: new[] { "Armature", "Armature/Pelvis", "Armature/Pelvis/Head" });
            scene.AttachAnimatorOverrideController(rootDirectLink, clip);

            var service = new AnimationTargetPartFilterService();
            var ranked = service.RankCandidates(
                clip,
                new[] { rootPartialMatch, rootFullMatchNoLink, rootDirectLink });

            Assert.Equal(3, ranked.Count);
            Assert.Equal(rootDirectLink.m_PathID, ranked[0].RootGameObjectPathId);
            Assert.True(ranked[0].HasDirectControllerLink);
            Assert.Equal(3, ranked[0].MatchedTrackCount);

            Assert.Equal(rootFullMatchNoLink.m_PathID, ranked[1].RootGameObjectPathId);
            Assert.False(ranked[1].HasDirectControllerLink);
            Assert.Equal(3, ranked[1].MatchedTrackCount);

            Assert.Equal(rootPartialMatch.m_PathID, ranked[2].RootGameObjectPathId);
            Assert.Equal(1, ranked[2].MatchedTrackCount);
            Assert.True(ranked[0].Score > ranked[1].Score);
            Assert.True(ranked[1].Score > ranked[2].Score);

            // Legacy Animation component direct link + explicit curve paths.
            var legacyRoot = scene.AddGameObject("LegacyDoor", isActive: true);
            var hinge = scene.AddGameObject("Hinge", isActive: true, parent: legacyRoot);
            var doorMesh = scene.AddMeshRenderer(hinge, enabled: true);
            var legacyClip = scene.AddAnimationClip("DoorOpen", legacyCurvePaths: new[] { "Hinge" });
            scene.AttachLegacyAnimation(legacyRoot, legacyClip);

            Assert.True(service.HasDirectControllerOrAnimationLink(legacyRoot, legacyClip));
            var legacyResolution = service.ResolveRootParts(
                legacyRoot,
                legacyClip,
                new AnimationTargetPartFilterOptions { RequireTrackMatchWhenAvailable = true });
            Assert.Single(legacyResolution.SelectedRenderers);
            Assert.Same(doorMesh, legacyResolution.SelectedRenderers[0]);
            Assert.Equal(1, legacyResolution.TrackMatchedPathCount);
            Assert.Equal(1, legacyResolution.TotalClipTrackPaths);
        }

        [Fact]
        public void PreviewCache_ProvidesO1HitsAndEnforcesLruAndByteBudgetEviction()
        {
            var evicted = new List<string>();
            var cache = new AnimationTargetPreviewCache<string>(
                maxEntries: 3,
                maxEstimatedBytes: 100,
                sizeEstimator: value => value.Length * 10L,
                onEvict: evicted.Add);

            var k1 = new AnimationTargetCacheKey("clip1", "cand1", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            var k2 = new AnimationTargetCacheKey("clip1", "cand2", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            var k3 = new AnimationTargetCacheKey("clip1", "cand3", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            var k4 = new AnimationTargetCacheKey("clip1", "cand4", false, AnimationTargetScopeMode.SingleRootActiveOnly);

            var factoryCalls = 0;
            Assert.Equal("aaa", cache.GetOrAdd(k1, _ => { factoryCalls++; return "aaa"; })); // 30 bytes
            Assert.Equal("bbb", cache.GetOrAdd(k2, _ => { factoryCalls++; return "bbb"; })); // 30 bytes
            Assert.Equal("ccc", cache.GetOrAdd(k3, _ => { factoryCalls++; return "ccc"; })); // 30 bytes
            Assert.Equal(3, factoryCalls);

            // Repeated dropdown switch back to k1 must hit cache without calling factory and promote k1 as MRU.
            Assert.True(cache.TryGet(k1, out var hit1));
            Assert.Equal("aaa", hit1);
            Assert.Equal("aaa", cache.GetOrAdd(k1, _ => { factoryCalls++; return "rebuilt"; }));
            Assert.Equal(3, factoryCalls);

            // Adding k4 (30 bytes) exceeds MaxEntries (3) and MaxEstimatedBytes (100 -> 120), so LRU (k2) is evicted.
            Assert.Equal("ddd", cache.GetOrAdd(k4, _ => { factoryCalls++; return "ddd"; }));
            Assert.False(cache.TryGet(k2, out _));
            Assert.True(cache.TryGet(k1, out _));
            Assert.True(cache.TryGet(k3, out _));
            Assert.True(cache.TryGet(k4, out _));
            Assert.Contains("bbb", evicted);

            // Byte-budget eviction: adding a 70-byte item must evict older entries until <= 100 bytes.
            var kBig = new AnimationTargetCacheKey("clip1", "candBig", true, AnimationTargetScopeMode.SingleRootAllParts);
            cache.TrySet(kBig, "1234567"); // 70 bytes

            var stats = cache.GetStats();
            Assert.True(stats.CurrentEstimatedBytes <= 100);
            Assert.True(stats.CurrentEntries <= 2);
            Assert.True(stats.Evictions >= 2);
            Assert.True(stats.Hits >= 5);
            Assert.True(stats.Misses >= 4);

            // InvalidateProject clears everything and resets current size/count.
            cache.InvalidateProject();
            var afterInvalidate = cache.GetStats();
            Assert.Equal(0, afterInvalidate.CurrentEntries);
            Assert.Equal(0, afterInvalidate.CurrentEstimatedBytes);
            Assert.False(cache.TryGet(kBig, out _));
        }

        [Fact]
        public async Task PreviewCache_CoalescesConcurrentGetOrAddAsync_AndHandlesCancellationAndInvalidateSafely()
        {
            var cache = new AnimationTargetPreviewCache<string>(maxEntries: 8, maxEstimatedBytes: 1024 * 1024);
            var key = new AnimationTargetCacheKey("clipA", "candA", false, AnimationTargetScopeMode.SingleRootActiveOnly);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var factoryExecutions = 0;

            Task<string> Factory(AnimationTargetCacheKey _, CancellationToken ct)
            {
                Interlocked.Increment(ref factoryExecutions);
                return WaitAndReturnAsync(ct);

                async Task<string> WaitAndReturnAsync(CancellationToken token)
                {
                    using var reg = token.Register(() => gate.TrySetCanceled(token));
                    await gate.Task.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return "prepared-rig-entry";
                }
            }

            // Two concurrent callers for the same key must coalesce into ONE factory invocation.
            using var cts1 = new CancellationTokenSource();
            using var cts2 = new CancellationTokenSource();

            var t1 = cache.GetOrAddAsync(key, Factory, cts1.Token, estimatedBytes: 256);
            var t2 = cache.GetOrAddAsync(key, Factory, cts2.Token, estimatedBytes: 256);

            // Cancelling only caller 1 must cancel t1 without killing caller 2's shared load.
            cts1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await t1);

            gate.TrySetResult(true);
            var result2 = await t2;
            Assert.Equal("prepared-rig-entry", result2);
            Assert.Equal(1, Volatile.Read(ref factoryExecutions));
            Assert.True(cache.TryGet(key, out var cached));
            Assert.Equal("prepared-rig-entry", cached);

            // Single waiter cancellation cancels the shared factory cleanly and allows subsequent retry.
            var keyCancel = new AnimationTargetCacheKey("clipB", "candB", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            var factoryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var factoryObservedCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var singleCts = new CancellationTokenSource();
            var cancelledLoad = cache.GetOrAddAsync(
                keyCancel,
                async (_, ct) =>
                {
                    factoryStarted.TrySetResult(true);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                        return "never";
                    }
                    catch (OperationCanceledException)
                    {
                        factoryObservedCancel.TrySetResult(true);
                        throw;
                    }
                },
                singleCts.Token);

            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            singleCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledLoad);
            Assert.True(await factoryObservedCancel.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // Fresh call after cancellation succeeds and caches normally.
            var recovered = await cache.GetOrAddAsync(keyCancel, (_, _) => Task.FromResult("recovered-entry"), CancellationToken.None, estimatedBytes: 128);
            Assert.Equal("recovered-entry", recovered);

            // Prefetch warms uncached keys without failing on already-cached keys.
            var keyPrefetch = new AnimationTargetCacheKey("clipC", "candC", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            await cache.PrefetchAsync(keyPrefetch, (_, _) => Task.FromResult("prefetched"), CancellationToken.None, estimatedBytes: 64);
            Assert.True(cache.TryGet(keyPrefetch, out var prefetched));
            Assert.Equal("prefetched", prefetched);

            // InvalidateProject cancels in-flight loads and prevents stale results from entering the cache.
            var keyStale = new AnimationTargetCacheKey("clipD", "candD", false, AnimationTargetScopeMode.SingleRootActiveOnly);
            var staleStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowStaleFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var staleTask = cache.GetOrAddAsync(
                keyStale,
                async (_, _) =>
                {
                    staleStarted.TrySetResult(true);
                    await allowStaleFinish.Task.ConfigureAwait(false);
                    return "stale-value";
                },
                CancellationToken.None,
                estimatedBytes: 64);

            await staleStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cache.InvalidateProject();
            allowStaleFinish.TrySetResult(true);
            _ = await staleTask;

            Assert.False(cache.TryGet(keyStale, out _));
            Assert.Equal(0, cache.GetStats().CurrentEntries);
        }

        [Fact]
        public void RealUnityFixture_ResolvesHierarchiesRanksCandidatesAndCachesDropdownSwitches()
        {
            var fixturePath = Path.Combine(
                LocateRepositoryRoot(),
                "AssetStudio.Tests",
                "Fixtures",
                "Unity",
                "6000.5",
                "fixture",
                "StandaloneWindows64",
                "lz4",
                "fixture");

            Assert.True(File.Exists(fixturePath), $"Real Unity fixture not found at: {fixturePath}");

            using var manager = new AssetsManager { LazyLoading = false, ReportInputFailures = true };
            manager.LoadFiles(fixturePath);

            var loadedFile = Assert.Single(manager.assetsFileList);
            var gameObjects = loadedFile.Objects.OfType<GameObject>().ToList();
            Assert.NotEmpty(gameObjects);

            var rootGameObjects = gameObjects
                .Where(go => go.m_Transform == null
                    || go.m_Transform.m_Father == null
                    || !go.m_Transform.m_Father.TryGet(out _))
                .ToList();
            Assert.NotEmpty(rootGameObjects);

            var clip = loadedFile.Objects.OfType<AnimationClip>().FirstOrDefault();
            var service = new AnimationTargetPartFilterService();
            var ranked = service.RankCandidates(clip, rootGameObjects, AnimationTargetPartFilterOptions.Default);

            Assert.Equal(rootGameObjects.Count, ranked.Count);
            Assert.All(ranked, summary =>
            {
                Assert.False(string.IsNullOrWhiteSpace(summary.CandidateId));
                Assert.False(string.IsNullOrWhiteSpace(summary.DisplayLabel));
                Assert.True(summary.ActivePartCount <= summary.TotalPartCount);
            });

            var cache = new AnimationTargetPreviewCache<AnimationTargetPartResolution>(
                maxEntries: 16,
                maxEstimatedBytes: 1024 * 1024,
                sizeEstimator: res => 256L + res.SelectedRenderers.Count * 128L);

            var clipId = clip != null ? $"{loadedFile.fileName}:{clip.m_PathID}" : "none";
            var rootByPathId = rootGameObjects.ToDictionary(go => go.m_PathID);

            foreach (var candidate in ranked)
            {
                var key = new AnimationTargetCacheKey(clipId, candidate.CandidateId, false, candidate.ScopeMode);
                var resolved = cache.GetOrAdd(
                    key,
                    _ => service.ResolveRootParts(rootByPathId[candidate.RootGameObjectPathId], clip, AnimationTargetPartFilterOptions.Default));

                Assert.Equal(candidate.RootGameObjectPathId, resolved.RootGameObjectPathId);
                Assert.Equal(candidate.TotalPartCount, resolved.TotalHierarchyPartCount);
                Assert.Equal(candidate.ActivePartCount, resolved.ActivePartCount);
            }

            // Re-selecting every candidate must be 100% cache hits.
            var statsBeforeSwitch = cache.GetStats();
            foreach (var candidate in ranked)
            {
                var key = new AnimationTargetCacheKey(clipId, candidate.CandidateId, false, candidate.ScopeMode);
                Assert.True(cache.TryGet(key, out var cached));
                Assert.Equal(candidate.RootGameObjectPathId, cached.RootGameObjectPathId);
            }

            var statsAfterSwitch = cache.GetStats();
            Assert.Equal(statsBeforeSwitch.Hits + ranked.Count, statsAfterSwitch.Hits);
            Assert.Equal(statsBeforeSwitch.Misses, statsAfterSwitch.Misses);
        }

        private static string LocateRepositoryRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current != null)
            {
                if (File.Exists(Path.Combine(current.FullName, "AssetStudio.sln")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }

            return AppContext.BaseDirectory;
        }

        private sealed class SyntheticSceneBuilder
        {
            private readonly SerializedFile _file;
            private long _nextPathId = 100;

            public SyntheticSceneBuilder()
            {
                _file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
                _file.fileName = "synthetic_scene.assets";
                _file.fullName = "synthetic_scene.assets";
                _file.originalPath = "synthetic_scene.assets";
                _file.Objects = new List<Object>();
                _file.ObjectsDic = new Dictionary<long, Object>();
                _file.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
                _file.m_Externals = new List<FileIdentifier>();

                var lockField = typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic);
                lockField?.SetValue(_file, new object());
            }

            public GameObject AddGameObject(string name, bool isActive = true, GameObject? parent = null)
            {
                var go = CreateObject<GameObject>();
                go.m_Name = name;
                go.m_IsActive = isActive;

                var transform = CreateObject<Transform>();
                transform.m_GameObject = MakePPtr(go);
                transform.m_Children = Array.Empty<PPtr<Transform>>();
                transform.m_Father = parent?.m_Transform != null
                    ? MakePPtr(parent.m_Transform)
                    : new PPtr<Transform>(0, 0, _file);

                go.m_Transform = transform;
                go.m_Components = new PPtr<Component>[] { new PPtr<Component>(0, transform.m_PathID, _file) };

                if (parent?.m_Transform != null)
                {
                    var existing = parent.m_Transform.m_Children ?? Array.Empty<PPtr<Transform>>();
                    var updated = new PPtr<Transform>[existing.Length + 1];
                    Array.Copy(existing, updated, existing.Length);
                    updated[existing.Length] = MakePPtr(transform);
                    parent.m_Transform.m_Children = updated;
                }

                return go;
            }

            public SkinnedMeshRenderer AddSkinnedMeshRenderer(GameObject owner, bool enabled = true)
            {
                var smr = CreateObject<SkinnedMeshRenderer>();
                smr.m_GameObject = MakePPtr(owner);
                smr.m_Enabled = enabled;
                smr.m_Materials = Array.Empty<PPtr<Material>>();
                smr.m_Bones = Array.Empty<PPtr<Transform>>();
                owner.m_SkinnedMeshRenderer = smr;
                AppendComponent(owner, smr);
                return smr;
            }

            public MeshRenderer AddMeshRenderer(GameObject owner, bool enabled = true)
            {
                var mr = CreateObject<MeshRenderer>();
                mr.m_GameObject = MakePPtr(owner);
                mr.m_Enabled = enabled;
                mr.m_Materials = Array.Empty<PPtr<Material>>();
                owner.m_MeshRenderer = mr;
                AppendComponent(owner, mr);
                return mr;
            }

            public AnimationClip AddAnimationClip(
                string name,
                string[]? genericBindingPaths = null,
                string[]? legacyCurvePaths = null)
            {
                var clip = CreateObject<AnimationClip>();
                clip.m_Name = name;
                clip.m_RotationCurves = Array.Empty<QuaternionCurve>();
                clip.m_CompressedRotationCurves = Array.Empty<CompressedAnimationCurve>();
                clip.m_EulerCurves = Array.Empty<Vector3Curve>();
                clip.m_PositionCurves = Array.Empty<Vector3Curve>();
                clip.m_ScaleCurves = Array.Empty<Vector3Curve>();
                clip.m_FloatCurves = Array.Empty<FloatCurve>();
                clip.m_PPtrCurves = Array.Empty<PPtrCurve>();
                clip.m_DiscreteCurves = Array.Empty<DiscreteCurve>();

                if (genericBindingPaths != null && genericBindingPaths.Length > 0)
                {
                    var bindingConst = (AnimationClipBindingConstant)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClipBindingConstant));
                    bindingConst.genericBindings = genericBindingPaths
                        .Select(p =>
                        {
                            var gb = (GenericBinding)RuntimeHelpers.GetUninitializedObject(typeof(GenericBinding));
                            gb.path = AnimationTargetPartFilterService.ComputeUnityPathHash(p);
                            gb.typeID = ClassIDType.Transform;
                            gb.attribute = 1;
                            return gb;
                        })
                        .ToArray();
                    bindingConst.pptrCurveMapping = Array.Empty<PPtr<Object>>();
                    clip.m_ClipBindingConstant = bindingConst;
                }

                if (legacyCurvePaths != null && legacyCurvePaths.Length > 0)
                {
                    clip.m_PositionCurves = legacyCurvePaths
                        .Select(p =>
                        {
                            var curve = (Vector3Curve)RuntimeHelpers.GetUninitializedObject(typeof(Vector3Curve));
                            curve.path = p;
                            return curve;
                        })
                        .ToArray();
                }

                return clip;
            }

            public Animator AttachAnimatorController(GameObject owner, params AnimationClip[] clips)
            {
                var controller = CreateObject<AnimatorController>();
                controller.m_Name = $"{owner.m_Name}_Controller";
                controller.m_TOS = Array.Empty<KeyValuePair<uint, string>>();
                controller.m_AnimationClips = clips.Select(MakePPtr).ToArray();

                var animator = CreateObject<Animator>();
                animator.m_GameObject = MakePPtr(owner);
                animator.m_Avatar = new PPtr<Avatar>(0, 0, _file);
                animator.m_Controller = new PPtr<RuntimeAnimatorController>(0, controller.m_PathID, _file);
                owner.m_Animator = animator;
                AppendComponent(owner, animator);
                return animator;
            }

            public Animator AttachAnimatorOverrideController(GameObject owner, AnimationClip overrideClip)
            {
                var overrideController = CreateObject<AnimatorOverrideController>();
                overrideController.m_Name = $"{owner.m_Name}_OverrideController";
                overrideController.m_Controller = new PPtr<RuntimeAnimatorController>(0, 0, _file);

                var pair = (AnimationClipOverride)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClipOverride));
                pair.m_OriginalClip = new PPtr<AnimationClip>(0, 0, _file);
                pair.m_OverrideClip = MakePPtr(overrideClip);
                overrideController.m_Clips = new[] { pair };

                var animator = CreateObject<Animator>();
                animator.m_GameObject = MakePPtr(owner);
                animator.m_Avatar = new PPtr<Avatar>(0, 0, _file);
                animator.m_Controller = new PPtr<RuntimeAnimatorController>(0, overrideController.m_PathID, _file);
                owner.m_Animator = animator;
                AppendComponent(owner, animator);
                return animator;
            }

            public Animation AttachLegacyAnimation(GameObject owner, params AnimationClip[] clips)
            {
                var animation = CreateObject<Animation>();
                animation.m_GameObject = MakePPtr(owner);
                animation.m_Animations = clips.Select(MakePPtr).ToArray();
                owner.m_Animation = animation;
                AppendComponent(owner, animation);
                return animation;
            }

            private T CreateObject<T>() where T : Object
            {
                var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
                obj.assetsFile = _file;
                obj.m_PathID = _nextPathId++;
                _file.Objects.Add(obj);
                _file.ObjectsDic[obj.m_PathID] = obj;
                return obj;
            }

            private PPtr<T> MakePPtr<T>(T obj) where T : Object
            {
                return new PPtr<T>(0, obj.m_PathID, _file);
            }

            private void AppendComponent(GameObject owner, Component component)
            {
                var existing = owner.m_Components ?? Array.Empty<PPtr<Component>>();
                var updated = new PPtr<Component>[existing.Length + 1];
                Array.Copy(existing, updated, existing.Length);
                updated[existing.Length] = new PPtr<Component>(0, component.m_PathID, _file);
                owner.m_Components = updated;
            }
        }
    }
}
