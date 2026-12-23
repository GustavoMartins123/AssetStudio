#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview;

internal sealed record AnimatorToolsHostCallbacks(
    AssetsManager AssetsManager,
    Func<List<SerializedFile>> GetLoadedFilesSnapshot,
    Action<AssetItem> EnsureLazyAssetReadyForPreview,
    Action<List<AssetItem>> EnsureLazyAssetsLoadedForExport,
    Func<AssetHandle, UnityObject?> ResolveSemanticRelationHandleForPreview);

internal sealed record AnimatorGraphSelectionValidation(
    bool IsValid,
    AssetItem? SelectedItem,
    string? ErrorMessage);

internal sealed record Prepared2DAnimationResult<TBitmap>(
    bool Success,
    string? FailureStatus,
    List<(float time, UnityObject asset)> OrderedFrames,
    float Duration,
    double SampleRate,
    Dictionary<UnityObject, TBitmap> Bitmaps);

internal readonly record struct TwoDAnimationFrameSelection(
    int FrameIndex,
    UnityObject Asset,
    int TotalFrames,
    double LoopTimeSeconds);

internal readonly record struct TwoDAnimationTickResult(
    bool HasFrames,
    bool IsPaused,
    TwoDAnimationFrameSelection? FrameUpdate,
    bool CompletedNow);

internal enum TwoDAnimationPlayAction
{
    None,
    Restart,
    Resume
}

internal readonly record struct TwoDAnimationSize(double Width, double Height);

internal readonly record struct AnimationProgressBarState(
    bool ShouldSync,
    double Maximum,
    bool IsEnabled,
    double Value);

internal sealed class AnimatorAnimationPreviewCoordinator
{
    internal const double TwoDAnimationMinPreviewFill = 0.025;
    internal const double TwoDAnimationDefaultPreviewFill = 0.10;
    internal const double TwoDAnimationMaxPreviewFill = 1.0;
    internal const double TwoDAnimationZoomFactor = 1.12;

    private readonly FrameTimelineClock _2dAnimClock = new();
    private List<(float time, UnityObject asset)> _2dAnimFrames = new();
    private double[] _2dAnimKeyframeTimes = Array.Empty<double>();
    private float _2dAnimDuration;
    private int _2dAnimCurrentFrameIndex;
    private bool _2dAnimPaused;
    private bool _is2dAnimationPreviewActive;
    private double _2dAnimPreviewFill = TwoDAnimationDefaultPreviewFill;

    private bool _isUpdatingAnimationProgress;
    private bool _isAnimationDragging;

    internal FrameTimelineClock TwoDAnimationClock => _2dAnimClock;
    internal bool Is2DAnimationPreviewActive => _is2dAnimationPreviewActive;
    internal bool Is2DAnimationPaused => _2dAnimPaused;
    internal int TwoDAnimationFrameCount => _2dAnimFrames.Count;
    internal float TwoDAnimationDuration => _2dAnimDuration;

    internal bool IsUpdatingAnimationProgress
    {
        get => _isUpdatingAnimationProgress;
        set => _isUpdatingAnimationProgress = value;
    }

    internal bool IsAnimationDragging
    {
        get => _isAnimationDragging;
        set => _isAnimationDragging = value;
    }

    internal static void StartAnimatorGraphPreview(
        AssetsManager assetsManager,
        UnityObject asset,
        PreviewSessionViewModel previewSession,
        Func<bool> isCurrent,
        Action<Action> dispatchToUi,
        Action<string, string?> applyTextOnUi,
        Action<string> logError,
        CancellationToken token)
    {
        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var text = BuildAnimatorGraphPreviewText(assetsManager, asset, token);
                token.ThrowIfCancellationRequested();
                var truncated = PreviewSessionViewModel.TruncatePreviewText(text);
                dispatchToUi(() =>
                {
                    if (!isCurrent())
                    {
                        return;
                    }

                    previewSession.ShowTextPreview(truncated, PreviewSurfaceKind.AnimatorGraph, truncate: false);
                    applyTextOnUi(truncated, null);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"Animator preview failed: {ex}");
                var errorText = PreviewSessionViewModel.TruncatePreviewText(
                    $"Failed to load animator preview:{Environment.NewLine}{ex.Message}");
                dispatchToUi(() =>
                {
                    if (!isCurrent())
                    {
                        return;
                    }

                    previewSession.ShowTextPreview(errorText, PreviewSurfaceKind.AnimatorGraph, truncate: false);
                    applyTextOnUi(errorText, $"Animator preview error: {ex.Message}");
                });
            }
        }, token);
    }

    internal static string BuildAnimatorGraphPreviewText(
        AssetsManager assetsManager,
        UnityObject asset,
        CancellationToken cancellationToken)
    {
        AnimatorController? controller = null;
        AnimatorOverrideController? overrideController = null;
        string header = string.Empty;

        if (asset is Animator animator)
        {
            var animName = animator.m_GameObject.TryGet(out var go) ? go.m_Name : "Animator";
            header = $"ANIMATOR: {animName}\n";

            if (animator.m_Controller.TryGet(out var rac))
            {
                AssignController(rac, ref controller, ref overrideController);
            }
            else
            {
                var resolution = ResolveAnimatorFromLoadedFiles(assetsManager, animator, animName, cancellationToken);
                if (resolution.Controller != null || resolution.OverrideController != null)
                {
                    controller = resolution.Controller;
                    overrideController = resolution.OverrideController;
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return BuildFallbackAnimatorReport(
                        animator,
                        header,
                        animName,
                        resolution.Avatar,
                        resolution.CandidateClips,
                        cancellationToken);
                }
            }
        }
        else if (asset is AnimatorController ac)
        {
            controller = ac;
        }
        else if (asset is AnimatorOverrideController aoc)
        {
            overrideController = aoc;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(header))
        {
            sb.AppendLine(header);
        }

        if (controller != null)
        {
            AppendAnimatorControllerDetails(sb, controller, cancellationToken);
        }
        else if (overrideController != null)
        {
            AppendAnimatorOverrideControllerDetails(sb, overrideController, cancellationToken);
        }

        return sb.ToString();
    }

    internal static UnityObject[] SnapshotFileObjects(SerializedFile file)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                lock (file)
                {
                    return file.Objects.ToArray();
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (ArgumentException)
            {
            }
        }

        lock (file)
        {
            var list = file.Objects;
            int count = list.Count;
            var snapshot = new UnityObject[count];
            for (int i = 0; i < count; i++)
            {
                try
                {
                    snapshot[i] = list[i];
                }
                catch (ArgumentOutOfRangeException)
                {
                    break;
                }
            }

            return snapshot;
        }
    }

    internal static async Task OpenAnimatorGraphDialogAsync(
        AssetItem? candidate,
        Func<bool> isClosing,
        AnimatorToolsHostCallbacks host,
        IDialogService dialogService,
        Action<string> statusUpdate,
        Action<string> logError,
        Func<AssetReferenceItem, Task> navigateToReferenceAsync,
        Action<AnimatorGraphViewModel> showDialog)
    {
        if (isClosing())
        {
            return;
        }

        var validation = ValidateAnimatorGraphSelection(candidate);
        if (!validation.IsValid || validation.SelectedItem == null)
        {
            await dialogService.ShowMessageAsync(
                "Animator Graph",
                validation.ErrorMessage ?? "Select an AnimatorController, AnimatorOverrideController, or Animator asset first.");
            return;
        }

        var selectedItem = validation.SelectedItem;
        statusUpdate($"Building Animator Graph for {selectedItem.Name}...");
        AnimatorGraphDocument? document;
        try
        {
            document = await Task.Run(() => BuildAnimatorGraphDocument(selectedItem, host));
        }
        catch (Exception ex)
        {
            logError($"Failed to build Animator Graph for {selectedItem.Name}: {ex}");
            statusUpdate($"Animator Graph error: {ex.Message}");
            await dialogService.ShowErrorAsync("Animator Graph Error", ex.Message);
            return;
        }

        if (isClosing())
        {
            return;
        }

        if (document == null)
        {
            await dialogService.ShowMessageAsync(
                "Animator Graph",
                $"Unable to materialize asset '{selectedItem.Name}' from its source file.");
            return;
        }

        var vm = new AnimatorGraphViewModel(document)
        {
            NavigateToClipAsync = clipRef =>
            {
                if (clipRef == null || !clipRef.CanNavigate || isClosing())
                {
                    return Task.CompletedTask;
                }

                return navigateToReferenceAsync(CreateClipNavigationTarget(clipRef));
            }
        };
        showDialog(vm);
        statusUpdate($"Opened Animator Graph: {document.ControllerName} ({document.Layers.Count} layer(s)).");
    }

    internal static async Task ExportSelectedAnimationClipMetadataAsync(
        IEnumerable<AssetItem> selectedAssets,
        AssetItem? fallback,
        string? exportFolderPath,
        Func<bool> isClosing,
        AnimatorToolsHostCallbacks host,
        IDialogService dialogService,
        Func<string, Task<string?>> pickExportFolderAsync,
        Action<string> saveExportFolder,
        Action<string> statusUpdate,
        Action<string> logError)
    {
        if (isClosing())
        {
            return;
        }

        var selectedClips = SelectAnimationClipItems(selectedAssets, fallback);
        if (selectedClips.Count == 0)
        {
            await dialogService.ShowMessageAsync(
                "Export AnimationClip Metadata",
                "Select one or more AnimationClip assets in the Asset List first.");
            return;
        }

        if (selectedClips.Count == 1)
        {
            await ExportSingleAnimationClipMetadataWorkflowAsync(
                selectedClips[0], exportFolderPath, isClosing, host, dialogService, saveExportFolder, statusUpdate, logError);
            return;
        }

        await ExportBatchAnimationClipMetadataWorkflowAsync(
            selectedClips, isClosing, host, dialogService, pickExportFolderAsync, saveExportFolder, statusUpdate, logError);
    }

    internal static AnimatorGraphSelectionValidation ValidateAnimatorGraphSelection(AssetItem? selectedItem)
    {
        if (selectedItem == null)
        {
            return new AnimatorGraphSelectionValidation(
                false,
                null,
                "Select an AnimatorController, AnimatorOverrideController, or Animator asset first.");
        }

        if (selectedItem.Type != ClassIDType.AnimatorController
            && selectedItem.Type != ClassIDType.AnimatorOverrideController
            && selectedItem.Type != ClassIDType.Animator)
        {
            return new AnimatorGraphSelectionValidation(
                false,
                selectedItem,
                $"Selected asset '{selectedItem.Name}' ({selectedItem.DisplayType}) is not an AnimatorController, AnimatorOverrideController, or Animator.");
        }

        return new AnimatorGraphSelectionValidation(true, selectedItem, null);
    }

    internal static AnimatorGraphDocument? BuildAnimatorGraphDocument(
        AssetItem selectedItem,
        AnimatorToolsHostCallbacks host)
    {
        var resolvedObject = ResolveAssetItemObjectForAnimatorTools(selectedItem, host);
        if (resolvedObject == null)
        {
            return null;
        }

        return AnimatorGraphService.BuildDocument(
            resolvedObject,
            controllerResolver: pptr => ResolveRuntimeAnimatorControllerAcrossProject(pptr, host),
            clipResolver: pptr => ResolveAnimationClipAcrossProject(pptr, host));
    }

    internal static AssetReferenceItem CreateClipNavigationTarget(AnimatorGraphClipRef clipRef)
    {
        return new AssetReferenceItem
        {
            AssetUniqueId = clipRef.UniqueId,
            Name = clipRef.Name,
            AssetType = ClassIDType.AnimationClip,
            TypeName = nameof(ClassIDType.AnimationClip),
            Relation = "Animator Clip",
            PathId = clipRef.PathId,
            SerializedFileName = clipRef.SourceFile,
            Direction = AssetReferenceDirection.References
        };
    }

    internal static List<AssetItem> SelectAnimationClipItems(
        IEnumerable<AssetItem> selectedAssets,
        AssetItem? fallback)
    {
        var selectedClips = selectedAssets
            .Where(static item => item.Type == ClassIDType.AnimationClip)
            .ToList();

        if (selectedClips.Count == 0 && fallback != null && fallback.Type == ClassIDType.AnimationClip)
        {
            selectedClips.Add(fallback);
        }

        return selectedClips;
    }

    internal static SaveFilePickerRequest CreateAnimationClipMetadataSaveRequest(
        AssetItem clipItem,
        string? exportFolderPath)
    {
        var stem = AnimationClipMetadataService.SanitizeFileStem(clipItem.Name);
        return new SaveFilePickerRequest(
            title: "Export AnimationClip Metadata JSON",
            suggestedFileName: $"{stem}.anim.json",
            defaultExtension: "json",
            suggestedStartDirectory: exportFolderPath,
            fileTypeFilters:
            [
                new FileTypeFilterSpec("JSON Metadata Sidecar (.json)", "*.json")
            ]);
    }

    internal static void ExportSingleAnimationClipMetadata(
        AssetItem clipItem,
        string savePath,
        AnimatorToolsHostCallbacks host)
    {
        if (ResolveAssetItemObjectForAnimatorTools(clipItem, host) is not AnimationClip clipObj)
        {
            throw new InvalidOperationException($"Could not materialize AnimationClip '{clipItem.Name}'.");
        }

        var bonePathHash = BuildBonePathLookupSafe(host);
        var doc = AnimationClipMetadataService.ExtractMetadata(clipObj, bonePathHash);
        AnimationClipMetadataService.ExportToJsonFile(doc, savePath);
    }

    internal static AnimationClipMetadataBatchExportResult ExportBatchAnimationClipMetadata(
        List<AssetItem> clipItems,
        string outputFolder,
        AnimatorToolsHostCallbacks host)
    {
        if (host.AssetsManager.LazyLoading)
        {
            host.EnsureLazyAssetsLoadedForExport(clipItems);
        }

        var clips = new List<AnimationClip>(clipItems.Count);
        foreach (var item in clipItems)
        {
            if (ResolveAssetItemObjectForAnimatorTools(item, host) is AnimationClip clipObj)
            {
                clips.Add(clipObj);
            }
        }

        var bonePathHash = BuildBonePathLookupSafe(host);
        return AnimationClipMetadataService.ExportBatchMetadataJson(
            clips,
            outputFolder,
            bonePathHash,
            CancellationToken.None);
    }

    internal static UnityObject? ResolveAssetItemObjectForAnimatorTools(
        AssetItem item,
        AnimatorToolsHostCallbacks host)
    {
        if (item.Asset != null)
        {
            return item.Asset;
        }

        if (item.Handle == null)
        {
            return null;
        }

        if (item.Handle.RealObject != null)
        {
            return item.Handle.RealObject;
        }

        if (host.AssetsManager.LazyLoading)
        {
            host.EnsureLazyAssetReadyForPreview(item);
            if (item.Asset != null)
            {
                return item.Asset;
            }
        }

        return host.AssetsManager.ResolveHandle(item.Handle);
    }

    internal static RuntimeAnimatorController? ResolveRuntimeAnimatorControllerAcrossProject(
        PPtr<RuntimeAnimatorController> pptr,
        AnimatorToolsHostCallbacks host)
    {
        if (pptr == null || pptr.IsNull)
        {
            return null;
        }

        long pathId = pptr.m_PathID;
        var loadedFiles = host.GetLoadedFilesSnapshot();
        for (int f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file != null && file.TryGetObject(pathId, out var obj) && obj is RuntimeAnimatorController rac)
            {
                return rac;
            }
        }

        var arena = host.AssetsManager.ProjectIndex.Arena;
        int count = arena.Count;
        for (int i = 0; i < count; i++)
        {
            if (arena.GetPathId(i) != pathId)
            {
                continue;
            }

            var type = arena.GetType(i);
            if (type != ClassIDType.AnimatorController && type != ClassIDType.AnimatorOverrideController)
            {
                continue;
            }

            var handle = host.AssetsManager.ProjectIndex.MaterializeHandle(i);
            var resolved = host.ResolveSemanticRelationHandleForPreview(handle) ?? host.AssetsManager.ResolveHandle(handle);
            if (resolved is RuntimeAnimatorController racFromIndex)
            {
                return racFromIndex;
            }
        }

        return null;
    }

    internal static AnimationClip? ResolveAnimationClipAcrossProject(
        PPtr<AnimationClip> pptr,
        AnimatorToolsHostCallbacks host)
    {
        if (pptr == null || pptr.IsNull)
        {
            return null;
        }

        long pathId = pptr.m_PathID;
        var loadedFiles = host.GetLoadedFilesSnapshot();
        for (int f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file != null && file.TryGetObject(pathId, out var obj) && obj is AnimationClip clip)
            {
                return clip;
            }
        }

        var arena = host.AssetsManager.ProjectIndex.Arena;
        int count = arena.Count;
        for (int i = 0; i < count; i++)
        {
            if (arena.GetPathId(i) != pathId || arena.GetType(i) != ClassIDType.AnimationClip)
            {
                continue;
            }

            var handle = host.AssetsManager.ProjectIndex.MaterializeHandle(i);
            var resolved = host.ResolveSemanticRelationHandleForPreview(handle) ?? host.AssetsManager.ResolveHandle(handle);
            if (resolved is AnimationClip clipFromIndex)
            {
                return clipFromIndex;
            }
        }

        return null;
    }

    internal static IReadOnlyDictionary<uint, string>? BuildBonePathLookupSafe(AnimatorToolsHostCallbacks host)
    {
        try
        {
            var files = host.GetLoadedFilesSnapshot();
            if (files.Count == 0)
            {
                return null;
            }

            return AssetExportHelper.BuildBonePathHash(files);
        }
        catch
        {
            return null;
        }
    }

    internal static void Start2DAnimationLoad<TBitmap>(
        AnimationClip clip,
        Action<AnimationClip> ensureDependenciesLoaded,
        Func<MemoryStream, TBitmap> createBitmap,
        Action<TBitmap> disposeBitmap,
        Func<bool> isCurrent,
        Action<Action> dispatchToUi,
        Action<Prepared2DAnimationResult<TBitmap>> applyPreparedOnUi,
        Action<string> statusUpdate,
        Action<string> logWarning,
        Action<string> logError,
        CancellationToken cancellationToken)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var prepared = Prepare2DAnimationClip(
                    clip,
                    ensureDependenciesLoaded,
                    createBitmap,
                    disposeBitmap,
                    logWarning,
                    cancellationToken);

                int ownershipClaimed = 0;
                CancellationTokenRegistration cancelRegistration = default;

                void DisposePreparedBitmapsOnce()
                {
                    if (Interlocked.Exchange(ref ownershipClaimed, 1) != 0)
                    {
                        return;
                    }

                    cancelRegistration.Dispose();
                    foreach (var bmp in prepared.Bitmaps.Values.Distinct())
                    {
                        try
                        {
                            disposeBitmap(bmp);
                        }
                        catch
                        {
                        }
                    }
                }

                if (prepared.Success && prepared.Bitmaps.Count > 0)
                {
                    if (cancellationToken.IsCancellationRequested || !isCurrent())
                    {
                        DisposePreparedBitmapsOnce();
                        return;
                    }

                    cancelRegistration = cancellationToken.Register(DisposePreparedBitmapsOnce);
                }

                try
                {
                    dispatchToUi(() =>
                    {
                        if (!prepared.Success)
                        {
                            cancelRegistration.Dispose();
                            if (isCurrent() && !cancellationToken.IsCancellationRequested)
                            {
                                statusUpdate(prepared.FailureStatus ?? "AnimationClip: 2D preview unavailable.");
                            }
                            return;
                        }

                        if (!isCurrent() || cancellationToken.IsCancellationRequested)
                        {
                            DisposePreparedBitmapsOnce();
                            return;
                        }

                        if (Interlocked.CompareExchange(ref ownershipClaimed, 1, 0) != 0)
                        {
                            cancelRegistration.Dispose();
                            return;
                        }

                        cancelRegistration.Dispose();
                        applyPreparedOnUi(prepared);
                    });
                }
                catch
                {
                    DisposePreparedBitmapsOnce();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"2D animation preview failed for {clip.m_Name}: {ex}");
                dispatchToUi(() =>
                {
                    if (isCurrent())
                    {
                        statusUpdate($"AnimationClip preview error: {ex.Message}");
                    }
                });
            }
        }, cancellationToken);
    }

    internal static Prepared2DAnimationResult<TBitmap> Prepare2DAnimationClip<TBitmap>(
        AnimationClip clip,
        Action<AnimationClip> ensureDependenciesLoaded,
        Func<MemoryStream, TBitmap> createBitmap,
        Action<TBitmap> disposeBitmap,
        Action<string> logWarning,
        CancellationToken cancellationToken)
    {
        Dictionary<UnityObject, TBitmap>? decodedBitmaps = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ensureDependenciesLoaded(clip);
            cancellationToken.ThrowIfCancellationRequested();

            var pptrCurve = clip.m_PPtrCurves?.FirstOrDefault(static c => c.curve != null && c.curve.Length > 0);
            if (pptrCurve?.curve is not { Length: > 0 } curve)
            {
                return CreateFailed2DResult<TBitmap>("AnimationClip: No keyframes found in 2D animation curves.");
            }

            var frames = Extract2DKeyframes(curve, cancellationToken);
            if (frames.Count == 0)
            {
                return CreateFailed2DResult<TBitmap>("AnimationClip: No Sprites or Textures could be loaded for 2D animation.");
            }

            var orderedFrames = frames.OrderBy(static f => f.time).ToList();
            var duration = orderedFrames[^1].time;
            if (duration <= 0)
            {
                duration = 1.0f;
            }

            decodedBitmaps = new Dictionary<UnityObject, TBitmap>();
            Populate2DFrameBitmaps(orderedFrames, decodedBitmaps, createBitmap, logWarning, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var finalBitmaps = decodedBitmaps;
            decodedBitmaps = null;
            if (finalBitmaps.Count == 0)
            {
                return CreateFailed2DResult<TBitmap>("AnimationClip: Failed to decode any sprite/texture frames for preview.");
            }

            var sampleRate = clip.m_SampleRate > 0 ? clip.m_SampleRate : 30.0;
            return new Prepared2DAnimationResult<TBitmap>(
                Success: true,
                FailureStatus: null,
                OrderedFrames: orderedFrames,
                Duration: duration,
                SampleRate: sampleRate,
                Bitmaps: finalBitmaps);
        }
        finally
        {
            if (decodedBitmaps != null)
            {
                foreach (var bmp in decodedBitmaps.Values.Distinct())
                {
                    disposeBitmap(bmp);
                }
            }
        }
    }

    internal void Activate2DAnimationSession(
        AnimationClip clip,
        PreviewSessionViewModel previewSession,
        AssetItem? selectedAsset,
        MeshPreviewViewModel meshPreview,
        List<(float time, UnityObject asset)> orderedFrames,
        float duration,
        double sampleRate)
    {
        _2dAnimFrames = orderedFrames;
        _2dAnimKeyframeTimes = orderedFrames.Select(static f => (double)f.time).ToArray();
        _2dAnimDuration = duration;
        _is2dAnimationPreviewActive = true;
        _2dAnimPaused = false;
        _2dAnimCurrentFrameIndex = 0;
        _2dAnimPreviewFill = TwoDAnimationDefaultPreviewFill;

        _2dAnimClock.Configure(
            totalFrames: _2dAnimFrames.Count,
            fps: sampleRate,
            durationSeconds: _2dAnimDuration,
            isLooping: meshPreview.IsLooping,
            playbackSpeed: meshPreview.PlaybackSpeed);
        _2dAnimClock.Play();

        previewSession.ActivateSurface(PreviewSurfaceKind.Animation2D, selectedAsset, isLoading: false);
        meshPreview.SetAnimationState(
            isLoaded: true,
            clipName: clip.m_Name ?? string.Empty,
            durationSeconds: _2dAnimDuration,
            currentTimeSeconds: 0.0,
            isPlaying: true,
            totalFrames: _2dAnimFrames.Count,
            sampleRate: sampleRate);
    }

    internal TwoDAnimationTickResult Advance2DAnimationTick(
        Func<UnityObject, bool> hasFrameBitmap,
        MeshPreviewViewModel meshPreview)
    {
        if (_2dAnimFrames.Count == 0)
        {
            return new TwoDAnimationTickResult(HasFrames: false, IsPaused: false, FrameUpdate: null, CompletedNow: false);
        }

        if (_2dAnimPaused)
        {
            return new TwoDAnimationTickResult(HasFrames: true, IsPaused: true, FrameUpdate: null, CompletedNow: false);
        }

        var snapshot = _2dAnimClock.Advance();
        var frameUpdate = Resolve2DAnimationFrame(snapshot.CurrentTimeSeconds, forceUpdate: false, hasFrameBitmap);
        bool completedNow = snapshot.IsCompleted && !snapshot.IsPlaying;
        if (completedNow)
        {
            _2dAnimPaused = true;
            meshPreview.Pause();
        }

        return new TwoDAnimationTickResult(HasFrames: true, IsPaused: false, FrameUpdate: frameUpdate, CompletedNow: completedNow);
    }

    internal TwoDAnimationFrameSelection? Resolve2DAnimationFrame(
        double loopTimeSeconds,
        bool forceUpdate,
        Func<UnityObject, bool> hasFrameBitmap)
    {
        if (_2dAnimFrames.Count == 0)
        {
            return null;
        }

        var frameIndex = FrameTimelineClock.FindKeyframeIndex(_2dAnimKeyframeTimes, loopTimeSeconds);
        if (!forceUpdate && frameIndex == _2dAnimCurrentFrameIndex)
        {
            return null;
        }

        var frame = _2dAnimFrames[frameIndex];
        if (!hasFrameBitmap(frame.asset))
        {
            return null;
        }

        _2dAnimCurrentFrameIndex = frameIndex;
        return new TwoDAnimationFrameSelection(frameIndex, frame.asset, _2dAnimFrames.Count, loopTimeSeconds);
    }

    internal bool Pause2DAnimation(MeshPreviewViewModel meshPreview)
    {
        if (!_is2dAnimationPreviewActive || _2dAnimPaused)
        {
            return false;
        }

        _2dAnimClock.Pause();
        _2dAnimPaused = true;
        meshPreview.Pause();
        return true;
    }

    internal TwoDAnimationPlayAction TryPlay2DAnimation(MeshPreviewViewModel meshPreview)
    {
        if (!_is2dAnimationPreviewActive || !_2dAnimPaused)
        {
            return TwoDAnimationPlayAction.None;
        }

        if (!meshPreview.IsLooping && _2dAnimFrames.Count > 1 && _2dAnimCurrentFrameIndex >= _2dAnimFrames.Count - 1)
        {
            return TwoDAnimationPlayAction.Restart;
        }

        _2dAnimClock.Resume();
        _2dAnimPaused = false;
        meshPreview.Play();
        return TwoDAnimationPlayAction.Resume;
    }

    internal (bool Active, double CurrentTimeSeconds) Restart2DAnimation(MeshPreviewViewModel meshPreview)
    {
        if (!_is2dAnimationPreviewActive)
        {
            return (false, 0.0);
        }

        _2dAnimPaused = false;
        var snapshot = _2dAnimClock.Restart();
        meshPreview.Restart();
        return (true, snapshot.CurrentTimeSeconds);
    }

    internal (bool Valid, double TargetTimeSeconds) Seek2DAnimationFrame(int frameIndex)
    {
        if (!_is2dAnimationPreviewActive || _2dAnimFrames.Count == 0 || _2dAnimKeyframeTimes.Length == 0)
        {
            return (false, 0.0);
        }

        var clamped = Math.Clamp(frameIndex, 0, _2dAnimFrames.Count - 1);
        var targetTime = _2dAnimKeyframeTimes[clamped];
        _2dAnimClock.SeekTime(targetTime);
        return (true, targetTime);
    }

    internal (bool Valid, int NextFrame, int TotalFrames) ComputeStep2DAnimationTarget(int delta, bool isLooping)
    {
        if (!_is2dAnimationPreviewActive || _2dAnimFrames.Count == 0)
        {
            return (false, 0, 0);
        }

        var total = _2dAnimFrames.Count;
        int next = isLooping
            ? ((_2dAnimCurrentFrameIndex + delta) % total + total) % total
            : Math.Clamp(_2dAnimCurrentFrameIndex + delta, 0, total - 1);
        return (true, next, total);
    }

    internal void Set2DAnimationLooping(bool isLooping) => _2dAnimClock.SetLooping(isLooping);

    internal void Set2DAnimationPlaybackSpeed(double speed) => _2dAnimClock.SetPlaybackSpeed(speed);

    internal TwoDAnimationSize Compute2DAnimationImageSize(
        double hostWidth,
        double hostHeight,
        int pixelWidth,
        int pixelHeight)
    {
        var safePixelWidth = Math.Max(1, pixelWidth);
        var safePixelHeight = Math.Max(1, pixelHeight);
        if (hostWidth <= 1 || hostHeight <= 1)
        {
            return new TwoDAnimationSize(safePixelWidth, safePixelHeight);
        }

        var fitScale = Math.Min(hostWidth / safePixelWidth, hostHeight / safePixelHeight);
        var fill = Math.Clamp(_2dAnimPreviewFill, TwoDAnimationMinPreviewFill, TwoDAnimationMaxPreviewFill);
        var scale = Math.Max(0.01, fitScale * fill);
        return new TwoDAnimationSize(safePixelWidth * scale, safePixelHeight * scale);
    }

    internal bool TryZoom2DAnimation(double deltaY)
    {
        if (!_is2dAnimationPreviewActive)
        {
            return false;
        }

        _2dAnimPreviewFill *= deltaY > 0 ? TwoDAnimationZoomFactor : 1.0 / TwoDAnimationZoomFactor;
        _2dAnimPreviewFill = Math.Clamp(_2dAnimPreviewFill, TwoDAnimationMinPreviewFill, TwoDAnimationMaxPreviewFill);
        return true;
    }

    internal bool Reset2DAnimationSession()
    {
        var wasActive = _is2dAnimationPreviewActive;
        _is2dAnimationPreviewActive = false;
        _2dAnimPaused = false;
        _2dAnimClock.Reset();
        _2dAnimKeyframeTimes = Array.Empty<double>();
        _2dAnimCurrentFrameIndex = 0;
        _2dAnimFrames.Clear();
        _2dAnimPreviewFill = TwoDAnimationDefaultPreviewFill;
        return wasActive;
    }

    internal AnimationProgressBarState HideAnimationPlayback(MeshPreviewViewModel meshPreview)
    {
        _isAnimationDragging = false;
        meshPreview.SetAnimationState(isLoaded: false);
        return ComputeProgressBarState(0, 0);
    }

    internal AnimationProgressBarState ShowAnimationPlayback(
        MeshPreviewViewModel meshPreview,
        int totalFrames,
        float glAnimFps)
    {
        var effectiveSampleRate = !_is2dAnimationPreviewActive && glAnimFps > 0f
            ? glAnimFps
            : MeshPreviewViewModel.DefaultSampleRate;

        if (!meshPreview.IsAnimationLoaded || meshPreview.TotalFrames != totalFrames)
        {
            meshPreview.SetAnimationState(
                isLoaded: true,
                totalFrames: Math.Max(0, totalFrames),
                sampleRate: effectiveSampleRate,
                isPlaying: true);
        }
        else
        {
            meshPreview.SeekFrame(0, totalFrames);
            meshPreview.IsPlaying = true;
        }

        return ComputeProgressBarState(0, totalFrames);
    }

    internal AnimationProgressBarState UpdateAnimationPlaybackFrame(
        MeshPreviewViewModel meshPreview,
        PreviewSessionViewModel previewSession,
        int currentFrame,
        int totalFrames,
        double? exactTimeSeconds,
        bool isMaterialShaderPreview,
        int glAnimTotalFrames,
        float glAnimFps)
    {
        if (_isAnimationDragging)
        {
            return new AnimationProgressBarState(false, 1, false, 0);
        }

        if (exactTimeSeconds.HasValue)
        {
            meshPreview.SyncFromTimeline(currentFrame, totalFrames, exactTimeSeconds.Value);
        }
        else
        {
            meshPreview.SeekFrame(currentFrame, totalFrames);
        }

        if (isMaterialShaderPreview && glAnimTotalFrames == totalFrames)
        {
            previewSession.ShaderPreview.UpdateTime(currentFrame, glAnimFps);
        }

        return ComputeProgressBarState(currentFrame, totalFrames);
    }

    internal AnimationProgressBarState ComputeProgressBarState(int currentFrame, int totalFrames)
    {
        if (_isAnimationDragging)
        {
            return new AnimationProgressBarState(false, 1, false, 0);
        }

        var maxFrame = Math.Max(0, totalFrames - 1);
        return new AnimationProgressBarState(
            ShouldSync: true,
            Maximum: Math.Max(1, maxFrame),
            IsEnabled: maxFrame > 0,
            Value: maxFrame > 0 ? Math.Clamp(currentFrame, 0, maxFrame) : 0);
    }

    internal void BeginAnimationDrag() => _isAnimationDragging = true;

    internal int? CompleteAnimationDrag(double sliderValue, bool isAnimationLoaded)
    {
        _isAnimationDragging = false;
        return isAnimationLoaded ? Math.Max(0, (int)Math.Round(sliderValue)) : null;
    }

    internal void SeekActiveAnimationFrame(
        int frame,
        Action<double> render2DFrame,
        Action<int, int> syncProgress,
        bool glVisible,
        int glTotalFrames,
        Action<int> seekGl)
    {
        if (_is2dAnimationPreviewActive)
        {
            var (valid, targetTime) = Seek2DAnimationFrame(frame);
            if (valid)
            {
                render2DFrame(targetTime);
            }

            syncProgress(frame, _2dAnimFrames.Count);
            return;
        }

        if (glVisible && glTotalFrames > 0)
        {
            seekGl(frame);
            syncProgress(frame, glTotalFrames);
        }
    }

    internal void ExecuteToggleAnimationPlayPause(
        MeshPreviewViewModel meshPreview,
        Action start2DTimer,
        Action stop2DTimer,
        Action<double> render2DFrame,
        bool glVisible,
        bool glIsPlaying,
        Action pauseGl,
        Action playGl)
    {
        if (_is2dAnimationPreviewActive)
        {
            if (_2dAnimPaused)
            {
                var action = TryPlay2DAnimation(meshPreview);
                if (action == TwoDAnimationPlayAction.Restart)
                {
                    var (active, currentTime) = Restart2DAnimation(meshPreview);
                    if (active)
                    {
                        render2DFrame(currentTime);
                        start2DTimer();
                    }
                }
                else if (action == TwoDAnimationPlayAction.Resume)
                {
                    start2DTimer();
                }
            }
            else if (Pause2DAnimation(meshPreview))
            {
                stop2DTimer();
            }

            return;
        }

        if (!glVisible)
        {
            return;
        }

        if (glIsPlaying)
        {
            pauseGl();
            meshPreview.IsPlaying = false;
        }
        else
        {
            playGl();
            meshPreview.IsPlaying = true;
        }
    }

    internal void ExecuteStopAnimation(
        MeshPreviewViewModel meshPreview,
        Action stop2DTimer,
        Action<double> render2DFrame,
        Action<int, int> syncProgress,
        bool glVisible,
        int glTotalFrames,
        Action pauseGl,
        Action<int> seekGl)
    {
        _isAnimationDragging = false;
        if (_is2dAnimationPreviewActive)
        {
            if (Pause2DAnimation(meshPreview))
            {
                stop2DTimer();
            }

            var (valid, targetTime) = Seek2DAnimationFrame(0);
            if (valid)
            {
                render2DFrame(targetTime);
            }

            syncProgress(0, _2dAnimFrames.Count);
            return;
        }

        if (!glVisible)
        {
            return;
        }

        pauseGl();
        if (glTotalFrames > 0)
        {
            seekGl(0);
        }

        meshPreview.IsPlaying = false;
        syncProgress(0, glTotalFrames);
    }

    internal void ExecuteRestartAnimation(
        MeshPreviewViewModel meshPreview,
        Action start2DTimer,
        Action<double> render2DFrame,
        Action<int, int> syncProgress,
        bool glVisible,
        int glTotalFrames,
        Action restartGl)
    {
        _isAnimationDragging = false;
        if (_is2dAnimationPreviewActive)
        {
            var (active, currentTime) = Restart2DAnimation(meshPreview);
            if (active)
            {
                render2DFrame(currentTime);
                start2DTimer();
            }

            syncProgress(0, _2dAnimFrames.Count);
            return;
        }

        if (!glVisible)
        {
            return;
        }

        restartGl();
        meshPreview.IsPlaying = true;
        syncProgress(0, glTotalFrames);
    }

    internal void ExecuteStepAnimationFrame(
        int delta,
        MeshPreviewViewModel meshPreview,
        Action stop2DTimer,
        Action<double> render2DFrame,
        Action<int, int> syncProgress,
        bool glVisible,
        int glTotalFrames,
        Action<int> stepGl,
        Func<int> getGlCurrentFrame)
    {
        _isAnimationDragging = false;
        if (_is2dAnimationPreviewActive)
        {
            var (valid, next, total) = ComputeStep2DAnimationTarget(delta, meshPreview.IsLooping);
            if (!valid)
            {
                return;
            }

            if (Pause2DAnimation(meshPreview))
            {
                stop2DTimer();
            }

            var (seekValid, targetTime) = Seek2DAnimationFrame(next);
            if (seekValid)
            {
                render2DFrame(targetTime);
            }

            syncProgress(next, total);
            return;
        }

        if (!glVisible || glTotalFrames <= 0)
        {
            return;
        }

        stepGl(delta);
        meshPreview.IsPlaying = false;
        syncProgress(getGlCurrentFrame(), glTotalFrames);
    }

    internal void SyncActiveAnimationLoopAndSpeed(
        MeshPreviewViewModel meshPreview,
        Action<bool, double>? applyGlLoopAndSpeed)
    {
        var isLooping = meshPreview.IsLooping;
        var speed = meshPreview.PlaybackSpeed;
        applyGlLoopAndSpeed?.Invoke(isLooping, speed);
        if (_is2dAnimationPreviewActive)
        {
            Set2DAnimationLooping(isLooping);
            Set2DAnimationPlaybackSpeed(speed);
        }
    }

    internal int? EvaluateProgressBarValueChanged(double sliderValue, MeshPreviewViewModel meshPreview)
    {
        if (_isUpdatingAnimationProgress || !meshPreview.IsAnimationLoaded)
        {
            return null;
        }

        var targetFrame = Math.Max(0, (int)Math.Round(sliderValue));
        if (_isAnimationDragging)
        {
            meshPreview.SeekFrame(targetFrame, meshPreview.TotalFrames);
            return null;
        }

        return targetFrame;
    }

    private static async Task ExportSingleAnimationClipMetadataWorkflowAsync(
        AssetItem clipItem,
        string? exportFolderPath,
        Func<bool> isClosing,
        AnimatorToolsHostCallbacks host,
        IDialogService dialogService,
        Action<string> saveExportFolder,
        Action<string> statusUpdate,
        Action<string> logError)
    {
        var savePath = await dialogService.PickSaveFileAsync(
            CreateAnimationClipMetadataSaveRequest(clipItem, exportFolderPath));
        if (string.IsNullOrWhiteSpace(savePath) || isClosing())
        {
            return;
        }

        var parentDir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            saveExportFolder(parentDir);
        }

        statusUpdate($"Exporting AnimationClip metadata for {clipItem.Name}...");
        try
        {
            await Task.Run(() => ExportSingleAnimationClipMetadata(clipItem, savePath, host));
            statusUpdate($"Exported AnimationClip metadata JSON: {savePath}");
        }
        catch (Exception ex)
        {
            logError($"Failed to export AnimationClip metadata for {clipItem.Name}: {ex}");
            statusUpdate($"AnimationClip metadata export failed: {ex.Message}");
            await dialogService.ShowErrorAsync("AnimationClip Metadata Export Error", ex.Message);
        }
    }

    private static async Task ExportBatchAnimationClipMetadataWorkflowAsync(
        List<AssetItem> clipItems,
        Func<bool> isClosing,
        AnimatorToolsHostCallbacks host,
        IDialogService dialogService,
        Func<string, Task<string?>> pickExportFolderAsync,
        Action<string> saveExportFolder,
        Action<string> statusUpdate,
        Action<string> logError)
    {
        var outputFolder = await pickExportFolderAsync("Export AnimationClip Metadata JSON Folder");
        if (string.IsNullOrWhiteSpace(outputFolder) || isClosing())
        {
            return;
        }

        saveExportFolder(outputFolder);
        statusUpdate($"Exporting metadata JSON for {clipItems.Count:N0} AnimationClip(s)...");
        try
        {
            var result = await Task.Run(() => ExportBatchAnimationClipMetadata(clipItems, outputFolder, host));
            var errorSuffix = result.Errors.Count > 0 ? $" ({result.Errors.Count} error(s))" : string.Empty;
            statusUpdate($"Exported {result.ExportedCount:N0} AnimationClip metadata JSON sidecar(s) to {result.OutputDirectory}{errorSuffix}");
        }
        catch (Exception ex)
        {
            logError($"Batch AnimationClip metadata export failed: {ex}");
            statusUpdate($"Batch AnimationClip metadata export failed: {ex.Message}");
            await dialogService.ShowErrorAsync("AnimationClip Metadata Export Error", ex.Message);
        }
    }

    private readonly record struct AnimatorLoadedFilesResolution(
        AnimatorController? Controller,
        AnimatorOverrideController? OverrideController,
        Avatar? Avatar,
        List<AnimationClip>? CandidateClips);

    private static void AssignController(
        RuntimeAnimatorController rac,
        ref AnimatorController? controller,
        ref AnimatorOverrideController? overrideController)
    {
        if (rac is AnimatorController ac)
        {
            controller = ac;
        }
        else if (rac is AnimatorOverrideController aoc)
        {
            overrideController = aoc;
        }
    }

    private static AnimatorLoadedFilesResolution ResolveAnimatorFromLoadedFiles(
        AssetsManager assetsManager,
        Animator animator,
        string animName,
        CancellationToken cancellationToken)
    {
        bool hasDirectAvatar = animator.m_Avatar.TryGet(out var directAvatar);
        Avatar? resolvedAvatar = hasDirectAvatar ? directAvatar : null;
        long controllerPathId = animator.m_Controller.m_PathID;
        long avatarPathId = animator.m_Avatar.m_PathID;

        RuntimeAnimatorController? controllerByPathId = null;
        AnimatorController? matchingNameController = null;
        Avatar? avatarByPathId = null;
        List<AnimationClip>? candidateClips = null;

        List<SerializedFile> filesSnapshot;
        lock (assetsManager.loadLock)
        {
            filesSnapshot = assetsManager.assetsFileList.ToList();
        }

        if (controllerPathId != 0)
        {
            for (int f = 0; f < filesSnapshot.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = filesSnapshot[f];
                if (file == null)
                {
                    continue;
                }

                if (file.TryGetObjectClassId(controllerPathId, out int controllerClassId)
                    && ClassIDTypeHelper.FromClassId(controllerClassId) is ClassIDType.AnimatorController or ClassIDType.AnimatorOverrideController
                    && file.TryGetObject(controllerPathId, out var existingController)
                    && existingController is RuntimeAnimatorController globalController)
                {
                    controllerByPathId = globalController;
                    break;
                }
            }
        }

        if (controllerByPathId == null && !hasDirectAvatar && avatarPathId != 0)
        {
            for (int f = 0; f < filesSnapshot.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = filesSnapshot[f];
                if (file == null)
                {
                    continue;
                }

                if (file.TryGetObjectClassId(avatarPathId, out int avatarClassId)
                    && ClassIDTypeHelper.FromClassId(avatarClassId) == ClassIDType.Avatar
                    && file.TryGetObject(avatarPathId, out var existingAvatar)
                    && existingAvatar is Avatar avCandidate)
                {
                    avatarByPathId = avCandidate;
                    break;
                }
            }
        }

        if (controllerByPathId == null)
        {
            foreach (var file in filesSnapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file == null || file.Objects.Count == 0)
                {
                    continue;
                }

                var objectsSnapshot = SnapshotFileObjects(file);
                for (int i = 0; i < objectsSnapshot.Length; i++)
                {
                    var obj = objectsSnapshot[i];
                    if (obj == null)
                    {
                        continue;
                    }

                    if (matchingNameController == null
                        && obj is AnimatorController acCandidate
                        && !string.IsNullOrEmpty(acCandidate.m_Name)
                        && (acCandidate.m_Name.Contains(animName, StringComparison.OrdinalIgnoreCase)
                            || animName.Contains(acCandidate.m_Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchingNameController = acCandidate;
                        candidateClips = null;
                        break;
                    }

                    if (matchingNameController == null && obj is AnimationClip clipCandidate)
                    {
                        candidateClips ??= new List<AnimationClip>();
                        candidateClips.Add(clipCandidate);
                    }
                }
            }
        }

        if (controllerByPathId is AnimatorController acById)
        {
            return new AnimatorLoadedFilesResolution(acById, null, resolvedAvatar, null);
        }

        if (controllerByPathId is AnimatorOverrideController aocById)
        {
            return new AnimatorLoadedFilesResolution(null, aocById, resolvedAvatar, null);
        }

        if (matchingNameController != null)
        {
            return new AnimatorLoadedFilesResolution(matchingNameController, null, resolvedAvatar, null);
        }

        return new AnimatorLoadedFilesResolution(null, null, resolvedAvatar ?? avatarByPathId, candidateClips);
    }

    private static string BuildFallbackAnimatorReport(
        Animator animator,
        string header,
        string animName,
        Avatar? avatar,
        List<AnimationClip>? candidateClips,
        CancellationToken cancellationToken)
    {
        var fallbackSb = new StringBuilder();
        fallbackSb.AppendLine(header);
        fallbackSb.AppendLine("=========================================");
        fallbackSb.AppendLine("ANIMATOR COMPONENT (No Controller Referenced)");
        fallbackSb.AppendLine("=========================================");
        fallbackSb.AppendLine();
        fallbackSb.AppendLine("Properties:");
        fallbackSb.AppendLine("  - Enabled: True");
        fallbackSb.AppendLine("  - Apply Root Motion: True");
        fallbackSb.AppendLine($"  - Has Transform Hierarchy: {animator.m_HasTransformHierarchy}");
        fallbackSb.AppendLine();

        AppendFallbackAvatarDetails(fallbackSb, avatar, cancellationToken);

        var siblingClips = RankLikelyAnimatorClips(animator, animName, avatar, candidateClips, cancellationToken);
        if (siblingClips.Count > 0)
        {
            AppendGeneratedAnimatorController(fallbackSb, animName, siblingClips);
        }
        else
        {
            fallbackSb.AppendLine("No matching sibling Animation Clips found in loaded files.");
            fallbackSb.AppendLine("Generated controller was not created because no likely clips were found.");
        }

        return fallbackSb.ToString();
    }

    private static void AppendFallbackAvatarDetails(
        StringBuilder fallbackSb,
        Avatar? avatar,
        CancellationToken cancellationToken)
    {
        if (avatar == null)
        {
            fallbackSb.AppendLine("Referenced Avatar: None or unresolved.");
            fallbackSb.AppendLine();
            return;
        }

        fallbackSb.AppendLine($"Referenced Avatar: {avatar.m_Name} (Size: {avatar.m_AvatarSize} bytes)");
        fallbackSb.AppendLine();
        if (avatar.m_Avatar?.m_AvatarSkeleton?.m_Node == null)
        {
            return;
        }

        fallbackSb.AppendLine("Avatar Skeleton Nodes:");
        var skeleton = avatar.m_Avatar.m_AvatarSkeleton;
        for (int i = 0; i < skeleton.m_Node.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = skeleton.m_Node[i];
            string name = "Unknown";
            if (skeleton.m_ID != null && i < skeleton.m_ID.Length)
            {
                name = avatar.FindBonePath(skeleton.m_ID[i]);
                if (string.IsNullOrEmpty(name))
                {
                    name = $"Hash_{skeleton.m_ID[i]}";
                }
            }

            fallbackSb.AppendLine($"  [{i}] Node: \"{name}\" (Parent ID: {node.m_ParentId}, Axes ID: {node.m_AxesId})");
        }

        fallbackSb.AppendLine();
    }

    private static void AppendAnimatorControllerDetails(
        StringBuilder sb,
        AnimatorController controller,
        CancellationToken cancellationToken)
    {
        sb.AppendLine("=========================================");
        sb.AppendLine($"ANIMATOR CONTROLLER: {controller.m_Name}");
        sb.AppendLine("=========================================");
        sb.AppendLine();

        var m_Controller = controller.m_Controller;
        if (m_Controller == null)
        {
            sb.AppendLine("Animator Controller state machine constant is empty.");
            return;
        }

        var tosLookup = BuildTosLookup(controller);
        sb.AppendLine($"Layers count: {m_Controller.m_LayerArray?.Length ?? 0}");
        sb.AppendLine();

        if (m_Controller.m_LayerArray == null)
        {
            return;
        }

        for (int layerIdx = 0; layerIdx < m_Controller.m_LayerArray.Length; layerIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendControllerLayerDetails(sb, controller, m_Controller, layerIdx, tosLookup, cancellationToken);
        }
    }

    private static Dictionary<uint, string>? BuildTosLookup(AnimatorController controller)
    {
        if (controller.m_TOS == null || controller.m_TOS.Length == 0)
        {
            return null;
        }

        var tosLookup = new Dictionary<uint, string>(controller.m_TOS.Length);
        foreach (var kv in controller.m_TOS)
        {
            tosLookup.TryAdd(kv.Key, kv.Value);
        }

        return tosLookup;
    }

    private static void AppendControllerLayerDetails(
        StringBuilder sb,
        AnimatorController controller,
        ControllerConstant m_Controller,
        int layerIdx,
        Dictionary<uint, string>? tosLookup,
        CancellationToken cancellationToken)
    {
        var layer = m_Controller.m_LayerArray[layerIdx];
        sb.AppendLine("-----------------------------------------");
        sb.AppendLine($"Layer {layerIdx}: State Machine Index: {layer.m_StateMachineIndex}");
        sb.AppendLine("-----------------------------------------");

        if (m_Controller.m_StateMachineArray == null || layer.m_StateMachineIndex >= m_Controller.m_StateMachineArray.Length)
        {
            sb.AppendLine("  (State machine not found or index out of range)");
            sb.AppendLine();
            return;
        }

        var sm = m_Controller.m_StateMachineArray[layer.m_StateMachineIndex];
        string defaultStateName = "None";
        if (sm.m_StateConstantArray != null && sm.m_DefaultState < sm.m_StateConstantArray.Length)
        {
            defaultStateName = GetNameFromTOS(tosLookup, sm.m_StateConstantArray[sm.m_DefaultState].m_NameID);
        }

        sb.AppendLine($"Default State: {defaultStateName}");
        sb.AppendLine();

        if (sm.m_StateConstantArray == null || sm.m_StateConstantArray.Length == 0)
        {
            sb.AppendLine("  (No states found in this layer)");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("States & Transitions:");
        var states = sm.m_StateConstantArray;
        for (int stateIdx = 0; stateIdx < states.Length; stateIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendStateDetails(sb, controller, sm, states[stateIdx], stateIdx, tosLookup);
        }

        sb.AppendLine();
    }

    private static void AppendStateDetails(
        StringBuilder sb,
        AnimatorController controller,
        StateMachineConstant sm,
        StateConstant state,
        int stateIdx,
        Dictionary<uint, string>? tosLookup)
    {
        var stateName = GetNameFromTOS(tosLookup, state.m_NameID);
        var clips = CollectStateClipNames(controller, state);
        string clipInfo = clips.Count > 0 ? string.Join(", ", clips) : "None";
        string prefix = stateIdx == sm.m_DefaultState ? "▶ [DEFAULT] " : "  * ";
        sb.AppendLine($"{prefix}{stateName} (Motion: {clipInfo})");

        if (state.m_TransitionConstantArray != null && state.m_TransitionConstantArray.Length > 0)
        {
            AppendStateTransitions(sb, sm, state.m_TransitionConstantArray, tosLookup);
        }

        sb.AppendLine();
    }

    private static List<string> CollectStateClipNames(AnimatorController controller, StateConstant state)
    {
        var clips = new List<string>();
        if (state.m_BlendTreeConstantArray == null)
        {
            return clips;
        }

        foreach (var bt in state.m_BlendTreeConstantArray)
        {
            if (bt.m_NodeArray == null)
            {
                continue;
            }

            foreach (var node in bt.m_NodeArray)
            {
                if (node.m_ClipID != 0xFFFFFFFF)
                {
                    clips.Add(GetClipName(controller, node.m_ClipID));
                }
            }
        }

        return clips;
    }

    private static void AppendStateTransitions(
        StringBuilder sb,
        StateMachineConstant sm,
        TransitionConstant[] transitions,
        Dictionary<uint, string>? tosLookup)
    {
        var statesList = sm.m_StateConstantArray;
        var selectorStates = sm.m_SelectorStateConstantArray;
        for (int transIdx = 0; transIdx < transitions.Length; transIdx++)
        {
            var trans = transitions[transIdx];
            string destName = "Unknown";
            if (statesList != null && trans.m_DestinationState < statesList.Length)
            {
                destName = GetNameFromTOS(tosLookup, statesList[trans.m_DestinationState].m_NameID);
            }
            else if (selectorStates != null
                && statesList != null
                && trans.m_DestinationState >= statesList.Length
                && (trans.m_DestinationState - statesList.Length) < selectorStates.Length)
            {
                destName = $"SelectorState_{trans.m_DestinationState - statesList.Length}";
            }

            string lineChar = (transIdx == transitions.Length - 1) ? "└──" : "├──";
            sb.AppendLine($"    {lineChar} transition ──> {destName}");
        }
    }

    private static void AppendAnimatorOverrideControllerDetails(
        StringBuilder sb,
        AnimatorOverrideController overrideController,
        CancellationToken cancellationToken)
    {
        sb.AppendLine("=========================================");
        sb.AppendLine($"ANIMATOR OVERRIDE CONTROLLER: {overrideController.m_Name}");
        sb.AppendLine("=========================================");
        sb.AppendLine();

        string baseName = overrideController.m_Controller.TryGet(out var baseC) ? baseC.m_Name : "None";
        sb.AppendLine($"Base Controller: {baseName}");
        sb.AppendLine();

        sb.AppendLine("Animation Clip Overrides:");
        if (overrideController.m_Clips == null || overrideController.m_Clips.Length == 0)
        {
            sb.AppendLine("  (No clip overrides defined)");
            return;
        }

        foreach (var clipOverride in overrideController.m_Clips)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string origName = clipOverride.m_OriginalClip.TryGet(out var origClip) ? origClip.m_Name : "None";
            string overrideName = clipOverride.m_OverrideClip.TryGet(out var overClip) ? overClip.m_Name : "None";
            sb.AppendLine($"  * {origName} ──(overridden by)──> {overrideName}");
        }
    }

    private static List<AnimationClip> RankLikelyAnimatorClips(
        Animator animator,
        string animatorName,
        Avatar? avatar,
        List<AnimationClip>? candidateClips,
        CancellationToken cancellationToken)
    {
        if (candidateClips == null || candidateClips.Count == 0)
        {
            return new List<AnimationClip>();
        }

        var animatorPath = animator.assetsFile?.originalPath ?? string.Empty;
        var keys = BuildAnimatorClipSearchKeys(animatorName, avatar?.m_Name, animatorPath);

        var scored = new List<(AnimationClip Clip, int Score)>();
        for (int i = 0; i < candidateClips.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = candidateClips[i];
            int score = ScoreAnimatorClipMatch(clip, keys, animatorPath);
            if (score > 0)
            {
                scored.Add((clip, score));
            }
        }

        scored.Sort(static (left, right) =>
        {
            int byScore = right.Score.CompareTo(left.Score);
            return byScore != 0
                ? byScore
                : StringComparer.OrdinalIgnoreCase.Compare(left.Clip.m_Name, right.Clip.m_Name);
        });

        var result = new List<AnimationClip>(scored.Count);
        for (int i = 0; i < scored.Count; i++)
        {
            result.Add(scored[i].Clip);
        }

        return result;
    }

    private static List<string> BuildAnimatorClipSearchKeys(string animatorName, string? avatarName, string? originalPath)
    {
        var keys = new List<string>();

        void AddKey(string? raw)
        {
            var key = NormalizeAnimatorSearchKey(raw);
            if (key.Length >= 4 && !keys.Any(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)))
            {
                keys.Add(key);
            }

            var trimmed = StripAnimatorNameSuffixes(key);
            if (trimmed.Length >= 4 && !keys.Any(x => string.Equals(x, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                keys.Add(trimmed);
            }
        }

        AddKey(animatorName);
        AddKey(avatarName);
        AddKey(Path.GetFileNameWithoutExtension(originalPath ?? string.Empty));

        foreach (var key in keys.ToArray())
        {
            var parts = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                AddKey(string.Join("_", parts.Take(3)));
            }
        }

        return keys;
    }

    private static int ScoreAnimatorClipMatch(AnimationClip clip, List<string> keys, string animatorPath)
    {
        int score = 0;
        var clipName = NormalizeAnimatorSearchKey(clip.m_Name);
        var clipPath = clip.assetsFile?.originalPath ?? string.Empty;

        if (!string.IsNullOrEmpty(animatorPath)
            && !string.IsNullOrEmpty(clipPath)
            && string.Equals(animatorPath, clipPath, StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
        }

        foreach (var key in keys)
        {
            if (clipName.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                score += 40;
            }
            else if (clipName.StartsWith(key + "_", StringComparison.OrdinalIgnoreCase)
                || clipName.StartsWith(key + "-", StringComparison.OrdinalIgnoreCase))
            {
                score += 30;
            }
            else if (clipName.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                score += 10;
            }
        }

        return score;
    }

    private static string NormalizeAnimatorSearchKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Path.GetFileNameWithoutExtension(value)
            .Replace("\\", "/", StringComparison.Ordinal)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?.Trim()
            .ToLowerInvariant() ?? string.Empty;
    }

    private static string StripAnimatorNameSuffixes(string value)
    {
        var suffixes = new[]
        {
            "_avatar", "avatar", "_skin", "_body", "_mesh", "_model", "_prefab", "_animator", "animator"
        };

        string result = value;
        bool changed;
        do
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (result.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && result.Length > suffix.Length)
                {
                    result = result[..^suffix.Length].TrimEnd('_', '-', ' ');
                    changed = true;
                }
            }
        }
        while (changed);

        return result;
    }

    private static void AppendGeneratedAnimatorController(StringBuilder sb, string animatorName, List<AnimationClip> clips)
    {
        var defaultClip = clips.FirstOrDefault(IsDefaultAnimatorClip) ?? clips[0];

        sb.AppendLine("=========================================");
        sb.AppendLine($"GENERATED ANIMATOR CONTROLLER: {animatorName}");
        sb.AppendLine("=========================================");
        sb.AppendLine("Source: inferred from matching AnimationClip assets.");
        sb.AppendLine("Parameters: Unknown (not present in loaded Animator data).");
        sb.AppendLine("Transitions: Unknown (states are listed without real conditions).");
        sb.AppendLine();
        sb.AppendLine("Layer 0: Base Layer");
        sb.AppendLine($"Default State: {defaultClip.m_Name}");
        sb.AppendLine();
        sb.AppendLine("States:");

        foreach (var clip in clips)
        {
            string prefix = ReferenceEquals(clip, defaultClip) ? "> [DEFAULT] " : "  * ";
            sb.AppendLine($"{prefix}{clip.m_Name} (Motion: {clip.m_Name}, PathID: {clip.m_PathID}, Size: {clip.byteSize} bytes)");
        }

        sb.AppendLine();
        sb.AppendLine("Matching Animation Clips:");
        foreach (var clip in clips)
        {
            var path = string.IsNullOrEmpty(clip.assetsFile?.originalPath) ? "[loaded asset]" : clip.assetsFile.originalPath;
            sb.AppendLine($"  * {clip.m_Name} - {path}");
        }
    }

    private static bool IsDefaultAnimatorClip(AnimationClip clip)
    {
        var name = NormalizeAnimatorSearchKey(clip.m_Name);
        return name.Contains("idle", StringComparison.OrdinalIgnoreCase)
            || name.Contains("stand", StringComparison.OrdinalIgnoreCase)
            || name.Contains("wait", StringComparison.OrdinalIgnoreCase)
            || name.Contains("weak", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetNameFromTOS(Dictionary<uint, string>? tosLookup, uint hash)
    {
        if (tosLookup != null && tosLookup.TryGetValue(hash, out var name))
        {
            return name;
        }

        return $"Hash_{hash}";
    }

    private static string GetClipName(AnimatorController controller, uint clipID)
    {
        if (controller.m_AnimationClips != null && clipID < controller.m_AnimationClips.Length)
        {
            var pptr = controller.m_AnimationClips[clipID];
            if (pptr.TryGet(out var clip))
            {
                return clip.m_Name;
            }
        }

        return $"Clip_{clipID}";
    }

    private static Prepared2DAnimationResult<TBitmap> CreateFailed2DResult<TBitmap>(string failureStatus)
        => new(false, failureStatus, new List<(float time, UnityObject asset)>(), 0f, 30.0, new Dictionary<UnityObject, TBitmap>());

    private static List<(float time, UnityObject asset)> Extract2DKeyframes(
        PPtrKeyframe[] curve,
        CancellationToken cancellationToken)
    {
        var frames = new List<(float time, UnityObject asset)>();
        foreach (var kf in curve)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kf.value == null || kf.value.IsNull)
            {
                continue;
            }

            if (kf.value.TryGet<Sprite>(out var sprite))
            {
                frames.Add((kf.time, sprite));
            }
            else if (kf.value.TryGet<Texture2D>(out var texture))
            {
                frames.Add((kf.time, texture));
            }
        }

        return frames;
    }

    private static void Populate2DFrameBitmaps<TBitmap>(
        List<(float time, UnityObject asset)> orderedFrames,
        Dictionary<UnityObject, TBitmap> decodedBitmaps,
        Func<MemoryStream, TBitmap> createBitmap,
        Action<string> logWarning,
        CancellationToken cancellationToken)
    {
        foreach (var f in orderedFrames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decodedBitmaps.ContainsKey(f.asset))
            {
                continue;
            }

            try
            {
                SKBitmap? img = f.asset switch
                {
                    Sprite sprite => sprite.GetImage(),
                    Texture2D texture => texture.ConvertToImage(true),
                    _ => null
                };

                if (img != null)
                {
                    using (img)
                    using (var ms = new MemoryStream())
                    {
                        img.WriteToStream(ms, ImageFormat.Png);
                        ms.Position = 0;
                        decodedBitmaps[f.asset] = createBitmap(ms);
                    }
                }
            }
            catch (Exception ex)
            {
                logWarning($"Failed to decode 2D animation frame: {ex.Message}");
            }
        }
    }
}
