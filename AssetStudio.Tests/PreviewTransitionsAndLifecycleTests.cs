using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class PreviewTransitionsAndLifecycleTests : IDisposable
    {
        private readonly string _tempDir;

        public PreviewTransitionsAndLifecycleTests()
        {
            _tempDir = Path.Combine(
                Path.GetTempPath(),
                "AssetStudio_PreviewTransitionTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        private sealed class FakePlayerHandle
        {
            public FakePlayerHandle(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public int State; // 0 = Opening, 1 = Open, 2 = Released
            public int DisposedCount;
        }

        [Fact]
        public async Task VideoPlayerHandleSlot_ResetBeforeInstall_RejectsInstallAndDisposesOnTeardownQueue()
        {
            var slot = new VideoPlayerControl.HandleGenerationSlot<FakePlayerHandle>();
            using var teardownQueue = new VideoPlayerTeardownQueue("TestVideoSlotResetBeforeInstall");

            var expectedGen = slot.BeginNextGeneration(out var prev);
            Assert.Null(prev);
            Assert.Equal(1L, expectedGen);

            var candidate = new FakePlayerHandle("clip-a");

            // Simulate ResetMedia() winning the race before OpenCore installs the handle.
            bool detachedCallbackRan = false;
            var resetGen = slot.AdvanceGenerationAndDetach(out var detached, onDetached: () => detachedCallbackRan = true);
            Assert.True(detachedCallbackRan);
            Assert.Null(detached);
            Assert.Equal(2L, resetGen);

            var installed = slot.TryInstallOpeningHandle(expectedGen, candidate, CancellationToken.None, out var replaced);
            Assert.False(installed);
            Assert.Null(replaced);
            Assert.Null(slot.ActiveHandle);

            var disposedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await teardownQueue.EnqueueTeardownAsync(
                () =>
                {
                    if (Interlocked.Exchange(ref candidate.State, 2) != 2)
                    {
                        Interlocked.Increment(ref candidate.DisposedCount);
                    }
                },
                () => disposedTcs.TrySetResult());

            await disposedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, Volatile.Read(ref candidate.DisposedCount));
            Assert.Equal(2, Volatile.Read(ref candidate.State));
        }

        [Fact]
        public async Task VideoPlayerHandleSlot_ResetDuringOpen_RejectsCommitAndPreventsLoadedStateLeak()
        {
            var slot = new VideoPlayerControl.HandleGenerationSlot<FakePlayerHandle>();
            using var teardownQueue = new VideoPlayerTeardownQueue("TestVideoSlotResetDuringOpen");

            bool hasMediaLoaded = false;
            string? currentPath = null;

            var expectedGen = slot.BeginNextGeneration(out _, onReset: () =>
            {
                hasMediaLoaded = false;
                currentPath = null;
            });

            var candidate = new FakePlayerHandle("clip-open-race");
            Assert.True(slot.TryInstallOpeningHandle(expectedGen, candidate, CancellationToken.None, out var replaced));
            Assert.Null(replaced);
            Assert.Same(candidate, slot.ActiveHandle);

            // Simulate ResetMedia() arriving while player.Open() / DecodeFirstFrame() is running.
            slot.AdvanceGenerationAndDetach(out var detachedByReset, onDetached: () =>
            {
                hasMediaLoaded = false;
                currentPath = null;
            });
            Assert.Same(candidate, detachedByReset);
            Assert.Null(slot.ActiveHandle);

            var teardownDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = teardownQueue.EnqueueTeardownAsync(
                () =>
                {
                    if (Interlocked.Exchange(ref candidate.State, 2) != 2)
                    {
                        Interlocked.Increment(ref candidate.DisposedCount);
                    }
                },
                () => teardownDone.TrySetResult());

            await teardownDone.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var committed = slot.TryCommitOpenedHandle(
                expectedGen,
                candidate,
                CancellationToken.None,
                static h => Interlocked.CompareExchange(ref h.State, 1, 0) == 0,
                onCommitted: () =>
                {
                    hasMediaLoaded = true;
                    currentPath = "stale.mp4";
                });

            Assert.False(committed);
            Assert.False(hasMediaLoaded);
            Assert.Null(currentPath);
            Assert.Null(slot.ActiveHandle);
            Assert.Equal(1, Volatile.Read(ref candidate.DisposedCount));
        }

        [Fact]
        public void VideoPlayerHandleSlot_ConcurrentNewOpen_SupersedesOlderOpenCleanly()
        {
            var slot = new VideoPlayerControl.HandleGenerationSlot<FakePlayerHandle>();

            var gen1 = slot.BeginNextGeneration(out _);
            var handle1 = new FakePlayerHandle("clip-1");
            Assert.True(slot.TryInstallOpeningHandle(gen1, handle1, CancellationToken.None, out _));

            // Newer OpenAsync starts before handle1 finishes opening.
            var gen2 = slot.BeginNextGeneration(out var evictedFromGen1);
            Assert.Same(handle1, evictedFromGen1);

            var handle2 = new FakePlayerHandle("clip-2");
            Assert.True(slot.TryInstallOpeningHandle(gen2, handle2, CancellationToken.None, out _));
            Assert.True(slot.TryCommitOpenedHandle(
                gen2,
                handle2,
                CancellationToken.None,
                static h => Interlocked.CompareExchange(ref h.State, 1, 0) == 0));

            // Late commit from gen1 must fail without disturbing gen2.
            var lateGen1Commit = slot.TryCommitOpenedHandle(
                gen1,
                handle1,
                CancellationToken.None,
                static h => Interlocked.CompareExchange(ref h.State, 1, 0) == 0);

            Assert.False(lateGen1Commit);
            Assert.Same(handle2, slot.ActiveHandle);
            Assert.Equal(1, Volatile.Read(ref handle2.State));
        }

        [Fact]
        public void VideoPlayerHandleSlot_CancelledToken_BlocksInstallAndCommit()
        {
            var slot = new VideoPlayerControl.HandleGenerationSlot<FakePlayerHandle>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var gen = slot.BeginNextGeneration(out _);
            var h1 = new FakePlayerHandle("cancelled-install");
            Assert.False(slot.TryInstallOpeningHandle(gen, h1, cts.Token, out _));
            Assert.Null(slot.ActiveHandle);

            var h2 = new FakePlayerHandle("cancelled-commit");
            Assert.True(slot.TryInstallOpeningHandle(gen, h2, CancellationToken.None, out _));
            Assert.False(slot.TryCommitOpenedHandle(
                gen,
                h2,
                cts.Token,
                static h => Interlocked.CompareExchange(ref h.State, 1, 0) == 0));
            Assert.Null(slot.ActiveHandle);
        }

        [Fact]
        public async Task VideoPreviewCoordinator_ResetAndClearCache_EvictsAndDeletesAllCachedTempFiles()
        {
            using var coordinator = new VideoPreviewSessionCoordinator(_tempDir, maxCachedTempFiles: 2);

            var bytes1 = new byte[] { 0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70 };
            var bytes2 = new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x01, 0x02, 0x03, 0x04 };

            var session1 = coordinator.BeginSession("video-1");
            var prepared1 = await coordinator.PrepareOrReuseFileAsync("video-1", session1, ct =>
                VideoPreviewService.PrepareVideoFile(
                    "video-1",
                    "SampleClipOne",
                    101L,
                    ".mp4",
                    videoClip: null,
                    rawVideoBytes: bytes1,
                    tempDirectory: _tempDir,
                    cancellationToken: ct));

            Assert.NotNull(prepared1);
            Assert.True(File.Exists(prepared1!.FilePath));
            coordinator.NotifyPlayerReleasedFile("video-1", prepared1.FilePath, deleteImmediately: false);

            var session2 = coordinator.BeginSession("video-2");
            var prepared2 = await coordinator.PrepareOrReuseFileAsync("video-2", session2, ct =>
                VideoPreviewService.PrepareVideoFile(
                    "video-2",
                    "SampleClipTwo",
                    102L,
                    ".webm",
                    videoClip: null,
                    rawVideoBytes: bytes2,
                    tempDirectory: _tempDir,
                    cancellationToken: ct));

            Assert.NotNull(prepared2);
            Assert.True(File.Exists(prepared2!.FilePath));
            Assert.Equal(2, coordinator.CachedTempFileCount);

            // Simulate VideoReset(clearTempCache: true): release active file and clear coordinator cache.
            coordinator.NotifyPlayerReleasedFile("video-2", prepared2.FilePath, deleteImmediately: true);
            coordinator.ResetAndClearCache();

            Assert.Equal(0, coordinator.CachedTempFileCount);
            Assert.False(coordinator.IsSessionCurrent(session2));

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
            while ((File.Exists(prepared1.FilePath) || File.Exists(prepared2.FilePath)) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.False(File.Exists(prepared1.FilePath));
            Assert.False(File.Exists(prepared2.FilePath));
        }

        [Fact]
        public void PreviewSessionAndMediaViewModels_CompleteSurfaceReset_ClearsCompetingVisibilityState()
        {
            using var vm = new MainWindowViewModel(dispatchToUi: static action => action());

            vm.MediaPlayback.SelectVideo("SampleVideo", "Loaded");
            Assert.True(vm.MediaPlayback.IsVideoActive);
            vm.PreviewSession.ActivateSurface(PreviewSurfaceKind.Video, asset: null, title: "SampleVideo");
            Assert.Equal(PreviewSurfaceKind.Video, vm.PreviewSession.ActiveKind);

            vm.PreviewSession.ShowGameObjectInspector(new GameObjectInspectorSnapshot
            {
                Name = "RootObject",
                Tag = 0,
                Layer = 0,
                IsActive = true,
                PathId = 42L,
                SourceFileName = "level0",
                Components = Array.Empty<GameObjectComponentInfo>()
            });
            Assert.True(vm.PreviewSession.IsGameObjectInspectorVisible);

            // Transition to None and reset competing media/inspector state.
            vm.MediaPlayback.ResetIfActive(ActiveMediaKind.Video);
            vm.MediaPlayback.ResetIfActive(ActiveMediaKind.Audio);
            vm.PreviewSession.ClearMonoBehaviourTree();
            vm.PreviewSession.ClearGameObjectInspector();
            vm.PreviewSession.ActivateSurface(PreviewSurfaceKind.None, asset: null, title: "[Preview Panel]", isLoading: false);

            Assert.False(vm.MediaPlayback.IsVideoActive);
            Assert.False(vm.MediaPlayback.IsAudioActive);
            Assert.False(vm.PreviewSession.IsGameObjectInspectorVisible);
            Assert.False(vm.PreviewSession.HasMonoBehaviourTree);
            Assert.Equal(PreviewSurfaceKind.None, vm.PreviewSession.ActiveKind);
            Assert.Equal("[Preview Panel]", vm.PreviewSession.PreviewTitle);
        }

        [Fact]
        public void SourceInvariants_ClearPreviewAndResetForm_PerformCompleteOrderedTeardown()
        {
            var repoRoot = FindRepoRoot();
            var windowSettings = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.WindowSettings.cs"));

            var clearPreviewBody = ExtractMethodBody(windowSettings, "private void ClearPreview(");
            Assert.Contains("_previewRequestCoordinator.CancelCurrent()", clearPreviewBody);
            Assert.Contains("_animationPreviewCoordinator.CancelCurrent()", clearPreviewBody);
            Assert.Contains("Interlocked.Increment(ref texturePreviewIdCounter)", clearPreviewBody);
            Assert.Contains("ClearScene3DAndLive2DPreviewState()", clearPreviewBody);
            Assert.Contains("ClearUiAndParticlePreviewState()", clearPreviewBody);
            Assert.Contains("PreviewSession.ClearMonoBehaviourTree()", clearPreviewBody);
            Assert.Contains("PreviewSession.ClearGameObjectInspector()", clearPreviewBody);
            Assert.Contains("CloseAllDockedEditors(", clearPreviewBody);
            Assert.Contains("VideoReset()", clearPreviewBody);
            Assert.Contains("AudioReset()", clearPreviewBody);
            Assert.Contains("PreviewSession.ActivateSurface(PreviewSurfaceKind.None", clearPreviewBody);
            Assert.Contains("ScheduleLazyLruEviction(keepAtLeastOne: false)", clearPreviewBody);

            var cancelIdx = clearPreviewBody.IndexOf("_previewRequestCoordinator.CancelCurrent()", StringComparison.Ordinal);
            var counterIdx = clearPreviewBody.IndexOf("Interlocked.Increment(ref texturePreviewIdCounter)", StringComparison.Ordinal);
            var evictIdx = clearPreviewBody.IndexOf("ScheduleLazyLruEviction(", StringComparison.Ordinal);
            Assert.True(cancelIdx >= 0 && counterIdx > cancelIdx && evictIdx > counterIdx,
                "ClearPreview must cancel preview coordinators and bump texturePreviewIdCounter BEFORE scheduling LRU eviction.");

            var resetFormBody = ExtractMethodBody(windowSettings, "private void ResetForm()");
            Assert.Contains("ResetAssetGalleryThumbnails()", resetFormBody);
            Assert.Contains("CloseAllDockedEditors(", resetFormBody);
            Assert.Contains("VideoReset(clearTempCache: true)", resetFormBody);
        }

        [Fact]
        public void SourceInvariants_AllSurfaceSwitches_InvokeVideoResetAudioResetAndCleanup()
        {
            var repoRoot = FindRepoRoot();

            var guiExt = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.GuiExtensions.cs"));
            var scene3DBody = ExtractMethodBody(guiExt, "internal async Task PreviewSceneHierarchyNodeIn3DAsync(");
            AssertSurfaceSwitchTeardown(scene3DBody, "PreviewSceneHierarchyNodeIn3DAsync", requireClearGameObjectInspector: true);

            var live2DBody = ExtractMethodBody(guiExt, "OpenLive2DInteractivePreviewCommandHandlerAsync(");
            AssertSurfaceSwitchTeardown(live2DBody, "OpenLive2DInteractivePreviewCommandHandlerAsync", requireClearGameObjectInspector: true);
            Assert.Contains("ClearUiAndParticlePreviewState()", live2DBody);

            var loadModelsIdx = live2DBody.IndexOf("ViewModel.Live2DPreview.LoadModels(models)", StringComparison.Ordinal);
            var tabSwitchIdx = live2DBody.IndexOf("RightTabControl.SelectedIndex = 0;", StringComparison.Ordinal);
            var suppressIdx = live2DBody.IndexOf("_suppressNextRightTabSelectionPreview = true;", StringComparison.Ordinal);
            Assert.True(loadModelsIdx >= 0 && suppressIdx > loadModelsIdx && tabSwitchIdx > suppressIdx,
                "OpenLive2DInteractivePreviewCommandHandlerAsync must load Live2D models before suppressing and switching RightTabControl to Preview.");

            var uiParticle = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.UiAndParticlePreview.cs"));
            AssertSurfaceSwitchTeardown(
                ExtractMethodBody(uiParticle, "internal async Task PreviewSceneHierarchyNodeUiAsync("),
                "PreviewSceneHierarchyNodeUiAsync",
                requireClearGameObjectInspector: true);
            AssertSurfaceSwitchTeardown(
                ExtractMethodBody(uiParticle, "internal async Task PreviewSceneHierarchyNodeParticlesAsync("),
                "PreviewSceneHierarchyNodeParticlesAsync",
                requireClearGameObjectInspector: true);

            var nonMeshBody = ExtractMethodBody(uiParticle, "private async Task<bool> TryOpenUiOrParticlePreviewForNonMeshGameObjectBackgroundAsync(");
            Assert.Equal(2, CountOccurrences(nonMeshBody, "VideoReset()"));
            Assert.Equal(2, CountOccurrences(nonMeshBody, "AudioReset()"));
            Assert.Equal(2, CountOccurrences(nonMeshBody, "CancelPendingPreview()"));
            Assert.Equal(2, CountOccurrences(nonMeshBody, "CloseAllDockedEditors("));
            Assert.Equal(2, CountOccurrences(nonMeshBody, "ClearCurrentPreviewAssetPins()"));

            var sceneHierarchy = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.SceneHierarchy.cs"));
            AssertSurfaceSwitchTeardown(
                ExtractMethodBody(sceneHierarchy, "private void InspectSceneHierarchyNode("),
                "InspectSceneHierarchyNode",
                requireClearGameObjectInspector: false);

            var assetClasses = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.AssetClasses.cs"));
            var assetClassBody = ExtractMethodBody(assetClasses, "private void ShowAssetClassPreview(");
            AssertSurfaceSwitchTeardown(assetClassBody, "ShowAssetClassPreview", requireClearGameObjectInspector: true);
            Assert.Contains("ClearScene3DAndLive2DPreviewState()", assetClassBody);
            Assert.Contains("ClearUiAndParticlePreviewState()", assetClassBody);
        }

        [Fact]
        public void SourceInvariants_TabSuspendsMedia_AssetListFilterGuardsActiveInteractiveSurfaces_AndVideoLoopCancels()
        {
            var repoRoot = FindRepoRoot();

            var previewRouting = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.PreviewRouting.cs"));
            var suspendTabBody = ExtractMethodBody(previewRouting, "private void SuspendPreviewForHiddenTab()");
            Assert.Contains("IsVideoPreparationInFlight()", suspendTabBody);
            Assert.Contains("_lastPreviewedAssetUniqueId = null;", suspendTabBody);
            Assert.Contains("_tabSuspensionCoordinator.SuspendTab", suspendTabBody);

            var mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml.cs"));
            var suspendAvBody = ExtractMethodBody(mainWindowCs, "void ITabSuspensionTarget.SuspendAudioAndVideo()");
            Assert.Contains("FfmpegVideoPlayer", suspendAvBody);
            Assert.Contains("_ffmpegVideoTimer?.Stop()", suspendAvBody);
            Assert.Contains("_audioPlaybackService", suspendAvBody);
            Assert.Contains("_audioTimer?.Stop()", suspendAvBody);
            Assert.Contains("_2dAnimTimer?.Stop()", ExtractMethodBody(mainWindowCs, "void ITabSuspensionTarget.Suspend2DAnimation()"));
            Assert.Contains("_live2DPreviewTimer?.Stop()", ExtractMethodBody(mainWindowCs, "void ITabSuspensionTarget.SuspendLive2D()"));
            Assert.Contains("_scene3DAnimationTimer?.Stop()", ExtractMethodBody(mainWindowCs, "void ITabSuspensionTarget.SuspendScene3DAnimation()"));

            var previewAssetBody = ExtractMethodBody(previewRouting, "private void PreviewAsset(");
            Assert.Contains("ScheduleLazyLruEviction(keepAtLeastOne: true)", previewAssetBody);
            Assert.DoesNotContain("assetsManager.LruCache.EvictToBudget", previewAssetBody);

            var assetList = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.AssetList.cs"));
            var filterBody = ExtractMethodBody(assetList, "private async Task FilterAssetListAsync(");
            Assert.Contains("ViewModel.Scene3DPreview.IsSceneModeActive", filterBody);
            Assert.Contains("ViewModel.Scene3DPreview.IsLoading", filterBody);
            Assert.Contains("ViewModel.Live2DPreview.IsActive", filterBody);
            Assert.Contains("IsUiOrParticlePreviewActive", filterBody);
            Assert.Contains("RightTabControl.SelectedIndex == 3", filterBody);
            Assert.Contains("UpdateScriptForActiveSelectionAsync()", filterBody);
            Assert.Contains("_scriptRequestCoordinator.CancelCurrent()", filterBody);
            Assert.Contains("PreviewSession.ClearScript()", filterBody);

            var videoCs = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Video.cs"));
            var videoPlayerBody = ExtractMethodBody(videoCs, "private void PreviewVideoPlayer(");
            var elseIdx = videoPlayerBody.IndexOf("else", StringComparison.Ordinal);
            Assert.True(elseIdx >= 0);
            Assert.Contains("VideoReset();", videoPlayerBody[elseIdx..]);

            var mediaEndedBody = ExtractMethodBody(videoCs, "private void FfmpegVideoPlayer_MediaEnded(");
            Assert.Contains("CreateLinkedVideoSessionCts(forLoopReopen: true)", mediaEndedBody);
            Assert.Contains("OpenAsync(loopPath, loopCts.Token)", mediaEndedBody);
        }

        [Fact]
        public void SourceInvariants_RemainingFilesUseSnapshotObjectsInsteadOfDirectObjectsIteration()
        {
            var repoRoot = FindRepoRoot();
            var files = new[]
            {
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Modding.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Scene3DPicking.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Il2CppAudit.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.Export.cs"),
            };

            var directObjectsRegex = new Regex(@"\.Objects\b", RegexOptions.CultureInvariant);
            foreach (var file in files)
            {
                var content = File.ReadAllText(file);
                Assert.Contains("SnapshotObjects()", content);
                Assert.False(directObjectsRegex.IsMatch(content),
                    $"{Path.GetFileName(file)} must iterate via SnapshotObjects() instead of accessing SerializedFile.Objects directly.");
            }
        }

        private static void AssertSurfaceSwitchTeardown(string methodBody, string methodName, bool requireClearGameObjectInspector)
        {
            var requiredCalls = new List<string>
            {
                "CancelPendingPreview()",
                "VideoReset()",
                "AudioReset()",
                "Stop2DAnimation()",
                "HideAnimationPlayback()",
                "ClearTextAssetPreview()",
                "PreviewSession.ClearMonoBehaviourTree()",
                "CloseAllDockedEditors(",
                "ClearCurrentPreviewAssetPins()"
            };
            if (requireClearGameObjectInspector)
            {
                requiredCalls.Add("PreviewSession.ClearGameObjectInspector()");
            }

            foreach (var call in requiredCalls)
            {
                Assert.True(methodBody.Contains(call, StringComparison.Ordinal),
                    $"{methodName} must invoke {call} during surface switch teardown.");
            }
        }

        private static int CountOccurrences(string source, string value)
        {
            int count = 0;
            int index = 0;
            while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
        }

        private static string ExtractMethodBody(string source, string signatureAnchor)
        {
            var anchorIdx = source.IndexOf(signatureAnchor, StringComparison.Ordinal);
            Assert.True(anchorIdx >= 0, $"Could not locate '{signatureAnchor}'.");

            var braceStart = source.IndexOf('{', anchorIdx);
            Assert.True(braceStart >= 0, $"Could not locate opening brace for '{signatureAnchor}'.");

            int depth = 0;
            for (int i = braceStart; i < source.Length; i++)
            {
                if (source[i] == '{')
                {
                    depth++;
                }
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return source[braceStart..(i + 1)];
                    }
                }
            }

            throw new InvalidOperationException($"Unbalanced braces for '{signatureAnchor}'.");
        }

        private static string FindRepoRoot([CallerFilePath] string callerFilePath = "")
        {
            foreach (var seed in new[]
            {
                AppContext.BaseDirectory,
                Environment.CurrentDirectory,
                Path.GetDirectoryName(callerFilePath)
            })
            {
                if (string.IsNullOrWhiteSpace(seed))
                {
                    continue;
                }

                var dir = new DirectoryInfo(seed);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }

            throw new DirectoryNotFoundException("Could not locate AssetStudio.sln.");
        }
    }
}
