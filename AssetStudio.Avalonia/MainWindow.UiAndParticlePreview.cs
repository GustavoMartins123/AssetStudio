#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Point _uiCanvasLastPointerPoint;
    private bool _uiCanvasIsPanning;

    private DispatcherTimer? _particlePreviewTimer;
    private TimeSpan _particleLastFrameTimestamp;
    private bool _particleAnimationLoopActive;
    private DateTime _particleLastTickUtc;
    private Point _particleLastPointerPoint;
    private bool _particleIsOrbiting;
    private bool _particleIsPanning;
    private bool _particleWasPlayingBeforeTabSwitch;

    private GameObject? _activeUiRootGameObject;
    private string _activeUiExportName = "UI_Canvas";
    private List<UiOrParticleTargetDescriptor> _activeUiTargets = new();

    private GameObject? _activeParticleRootGameObject;
    private string _activeParticleExportName = "ParticleSystem";
    private List<UiOrParticleTargetDescriptor> _activeParticleTargets = new();

    private readonly ConcurrentDictionary<string, byte> _missingUiParticleExternalPaths = new(StringComparer.OrdinalIgnoreCase);

    private bool IsUiOrParticlePreviewActive =>
        ViewModel.UiCanvasPreview.IsActive || ViewModel.ParticleSystemPreview.IsActive;

    private void InitializeUiAndParticlePreviewHooks()
    {
        ViewModel.UiCanvasPreview.FrameInvalidated += RenderUiCanvasPreviewFrame;
        ViewModel.UiCanvasPreview.CloseRequested += () =>
        {
            _activeUiRootGameObject = null;
            _activeUiTargets.Clear();
            ViewModel.UiCanvasPreview.Clear();
            UiCanvasPreviewCanvas?.InvalidateVisual();
            PreviewLabel.IsVisible = true;
            StatusStripUpdate("Closed UI Canvas preview.");
        };
        ViewModel.UiCanvasPreview.ExportPngRequested += () => _ = ExportUiCanvasPreviewPngAsync();
        ViewModel.UiCanvasPreview.ExportUnityRequested += () => _ = ExportActiveUiCanvasToUnityAsync();
        ViewModel.UiCanvasPreview.TargetOptionSelected += option => _ = SwitchUiPreviewTargetAsync(option);

        if (UiCanvasPreviewViewport != null)
        {
            UiCanvasPreviewViewport.PointerPressed += UiCanvasPreviewViewport_PointerPressed;
            UiCanvasPreviewViewport.PointerReleased += UiCanvasPreviewViewport_PointerReleased;
            UiCanvasPreviewViewport.PointerMoved += UiCanvasPreviewViewport_PointerMoved;
            UiCanvasPreviewViewport.PointerWheelChanged += UiCanvasPreviewViewport_PointerWheelChanged;
            UiCanvasPreviewViewport.SizeChanged += (_, _) =>
            {
                if (ViewModel.UiCanvasPreview.IsActive)
                {
                    RenderUiCanvasPreviewFrame();
                }
            };
        }

        ViewModel.ParticleSystemPreview.FrameInvalidated += RenderParticlePreviewFrame;
        ViewModel.ParticleSystemPreview.CloseRequested += () =>
        {
            StopParticleAnimationLoop();
            _activeParticleRootGameObject = null;
            _activeParticleTargets.Clear();
            ViewModel.ParticleSystemPreview.Clear();
            PreviewLabel.IsVisible = true;
            StatusStripUpdate("Closed ParticleSystem preview.");
        };
        ViewModel.ParticleSystemPreview.ExportPngRequested += () => _ = ExportParticlePreviewPngAsync();
        ViewModel.ParticleSystemPreview.ExportUnityRequested += () => _ = ExportActiveParticleSystemToUnityAsync();
        ViewModel.ParticleSystemPreview.TargetOptionSelected += option => _ = SwitchParticlePreviewTargetAsync(option);

        if (ParticlePreviewViewport != null)
        {
            ParticlePreviewViewport.PointerPressed += ParticlePreviewViewport_PointerPressed;
            ParticlePreviewViewport.PointerReleased += ParticlePreviewViewport_PointerReleased;
            ParticlePreviewViewport.PointerMoved += ParticlePreviewViewport_PointerMoved;
            ParticlePreviewViewport.PointerWheelChanged += ParticlePreviewViewport_PointerWheelChanged;
            ParticlePreviewViewport.SizeChanged += (_, _) =>
            {
                if (ViewModel.ParticleSystemPreview.IsActive)
                {
                    RenderParticlePreviewFrame();
                }
            };
        }

        _particlePreviewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16) // Fallback ~60 FPS timer if TopLevel VSync is unavailable
        };
        _particlePreviewTimer.Tick += (_, _) =>
        {
            if (IsWindowClosingOrClosed || !ViewModel.ParticleSystemPreview.IsActive)
            {
                StopParticleAnimationLoop();
                return;
            }

            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - _particleLastTickUtc).TotalSeconds, 0.0, 0.1);
            _particleLastTickUtc = now;
            if (ViewModel.ParticleSystemPreview.IsPlaying)
            {
                ViewModel.ParticleSystemPreview.StepFrame(dt);
            }
        };
    }

    private void StartParticleAnimationLoop()
    {
        if (IsWindowClosingOrClosed || !ViewModel.ParticleSystemPreview.IsActive)
        {
            return;
        }

        _particleLastTickUtc = DateTime.UtcNow;
        var topLevel = global::Avalonia.Controls.TopLevel.GetTopLevel(this);
        if (topLevel != null)
        {
            _particlePreviewTimer?.Stop();
            if (!_particleAnimationLoopActive)
            {
                _particleAnimationLoopActive = true;
                _particleLastFrameTimestamp = TimeSpan.Zero;
                topLevel.RequestAnimationFrame(OnParticleAnimationFrame);
            }
            return;
        }

        _particlePreviewTimer?.Start();
    }

    private void StopParticleAnimationLoop()
    {
        _particleAnimationLoopActive = false;
        _particleLastFrameTimestamp = TimeSpan.Zero;
        _particlePreviewTimer?.Stop();
    }

    private void OnParticleAnimationFrame(TimeSpan frameTimestamp)
    {
        if (!_particleAnimationLoopActive || IsWindowClosingOrClosed || !ViewModel.ParticleSystemPreview.IsActive)
        {
            _particleAnimationLoopActive = false;
            return;
        }

        if (_particleLastFrameTimestamp != TimeSpan.Zero && ViewModel.ParticleSystemPreview.IsPlaying)
        {
            double dt = Math.Clamp((frameTimestamp - _particleLastFrameTimestamp).TotalSeconds, 0.0, 0.1);
            if (dt > 0.0)
            {
                ViewModel.ParticleSystemPreview.StepFrame(dt);
            }
        }
        _particleLastFrameTimestamp = frameTimestamp;

        var topLevel = global::Avalonia.Controls.TopLevel.GetTopLevel(this);
        if (topLevel != null && _particleAnimationLoopActive)
        {
            topLevel.RequestAnimationFrame(OnParticleAnimationFrame);
        }
        else
        {
            _particleAnimationLoopActive = false;
        }
    }

    internal void ClearUiAndParticlePreviewState()
    {
        StopParticleAnimationLoop();
        _particleWasPlayingBeforeTabSwitch = false;
        _uiCanvasIsPanning = false;
        _particleIsOrbiting = false;
        _particleIsPanning = false;
        _activeUiRootGameObject = null;
        _activeUiTargets.Clear();
        _activeParticleRootGameObject = null;
        _activeParticleTargets.Clear();
        _missingUiParticleExternalPaths.Clear();

        if (ViewModel.UiCanvasPreview.IsActive || ViewModel.UiCanvasPreview.Document != null)
        {
            ViewModel.UiCanvasPreview.Clear();
        }
        UiCanvasPreviewCanvas?.InvalidateVisual();

        if (ViewModel.ParticleSystemPreview.IsActive || ViewModel.ParticleSystemPreview.Document != null)
        {
            ViewModel.ParticleSystemPreview.Clear();
        }
        ParticlePreviewCanvas?.InvalidateVisual();
    }

    private void SuspendUiAndParticlePreviewForHiddenTab()
    {
        if (ViewModel.ParticleSystemPreview.IsActive)
        {
            _particleWasPlayingBeforeTabSwitch = ViewModel.ParticleSystemPreview.IsPlaying;
            StopParticleAnimationLoop();
        }
    }

    private void ResumeUiAndParticlePreviewAfterHiddenTab()
    {
        if (ViewModel.UiCanvasPreview.IsActive)
        {
            HideStandardPreviewSurfacesForInteractivePanel();
            RenderUiCanvasPreviewFrame();
        }
        else if (ViewModel.ParticleSystemPreview.IsActive)
        {
            HideStandardPreviewSurfacesForInteractivePanel();
            if (_particleWasPlayingBeforeTabSwitch && ViewModel.ParticleSystemPreview.IsPlaying)
            {
                StartParticleAnimationLoop();
            }
            RenderParticlePreviewFrame();
        }
    }

    private void HideStandardPreviewSurfacesForInteractivePanel()
    {
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        if (ImagePreviewBox != null)
        {
            ImagePreviewBox.IsVisible = false;
        }
        if (TextureGLPreview != null)
        {
            TextureGLPreview.IsVisible = false;
        }
        if (GLPreviewControl != null)
        {
            GLPreviewControl.IsVisible = false;
        }
    }

    private void RenderUiCanvasPreviewFrame()
    {
        if (IsWindowClosingOrClosed || !ViewModel.UiCanvasPreview.IsActive)
        {
            return;
        }

        // Direct GPU-accelerated Skia canvas invalidation (compositor-coalesced, zero CPU bitmap copy)
        UiCanvasPreviewCanvas?.InvalidateVisual();
    }

    private void RenderParticlePreviewFrame()
    {
        if (IsWindowClosingOrClosed || !ViewModel.ParticleSystemPreview.IsActive)
        {
            return;
        }

        // Direct GPU-accelerated Skia canvas invalidation (compositor-coalesced, zero CPU bitmap copy)
        ParticlePreviewCanvas?.InvalidateVisual();
    }

    // -------------------------------------------------------------------------
    // UI Canvas viewport pointer interaction (Left click select, Right/Mid pan, Wheel zoom)
    // -------------------------------------------------------------------------
    private void UiCanvasPreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null)
        {
            return;
        }

        var pos = e.GetPosition(UiCanvasPreviewViewport);
        var props = e.GetCurrentPoint(UiCanvasPreviewViewport).Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _uiCanvasIsPanning = true;
            _uiCanvasLastPointerPoint = pos;
            e.Pointer.Capture(UiCanvasPreviewViewport);
            e.Handled = true;
        }
        else if (props.IsLeftButtonPressed)
        {
            var hitPos = UiCanvasPreviewCanvas != null ? e.GetPosition(UiCanvasPreviewCanvas) : pos;
            ViewModel.UiCanvasPreview.SelectAtViewportPoint((float)hitPos.X, (float)hitPos.Y);
            e.Handled = true;
        }
    }

    private void UiCanvasPreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_uiCanvasIsPanning)
        {
            _uiCanvasIsPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void UiCanvasPreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_uiCanvasIsPanning || !ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null)
        {
            return;
        }

        var pos = e.GetPosition(UiCanvasPreviewViewport);
        float dx = (float)(pos.X - _uiCanvasLastPointerPoint.X);
        float dy = (float)(pos.Y - _uiCanvasLastPointerPoint.Y);
        _uiCanvasLastPointerPoint = pos;
        ViewModel.UiCanvasPreview.ApplyPanDelta(dx, dy);
        e.Handled = true;
    }

    private void UiCanvasPreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.UiCanvasPreview.IsActive || UiCanvasPreviewViewport == null)
        {
            return;
        }

        var pos = UiCanvasPreviewCanvas != null
            ? e.GetPosition(UiCanvasPreviewCanvas)
            : e.GetPosition(UiCanvasPreviewViewport);
        double factor = e.Delta.Y > 0 ? 1.15 : (1.0 / 1.15);
        var bounds = UiCanvasPreviewCanvas?.Bounds ?? UiCanvasPreviewViewport.Bounds;
        float vw = MathF.Max(1f, (float)bounds.Width);
        float vh = MathF.Max(1f, (float)bounds.Height);
        ViewModel.UiCanvasPreview.ZoomAround(factor, (float)pos.X, (float)pos.Y, vw, vh);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // ParticleSystem viewport pointer interaction (Left orbit, Right/Mid pan, Wheel zoom)
    // -------------------------------------------------------------------------
    private void ParticlePreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.ParticleSystemPreview.IsActive || ParticlePreviewViewport == null)
        {
            return;
        }

        var pos = e.GetPosition(ParticlePreviewViewport);
        var props = e.GetCurrentPoint(ParticlePreviewViewport).Properties;
        if (props.IsLeftButtonPressed)
        {
            _particleIsOrbiting = true;
            _particleLastPointerPoint = pos;
            e.Pointer.Capture(ParticlePreviewViewport);
            e.Handled = true;
        }
        else if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _particleIsPanning = true;
            _particleLastPointerPoint = pos;
            e.Pointer.Capture(ParticlePreviewViewport);
            e.Handled = true;
        }
    }

    private void ParticlePreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_particleIsOrbiting || _particleIsPanning)
        {
            _particleIsOrbiting = false;
            _particleIsPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void ParticlePreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if ((!_particleIsOrbiting && !_particleIsPanning)
            || !ViewModel.ParticleSystemPreview.IsActive
            || ParticlePreviewViewport == null)
        {
            return;
        }

        var pos = e.GetPosition(ParticlePreviewViewport);
        float dx = (float)(pos.X - _particleLastPointerPoint.X);
        float dy = (float)(pos.Y - _particleLastPointerPoint.Y);
        _particleLastPointerPoint = pos;

        if (_particleIsOrbiting)
        {
            ViewModel.ParticleSystemPreview.OrbitDelta(dx, dy);
        }
        else if (_particleIsPanning)
        {
            ViewModel.ParticleSystemPreview.PanDelta(dx, dy);
        }
        e.Handled = true;
    }

    private void ParticlePreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.ParticleSystemPreview.IsActive)
        {
            return;
        }

        ViewModel.ParticleSystemPreview.ZoomDelta((float)e.Delta.Y);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // PNG Snapshot Exports & Direct Unity Project / Prefab Exports
    // -------------------------------------------------------------------------
    private async Task ExportUiCanvasPreviewPngAsync()
    {
        if (!ViewModel.UiCanvasPreview.IsActive)
        {
            return;
        }

        var bytes = await Task.Run(() => ViewModel.UiCanvasPreview.RenderCurrentCanvasToPngBytes());
        if (bytes == null || bytes.Length == 0)
        {
            StatusStripUpdate("Unable to render UI Canvas PNG snapshot.");
            return;
        }

        await SavePreviewPngSnapshotAsync(ViewModel.UiCanvasPreview.Title, "ui_preview", bytes);
    }

    private async Task ExportParticlePreviewPngAsync()
    {
        if (!ViewModel.ParticleSystemPreview.IsActive)
        {
            return;
        }

        var bytes = await Task.Run(() => ViewModel.ParticleSystemPreview.RenderCurrentFrameToPngBytes(1280, 720));
        if (bytes == null || bytes.Length == 0)
        {
            StatusStripUpdate("Unable to render ParticleSystem PNG snapshot.");
            return;
        }

        await SavePreviewPngSnapshotAsync(ViewModel.ParticleSystemPreview.Title, "particles_preview", bytes);
    }

    private async Task SavePreviewPngSnapshotAsync(string rawTitle, string fallbackBaseName, byte[] pngBytes)
    {
        try
        {
            var sanitized = string.Concat((rawTitle ?? fallbackBaseName)
                .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                sanitized = fallbackBaseName;
            }

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Preview PNG",
                SuggestedFileName = $"{sanitized}.png",
                DefaultExtension = "png",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } }
                }
            });

            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            await File.WriteAllBytesAsync(path, pngBytes);
            StatusStripUpdate($"Saved preview PNG: {path}");
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to save preview PNG: {ex.Message}");
            StatusStripUpdate($"Failed to save PNG: {ex.Message}");
        }
    }

    private Task ExportActiveUiCanvasToUnityAsync()
    {
        return ExportActivePreviewRootToUnityProjectAsync(
            _activeUiRootGameObject,
            _activeUiExportName,
            dialogTitle: "Select output folder for Unity UI Project & Prefab",
            label: "Unity UI Project");
    }

    private Task ExportActiveParticleSystemToUnityAsync()
    {
        return ExportActivePreviewRootToUnityProjectAsync(
            _activeParticleRootGameObject,
            _activeParticleExportName,
            dialogTitle: "Select output folder for Unity ParticleSystem Project & Prefab",
            label: "Unity ParticleSystem Project");
    }

    private async Task ExportActivePreviewRootToUnityProjectAsync(
        GameObject? rootGo,
        string exportName,
        string dialogTitle,
        string label)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (rootGo == null)
        {
            StatusStripUpdate($"No active {label} root available to export.");
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync(dialogTitle);
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);

        string safeName = UnityProjectExporterService.SanitizeFileName(
            !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : exportName,
            "ExportedAsset");
        string projectOutputDir = Path.Combine(outputRoot, $"{safeName}_UnityProject");

        var ctsToken = ExportState.BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            projectOutputDir,
            $"Exporting '{safeName}' to Unity project...");
        StatusStripUpdate($"Exporting '{safeName}' to Unity project...");

        UnityProjectExportResult? result = null;
        try
        {
            await EnsureAssemblyLoaderReadyAsync(ctsToken);

            await Task.Run(() =>
            {
                using var exportMemoryScope = BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(ResolveTextureForModelConverter);

                ctsToken.ThrowIfCancellationRequested();
                ReportSceneExportProgress(10, $"Preparing '{safeName}' hierarchy and assets...");

                UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    rootGo,
                    walkUpToCanvas: false,
                    walkUpToParticleRoot: false,
                    ctsToken);
                SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGo);

                var resolverContext = new SceneExportResolverContext();
                var unityOptions = new UnityProjectExportOptions
                {
                    OutputDirectory = projectOutputDir,
                    SceneName = safeName,
                    UnityVersion = rootGo.assetsFile?.unityVersion,
                    IncludeInactive = true,
                    ExportMeshes = true,
                    ExportTextures = true,
                    ExportMaterials = true,
                    ExportMonoBehaviours = true,
                    ExportTerrains = false,
                    ExportColliders = true,
                    WriteManifest = true,
                    MeshResolver = renderer => ResolveSceneMeshForRenderer(renderer, resolverContext),
                    MaterialResolver = (renderer, mesh, slotIndex) => ResolveSceneMaterialForSubmesh(renderer, mesh, slotIndex, resolverContext),
                    TextureResolver = ResolveTextureForModelConverter,
                    ObjectResolver = ResolvePPtrObjectForUiOrParticles,
                    MonoBehaviourFieldProvider = ReadMonoBehaviourFieldsSync,
                    NativeObjectFieldProvider = ReadNativeObjectFieldsWithFallback,
                    AssemblyLoader = assemblyLoader
                };

                result = _unityProjectExporterService.ExportPrefabToUnityProject(
                    rootGo,
                    unityOptions,
                    progressCallback: (pct, _, status) =>
                    {
                        var mappedPct = 15 + (int)(Math.Clamp(pct, 0, 100) * 0.85);
                        ReportSceneExportProgress(mappedPct, status);
                    },
                    cancellationToken: ctsToken);
            }, ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = projectOutputDir,
                SceneName = safeName,
                ErrorMessage = $"{label} export cancelled."
            };
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"{label} export failed: {ex.Message}");
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Failed,
                OutputDirectory = projectOutputDir,
                SceneName = safeName,
                ErrorMessage = ex.Message
            };
        }

        await CompleteUnityProjectExportUiAsync(result, projectOutputDir, label);
    }

    // -------------------------------------------------------------------------
    // Memory-less Lazy Cross-Bundle Resolvers (Same-Directory-First, Thread-Safe)
    // -------------------------------------------------------------------------
    private AssetStudio.Object? ResolvePPtrObjectForUiOrParticles(SerializedFile sourceFile, int fileId, long pathId)
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        if (fileId == 0)
        {
            return UiAndParticleSceneLoader.MaterializeSingleObject(sourceFile, pathId);
        }

        if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            if (ext != null)
            {
                var extFile = UiAndParticleSceneLoader.ResolveExternalSerializedFileSameDirFirst(
                    assetsManager,
                    sourceFile,
                    ext,
                    _missingUiParticleExternalPaths,
                    RemovePendingFileFromProgressiveQueue,
                    CancellationToken.None);

                if (extFile != null)
                {
                    return UiAndParticleSceneLoader.MaterializeSingleObject(extFile, pathId);
                }

                // Only fall back to SQLite/disk bundle resolution and AssetList search for bundle/CAB externals
                // (never standalone sibling mismatches).
                if (UiAndParticleSceneLoader.TryComputeStandaloneSiblingPath(sourceFile, ext) == null)
                {
                    string? rawExtName = !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName;
                    string? targetSfName = !string.IsNullOrWhiteSpace(rawExtName)
                        ? Path.GetFileName(rawExtName.Replace('\\', '/'))
                        : null;

                    if (!string.IsNullOrWhiteSpace(targetSfName))
                    {
                        string? diskPath = ResolveSceneDependencyDiskPath(targetSfName);
                        if (!string.IsNullOrWhiteSpace(diskPath)
                            && File.Exists(diskPath)
                            && !_missingUiParticleExternalPaths.ContainsKey(diskPath))
                        {
                            var exactLoaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                                assetsManager,
                                diskPath,
                                targetSfName);
                            if (exactLoaded == null)
                            {
                                try
                                {
                                    RemovePendingFileFromProgressiveQueue(diskPath);
                                    assetsManager.LoadFiles(new[] { diskPath }, CancellationToken.None, includeCatalogDependenciesWhenLazy: false);
                                }
                                catch
                                {
                                    _missingUiParticleExternalPaths.TryAdd(diskPath, 1);
                                }
                                exactLoaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                                    assetsManager,
                                    diskPath,
                                    targetSfName);
                            }

                            if (exactLoaded != null)
                            {
                                return UiAndParticleSceneLoader.MaterializeSingleObject(exactLoaded, pathId);
                            }
                        }
                    }

                    var extItem = ResolveScene3DAssetItem(targetSfName, pathId, ClassIDType.UnknownType, null);
                    if (extItem != null)
                    {
                        return extItem.Asset ?? ResolveAssetForPreview(extItem);
                    }
                }
            }
        }

        return null;
    }

    private OrderedDictionary? ReadNativeObjectFieldsWithFallback(AssetStudio.Object obj)
    {
        if (obj == null)
        {
            return null;
        }

        var direct = obj.ToType();
        if (direct != null)
        {
            return direct;
        }

        var sf = obj.assetsFile;
        if (sf == null)
        {
            return null;
        }

        var store = assetsManager.TypeTreeStore;
        if (store != null && store.HasAnySchemas)
        {
            var st = obj.serializedType;
            var exact = store.GetExactTypeTree(st, sf.version, sf.buildType);
            if (exact != null)
            {
                try { return obj.ToType(exact); } catch { }
            }

            if (store.TryGetForType((int)obj.type, sf.version, st?.m_OldTypeHash, st?.m_ScriptID, out var fallbackTree) && fallbackTree != null)
            {
                try { return obj.ToType(fallbackTree); } catch { }
            }
        }

        SerializedFile[] loadedFiles;
        lock (assetsManager.loadLock)
        {
            loadedFiles = assetsManager.assetsFileList != null
                ? assetsManager.assetsFileList.ToArray()
                : Array.Empty<SerializedFile>();
        }

        if (loadedFiles.Length > 0 && sf.version is { Length: >= 2 })
        {
            for (int i = 0; i < loadedFiles.Length; i++)
            {
                var other = loadedFiles[i];
                if (other == null || ReferenceEquals(other, sf) || other.m_Types == null)
                {
                    continue;
                }
                if (other.version is not { Length: >= 2 } || other.version[0] != sf.version[0] || other.version[1] != sf.version[1])
                {
                    continue;
                }

                for (int t = 0; t < other.m_Types.Count; t++)
                {
                    var cand = other.m_Types[t];
                    if (cand.classID == (int)obj.type && cand.m_Type?.m_Nodes is { Count: > 0 })
                    {
                        try { return obj.ToType(cand.m_Type); } catch { }
                    }
                }
            }
        }

        return null;
    }

    private OrderedDictionary? ReadMonoBehaviourFieldsSync(MonoBehaviour mb)
    {
        if (mb == null)
        {
            return null;
        }

        var direct = mb.ToType();
        if (direct != null)
        {
            return direct;
        }

        if (assemblyLoader.Loaded)
        {
            try
            {
                MonoScript? resolvedScript = null;
                if (mb.m_Script != null && !mb.m_Script.IsNull && mb.assetsFile != null)
                {
                    resolvedScript = ResolvePPtrObjectForUiOrParticles(
                        mb.assetsFile,
                        mb.m_Script.m_FileID,
                        mb.m_Script.m_PathID) as MonoScript;
                }

                var tt = resolvedScript != null
                    ? mb.ConvertToTypeTree(resolvedScript, assemblyLoader)
                    : mb.ConvertToTypeTree(assemblyLoader);
                if (tt != null)
                {
                    return mb.ToType(tt);
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private UiAssetResolver CreateUiAssetResolver() => new(
        ResolvePPtrObject: ResolvePPtrObjectForUiOrParticles,
        ReadMonoBehaviourFields: ReadMonoBehaviourFieldsSync,
        ReadObjectFields: ReadNativeObjectFieldsWithFallback);

    private ParticleAssetResolver CreateParticleAssetResolver()
    {
        SerializedFile[] loadedSnapshot;
        lock (assetsManager.loadLock)
        {
            loadedSnapshot = assetsManager.assetsFileList != null
                ? assetsManager.assetsFileList.ToArray()
                : Array.Empty<SerializedFile>();
        }

        return new ParticleAssetResolver
        {
            ResolvePPtrObject = ResolvePPtrObjectForUiOrParticles,
            ReadObjectFields = ReadNativeObjectFieldsWithFallback,
            ExternalTypeTreeStore = assetsManager.TypeTreeStore,
            LoadedFiles = loadedSnapshot
        };
    }

    // -------------------------------------------------------------------------
    // Entry Points: Asset List + Scene Hierarchy
    // -------------------------------------------------------------------------
    internal bool TryStartUiMonoBehaviourPreview(AssetItem assetItem, MonoBehaviour monoBehaviour)
    {
        if (monoBehaviour == null)
        {
            return false;
        }

        string? scriptName = null;
        if (monoBehaviour.m_Script != null && !monoBehaviour.m_Script.IsNull)
        {
            var resolvedScript = ResolvePPtrObjectForUiOrParticles(
                monoBehaviour.assetsFile,
                monoBehaviour.m_Script.m_FileID,
                monoBehaviour.m_Script.m_PathID) as MonoScript;
            scriptName = resolvedScript?.m_ClassName;
        }

        if (string.IsNullOrWhiteSpace(scriptName)
            || TmpFontPreviewService.IsTmpFontScriptName(scriptName)
            || !IsVisualUiMonoBehaviourScriptName(scriptName))
        {
            return false;
        }

        PreviewUiObjectAsync(assetItem, monoBehaviour);
        return true;
    }

    private static bool IsVisualUiMonoBehaviourScriptName(string scriptName)
    {
        var trimmed = scriptName.Trim();
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < trimmed.Length)
        {
            trimmed = trimmed.Substring(dot + 1);
        }

        return trimmed.Equals("Image", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("RawImage", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Text", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TMP_Text", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Mask", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("RectMask2D", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("GridLayoutGroup", StringComparison.OrdinalIgnoreCase);
    }

    private void PreviewUiObjectAsync(AssetItem assetItem, AssetStudio.Object asset)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ClearGameObjectInspector();
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.UiCanvas,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading UI Canvas preview: {assetItem.Name}...");
        StatusStripUpdate($"Loading UI Canvas preview: {assetItem.Name}...");

        _ = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await EnsureAssemblyLoaderReadyAsync(token);
                token.ThrowIfCancellationRequested();

                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    asset,
                    walkUpToCanvas: true,
                    walkUpToParticleRoot: false,
                    token);

                var resolver = CreateUiAssetResolver();
                var doc = rootGo != null
                    ? UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, resolver, token)
                    : UiCanvasPreviewBuilder.BuildFromObject(asset, resolver, token);
                token.ThrowIfCancellationRequested();

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        doc.Dispose();
                        return;
                    }

                    ClearScene3DAndLive2DPreviewState();
                    PreviewSession.ClearGameObjectInspector();
                    PreviewSession.ClearMonoBehaviourTree();
                    PreviewSession.ActivateSurface(PreviewSurfaceKind.UiCanvas, assetItem, isLoading: false);
                    HideStandardPreviewSurfacesForInteractivePanel();

                    _activeUiRootGameObject = rootGo;
                    _activeUiExportName = !string.IsNullOrWhiteSpace(rootGo?.m_Name) ? rootGo.m_Name : assetItem.Name;
                    _activeUiTargets.Clear();
                    ViewModel.UiCanvasPreview.SetTargetOptions(Array.Empty<UiPreviewTargetOption>());
                    ViewModel.UiCanvasPreview.LoadDocument(doc);
                    StatusStripUpdate($"UI Preview: {doc.Title} ({ViewModel.UiCanvasPreview.StatusSummary})");
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Warning, $"UI Canvas preview failed for {assetItem.Name}: {ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
                        StatusStripUpdate($"UI preview fallback to dump: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private void PreviewParticleObjectAsync(AssetItem assetItem, AssetStudio.Object asset)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ClearGameObjectInspector();
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.ParticleSystem,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading ParticleSystem preview: {assetItem.Name}...");
        StatusStripUpdate($"Loading ParticleSystem preview: {assetItem.Name}...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    asset,
                    walkUpToCanvas: false,
                    walkUpToParticleRoot: true,
                    token);

                var resolver = CreateParticleAssetResolver();
                var doc = rootGo != null
                    ? ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver)
                    : ParticleSystemPreviewBuilder.BuildFromObject(asset, resolver);
                token.ThrowIfCancellationRequested();

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        doc?.Dispose();
                        return;
                    }

                    if (doc == null || doc.Emitters.Count == 0)
                    {
                        doc?.Dispose();
                        PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
                        StatusStripUpdate($"ParticleSystem has no active emitters: {assetItem.Name}");
                        return;
                    }

                    ClearScene3DAndLive2DPreviewState();
                    PreviewSession.ClearGameObjectInspector();
                    PreviewSession.ClearMonoBehaviourTree();
                    PreviewSession.ActivateSurface(PreviewSurfaceKind.ParticleSystem, assetItem, isLoading: false);
                    HideStandardPreviewSurfacesForInteractivePanel();

                    _activeParticleRootGameObject = rootGo;
                    _activeParticleExportName = !string.IsNullOrWhiteSpace(rootGo?.m_Name) ? rootGo.m_Name : assetItem.Name;
                    _activeParticleTargets.Clear();
                    ViewModel.ParticleSystemPreview.SetTargetOptions(Array.Empty<ParticlePreviewTargetOption>());
                    ViewModel.ParticleSystemPreview.LoadDocument(doc);
                    StartParticleAnimationLoop();
                    StatusStripUpdate($"ParticleSystem Preview: {doc.Title} ({ViewModel.ParticleSystemPreview.StatusSummary})");
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Warning, $"ParticleSystem preview failed for {assetItem.Name}: {ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
                        StatusStripUpdate($"ParticleSystem preview fallback to dump: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    internal async Task PreviewSceneHierarchyNodeUiAsync(GameObjectNode? selectedNode)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!await ConfirmLeaveScene3DSessionAsync() || IsWindowClosingOrClosed)
        {
            return;
        }

        var targetNode = ResolveActionableSceneHierarchyNode(selectedNode);
        if (targetNode == null)
        {
            StatusStripUpdate("Select a Canvas or UI GameObject in Scene Hierarchy first.");
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        StatusStripUpdate($"Loading UI Canvas preview for '{targetNode.Name}'...");

        try
        {
            await EnsureAssemblyLoaderReadyAsync(token);

            var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
            var buildResult = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();

                // Fast path 1: direct GameObject selection (hydrated or cached PathID)
                var directGo = TryHydrateSceneNodeGameObjectLightweight(targetNode, sceneRoot, token);
                if (directGo != null && !targetNode.IsLazySceneRoot && !ReferenceEquals(targetNode, sceneRoot))
                {
                    var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                        directGo,
                        walkUpToCanvas: true,
                        walkUpToParticleRoot: false,
                        token);

                    if (rootGo != null && UiCanvasPreviewBuilder.CanPreviewAsUi(rootGo))
                    {
                        var doc = UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, CreateUiAssetResolver(), token);
                        return (Document: (UiPreviewDocument?)doc, RootGo: rootGo, Targets: new List<UiOrParticleTargetDescriptor>(), SelectedIndex: 0);
                    }
                }

                // Fast path 2: Scene root (or non-UI container) -> lightweight header-only file load + O(N) ObjectInfo scan
                var sceneFiles = EnsureSceneFilesLoadedLightweight(targetNode, sceneRoot, token);
                var targets = UiAndParticleSceneLoader.DiscoverUiTargets(sceneFiles, token);
                if (targets.Count == 0)
                {
                    return (Document: (UiPreviewDocument?)null, RootGo: (GameObject?)null, Targets: targets, SelectedIndex: 0);
                }

                var best = targets[0];
                var seed = UiAndParticleSceneLoader.MaterializeSingleObject(best.SourceFile, best.GameObjectPathId);
                var materializedRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    seed,
                    walkUpToCanvas: true,
                    walkUpToParticleRoot: false,
                    token);
                if (materializedRoot == null)
                {
                    return (Document: (UiPreviewDocument?)null, RootGo: (GameObject?)null, Targets: targets, SelectedIndex: 0);
                }

                var builtDoc = UiCanvasPreviewBuilder.BuildFromGameObject(materializedRoot, CreateUiAssetResolver(), token);
                return (Document: (UiPreviewDocument?)builtDoc, RootGo: materializedRoot, Targets: targets, SelectedIndex: 0);
            }, token);

            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                buildResult.Document?.Dispose();
                return;
            }

            if (buildResult.Document == null)
            {
                StatusStripUpdate($"No UI Canvas or RectTransform found under '{targetNode.Name}'.");
                await ViewModel.DialogService.ShowMessageAsync("UI Canvas Preview", $"No UI Canvas or RectTransform was found in '{targetNode.Name}'.");
                return;
            }

            _lastPreviewedAssetUniqueId = null;
            _2dAnimWasPlayingBeforeTabSwitch = false;
            SwitchToPreviewTabSilently();
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;
            CancelPendingPreview();
            CloseAllDockedEditors(restoreLivePreview: false);
            ClearScene3DAndLive2DPreviewState();
            VideoReset();
            AudioReset();
            Stop2DAnimation();
            HideAnimationPlayback();
            ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector();
            PreviewSession.ClearMonoBehaviourTree();
            ClearPreviewOverlaysAndControls();
            ClearCurrentPreviewAssetPins();
            GLPreviewControl?.StopAnimation();
            PreviewSession.ActivateSurface(PreviewSurfaceKind.UiCanvas, null, isLoading: false);
            HideStandardPreviewSurfacesForInteractivePanel();

            _activeUiRootGameObject = buildResult.RootGo;
            _activeUiExportName = !string.IsNullOrWhiteSpace(buildResult.RootGo?.m_Name) ? buildResult.RootGo.m_Name : targetNode.Name;
            _activeUiTargets = buildResult.Targets;
            var uiOptions = buildResult.Targets
                .Select(static t => new UiPreviewTargetOption(t.Label, t.GameObjectPathId, t.SourceFileKey))
                .ToList();
            ViewModel.UiCanvasPreview.SetTargetOptions(uiOptions, buildResult.SelectedIndex);
            ViewModel.UiCanvasPreview.LoadDocument(buildResult.Document);
            StatusStripUpdate($"UI Preview: {buildResult.Document.Title} ({ViewModel.UiCanvasPreview.StatusSummary})");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Scene UI preview failed for '{targetNode.Name}': {ex.Message}");
            StatusStripUpdate($"UI preview failed: {ex.Message}");
        }
    }

    internal async Task PreviewSceneHierarchyNodeParticlesAsync(GameObjectNode? selectedNode)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!await ConfirmLeaveScene3DSessionAsync() || IsWindowClosingOrClosed)
        {
            return;
        }

        var targetNode = ResolveActionableSceneHierarchyNode(selectedNode);
        if (targetNode == null)
        {
            StatusStripUpdate("Select a ParticleSystem GameObject or Scene node in Scene Hierarchy first.");
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        StatusStripUpdate($"Loading ParticleSystem preview for '{targetNode.Name}'...");

        try
        {
            var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
            var buildResult = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();

                // Fast path 1: direct GameObject selection
                var directGo = TryHydrateSceneNodeGameObjectLightweight(targetNode, sceneRoot, token);
                if (directGo != null && !targetNode.IsLazySceneRoot && !ReferenceEquals(targetNode, sceneRoot))
                {
                    var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                        directGo,
                        walkUpToCanvas: false,
                        walkUpToParticleRoot: true,
                        token);

                    var resolver = CreateParticleAssetResolver();
                    if (rootGo != null && ParticleSystemPreviewBuilder.CanPreviewObject(rootGo, resolver))
                    {
                        var doc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver);
                        if (doc != null && doc.Emitters.Count > 0)
                        {
                            return (Document: (ParticleEffectDocument?)doc, RootGo: rootGo, Targets: new List<UiOrParticleTargetDescriptor>(), SelectedIndex: 0);
                        }
                        doc?.Dispose();
                    }
                }

                // Fast path 2: Scene root -> lightweight header-only file load + O(N) ObjectInfo scan for ALL ParticleSystems
                var sceneFiles = EnsureSceneFilesLoadedLightweight(targetNode, sceneRoot, token);
                var targets = UiAndParticleSceneLoader.DiscoverParticleTargets(sceneFiles, token);
                if (targets.Count == 0)
                {
                    return (Document: (ParticleEffectDocument?)null, RootGo: (GameObject?)null, Targets: targets, SelectedIndex: 0);
                }

                var particleResolver = CreateParticleAssetResolver();
                for (int i = 0; i < targets.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var cand = targets[i];
                    var seed = UiAndParticleSceneLoader.MaterializeSingleObject(cand.SourceFile, cand.GameObjectPathId);
                    var materializedRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                        seed,
                        walkUpToCanvas: false,
                        walkUpToParticleRoot: true,
                        token);
                    if (materializedRoot == null)
                    {
                        continue;
                    }

                    var builtDoc = ParticleSystemPreviewBuilder.BuildFromObject(materializedRoot, particleResolver);
                    if (builtDoc != null && builtDoc.Emitters.Count > 0)
                    {
                        return (Document: (ParticleEffectDocument?)builtDoc, RootGo: materializedRoot, Targets: targets, SelectedIndex: i);
                    }
                    builtDoc?.Dispose();
                }

                return (Document: (ParticleEffectDocument?)null, RootGo: (GameObject?)null, Targets: targets, SelectedIndex: 0);
            }, token);

            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                buildResult.Document?.Dispose();
                return;
            }

            if (buildResult.Document == null || buildResult.Document.Emitters.Count == 0)
            {
                buildResult.Document?.Dispose();
                StatusStripUpdate($"No ParticleSystem found under '{targetNode.Name}'.");
                await ViewModel.DialogService.ShowMessageAsync("ParticleSystem Preview", $"No ParticleSystem component was found in '{targetNode.Name}'.");
                return;
            }

            _lastPreviewedAssetUniqueId = null;
            _2dAnimWasPlayingBeforeTabSwitch = false;
            SwitchToPreviewTabSilently();
            PreviewSession.ActiveRightTab = RightPanelTab.Preview;
            CancelPendingPreview();
            CloseAllDockedEditors(restoreLivePreview: false);
            ClearScene3DAndLive2DPreviewState();
            VideoReset();
            AudioReset();
            Stop2DAnimation();
            HideAnimationPlayback();
            ClearTextAssetPreview();
            PreviewSession.ClearGameObjectInspector();
            PreviewSession.ClearMonoBehaviourTree();
            ClearPreviewOverlaysAndControls();
            ClearCurrentPreviewAssetPins();
            GLPreviewControl?.StopAnimation();
            PreviewSession.ActivateSurface(PreviewSurfaceKind.ParticleSystem, null, isLoading: false);
            HideStandardPreviewSurfacesForInteractivePanel();

            _activeParticleRootGameObject = buildResult.RootGo;
            _activeParticleExportName = !string.IsNullOrWhiteSpace(buildResult.RootGo?.m_Name) ? buildResult.RootGo.m_Name : targetNode.Name;
            _activeParticleTargets = buildResult.Targets;
            var fxOptions = buildResult.Targets
                .Select(static t => new ParticlePreviewTargetOption(t.Label, t.GameObjectPathId, t.SourceFileKey))
                .ToList();
            ViewModel.ParticleSystemPreview.SetTargetOptions(fxOptions, buildResult.SelectedIndex);
            ViewModel.ParticleSystemPreview.LoadDocument(buildResult.Document);
            StartParticleAnimationLoop();
            StatusStripUpdate($"ParticleSystem Preview: {buildResult.Document.Title} ({ViewModel.ParticleSystemPreview.StatusSummary})");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Scene ParticleSystem preview failed for '{targetNode.Name}': {ex.Message}");
            StatusStripUpdate($"ParticleSystem preview failed: {ex.Message}");
        }
    }

    private async Task SwitchUiPreviewTargetAsync(UiPreviewTargetOption option)
    {
        if (IsWindowClosingOrClosed || option == null)
        {
            return;
        }

        var descriptor = _activeUiTargets.FirstOrDefault(t =>
            t.GameObjectPathId == option.PathId
            && string.Equals(t.SourceFileKey, option.SourceFileKey, StringComparison.OrdinalIgnoreCase));
        if (descriptor == null)
        {
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        StatusStripUpdate($"Switching UI Canvas to '{option.Label}'...");

        try
        {
            await EnsureAssemblyLoaderReadyAsync(token);

            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var seed = UiAndParticleSceneLoader.MaterializeSingleObject(descriptor.SourceFile, descriptor.GameObjectPathId);
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    seed,
                    walkUpToCanvas: true,
                    walkUpToParticleRoot: false,
                    token);
                if (rootGo == null)
                {
                    return (Document: (UiPreviewDocument?)null, RootGo: (GameObject?)null);
                }

                var doc = UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, CreateUiAssetResolver(), token);
                return (Document: (UiPreviewDocument?)doc, RootGo: rootGo);
            }, token);

            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                result.Document?.Dispose();
                return;
            }

            if (result.Document != null)
            {
                _activeUiRootGameObject = result.RootGo;
                _activeUiExportName = !string.IsNullOrWhiteSpace(result.RootGo?.m_Name) ? result.RootGo.m_Name : option.Label;
                ViewModel.UiCanvasPreview.LoadDocument(result.Document);
                StatusStripUpdate($"UI Preview: {result.Document.Title} ({ViewModel.UiCanvasPreview.StatusSummary})");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to switch UI Canvas target '{option.Label}': {ex.Message}");
            StatusStripUpdate($"UI switch failed: {ex.Message}");
        }
    }

    private async Task SwitchParticlePreviewTargetAsync(ParticlePreviewTargetOption option)
    {
        if (IsWindowClosingOrClosed || option == null)
        {
            return;
        }

        var descriptor = _activeParticleTargets.FirstOrDefault(t =>
            t.GameObjectPathId == option.PathId
            && string.Equals(t.SourceFileKey, option.SourceFileKey, StringComparison.OrdinalIgnoreCase));
        if (descriptor == null)
        {
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        StatusStripUpdate($"Switching ParticleSystem to '{option.Label}'...");

        try
        {
            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var seed = UiAndParticleSceneLoader.MaterializeSingleObject(descriptor.SourceFile, descriptor.GameObjectPathId);
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    seed,
                    walkUpToCanvas: false,
                    walkUpToParticleRoot: true,
                    token);
                if (rootGo == null)
                {
                    return (Document: (ParticleEffectDocument?)null, RootGo: (GameObject?)null);
                }

                var doc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, CreateParticleAssetResolver());
                return (Document: (ParticleEffectDocument?)doc, RootGo: rootGo);
            }, token);

            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                result.Document?.Dispose();
                return;
            }

            if (result.Document != null && result.Document.Emitters.Count > 0)
            {
                _activeParticleRootGameObject = result.RootGo;
                _activeParticleExportName = !string.IsNullOrWhiteSpace(result.RootGo?.m_Name) ? result.RootGo.m_Name : option.Label;
                ViewModel.ParticleSystemPreview.LoadDocument(result.Document);
                StartParticleAnimationLoop();
                StatusStripUpdate($"ParticleSystem Preview: {result.Document.Title} ({ViewModel.ParticleSystemPreview.StatusSummary})");
            }
            else
            {
                result.Document?.Dispose();
                StatusStripUpdate($"No active emitters found in '{option.Label}'.");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to switch ParticleSystem target '{option.Label}': {ex.Message}");
            StatusStripUpdate($"ParticleSystem switch failed: {ex.Message}");
        }
    }

    private void SwitchToPreviewTabSilently()
    {
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
        {
            _suppressNextRightTabSelectionPreview = true;
            RightTabControl.SelectedIndex = 0;
        }
    }

    private GameObjectNode? ResolveActionableSceneHierarchyNode(GameObjectNode? selectedNode)
    {
        var node = selectedNode ?? SceneTreeView?.SelectedItem as GameObjectNode ?? SceneHierarchy.SelectedNode;
        while (node != null && node.IsPlaceholder)
        {
            node = node.Parent;
        }
        return node;
    }

    private GameObject? TryHydrateSceneNodeGameObjectLightweight(
        GameObjectNode node,
        GameObjectNode? sceneRoot,
        CancellationToken token)
    {
        if (node.GameObject != null)
        {
            return node.GameObject;
        }

        if (node.CachedGameObjectPathId == 0)
        {
            return null;
        }

        var sceneFiles = EnsureSceneFilesLoadedLightweight(node, sceneRoot, token);
        for (int i = 0; i < sceneFiles.Count; i++)
        {
            var sf = sceneFiles[i];
            if (!string.IsNullOrWhiteSpace(node.CachedSerializedFileName)
                && !string.Equals(sf.fileName, node.CachedSerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (UiAndParticleSceneLoader.MaterializeSingleObject(sf, node.CachedGameObjectPathId) is GameObject go)
            {
                return go;
            }
        }

        return SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
            assetsManager,
            node,
            resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
            beforeLoadFile: RemovePendingFileFromProgressiveQueue,
            cancellationToken: token);
    }

    /// <summary>
    /// Ensures ONLY the target scene's exact SerializedFile(s) are loaded in Lazy (header-only) mode,
    /// matching exact OriginalPath first so duplicate filenames across subdirectories never collide.
    /// Never builds a full Scene Hierarchy UI tree or materializes unrelated scene objects.
    /// </summary>
    private List<SerializedFile> EnsureSceneFilesLoadedLightweight(
        GameObjectNode node,
        GameObjectNode? sceneRoot,
        CancellationToken token)
    {
        var files = new List<SerializedFile>();
        var seen = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        void AddFile(SerializedFile? sf)
        {
            if (sf != null && seen.Add(sf))
            {
                files.Add(sf);
            }
        }

        void EnsureExactFileLoaded(string? originalPath, string? serializedFileName)
        {
            token.ThrowIfCancellationRequested();

            var loaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                assetsManager,
                originalPath,
                serializedFileName);
            if (loaded != null)
            {
                AddFile(loaded);
                return;
            }

            if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
            {
                try
                {
                    RemovePendingFileFromProgressiveQueue(originalPath);
                    assetsManager.LoadFiles(new[] { originalPath }, token, includeCatalogDependenciesWhenLazy: false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }

                loaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                    assetsManager,
                    originalPath,
                    serializedFileName);
                if (loaded != null)
                {
                    AddFile(loaded);
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(serializedFileName)
                && string.IsNullOrWhiteSpace(originalPath)
                && assetsManager.TryFindSerializedFile(serializedFileName, null, out var byName)
                && byName != null)
            {
                AddFile(byName);
            }
        }

        if (node.GameObject?.assetsFile != null)
        {
            AddFile(node.GameObject.assetsFile);
        }

        var desc = sceneRoot?.LazyScene ?? node.LazyScene;
        if (desc != null)
        {
            EnsureExactFileLoaded(desc.OriginalPath, desc.SerializedFileName);
            if (desc.CompanionStageFiles != null)
            {
                for (int c = 0; c < desc.CompanionStageFiles.Count; c++)
                {
                    var comp = desc.CompanionStageFiles[c];
                    EnsureExactFileLoaded(comp.OriginalPath, comp.SerializedFileName);
                }
            }
        }

        if (files.Count == 0 && !string.IsNullOrWhiteSpace(node.CachedSerializedFileName))
        {
            var resolvedDiskPath = ResolveSceneDependencyDiskPath(node.CachedSerializedFileName);
            EnsureExactFileLoaded(resolvedDiskPath, node.CachedSerializedFileName);
        }

        return files;
    }

    /// <summary>
    /// Attempts to open UI Canvas or ParticleSystem preview for a Prefab or GameObject that had 0 regular 3D meshes.
    /// Returns true if an interactive UI or ParticleSystem preview was opened.
    /// </summary>
    private bool TryOpenUiOrParticlePreviewForNonMeshGameObjectBackground(
        AssetItem assetItem,
        GameObject rootGo,
        long requestId,
        long previewVersion,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // 1) Check ParticleSystem hierarchy first (VFX prefabs often also have no regular meshes)
        var particleRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: false,
            walkUpToParticleRoot: true,
            token) ?? rootGo;

        var particleResolver = CreateParticleAssetResolver();
        if (ParticleSystemPreviewBuilder.CanPreviewObject(particleRoot, particleResolver))
        {
            var particleDoc = ParticleSystemPreviewBuilder.BuildFromObject(particleRoot, particleResolver);
            if (particleDoc != null && particleDoc.Emitters.Count > 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        particleDoc.Dispose();
                        return;
                    }

                    _2dAnimWasPlayingBeforeTabSwitch = false;
                    CancelPendingPreview();
                    CloseAllDockedEditors(restoreLivePreview: false);
                    ClearScene3DAndLive2DPreviewState();
                    VideoReset();
                    AudioReset();
                    Stop2DAnimation();
                    HideAnimationPlayback();
                    ClearTextAssetPreview();
                    PreviewSession.ClearMonoBehaviourTree();
                    PreviewSession.ClearGameObjectInspector();
                    ClearPreviewOverlaysAndControls();
                    ClearCurrentPreviewAssetPins();
                    GLPreviewControl?.StopAnimation();
                    PreviewSession.ActivateSurface(PreviewSurfaceKind.ParticleSystem, assetItem, isLoading: false);
                    HideStandardPreviewSurfacesForInteractivePanel();
                    _activeParticleRootGameObject = particleRoot;
                    _activeParticleExportName = !string.IsNullOrWhiteSpace(particleRoot.m_Name) ? particleRoot.m_Name : assetItem.Name;
                    _activeParticleTargets.Clear();
                    ViewModel.ParticleSystemPreview.SetTargetOptions(Array.Empty<ParticlePreviewTargetOption>());
                    ViewModel.ParticleSystemPreview.LoadDocument(particleDoc);
                    StartParticleAnimationLoop();
                    StatusStripUpdate($"ParticleSystem Preview: {particleDoc.Title} ({ViewModel.ParticleSystemPreview.StatusSummary})");
                });
                return true;
            }
            particleDoc?.Dispose();
        }

        // 2) Check UI Canvas / RectTransform hierarchy
        var uiRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: true,
            walkUpToParticleRoot: false,
            token) ?? rootGo;

        if (UiCanvasPreviewBuilder.CanPreviewAsUi(uiRoot))
        {
            try
            {
                EnsureAssemblyLoaderReadyAsync(token).GetAwaiter().GetResult();
            }
            catch
            {
            }

            var uiDoc = UiCanvasPreviewBuilder.BuildFromGameObject(uiRoot, CreateUiAssetResolver(), token);
            if (uiDoc.TotalNodeCount > 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        uiDoc.Dispose();
                        return;
                    }

                    _2dAnimWasPlayingBeforeTabSwitch = false;
                    CancelPendingPreview();
                    CloseAllDockedEditors(restoreLivePreview: false);
                    ClearScene3DAndLive2DPreviewState();
                    VideoReset();
                    AudioReset();
                    Stop2DAnimation();
                    HideAnimationPlayback();
                    ClearTextAssetPreview();
                    PreviewSession.ClearMonoBehaviourTree();
                    PreviewSession.ClearGameObjectInspector();
                    ClearPreviewOverlaysAndControls();
                    ClearCurrentPreviewAssetPins();
                    GLPreviewControl?.StopAnimation();
                    PreviewSession.ActivateSurface(PreviewSurfaceKind.UiCanvas, assetItem, isLoading: false);
                    HideStandardPreviewSurfacesForInteractivePanel();
                    _activeUiRootGameObject = uiRoot;
                    _activeUiExportName = !string.IsNullOrWhiteSpace(uiRoot.m_Name) ? uiRoot.m_Name : assetItem.Name;
                    _activeUiTargets.Clear();
                    ViewModel.UiCanvasPreview.SetTargetOptions(Array.Empty<UiPreviewTargetOption>());
                    ViewModel.UiCanvasPreview.LoadDocument(uiDoc);
                    StatusStripUpdate($"UI Preview: {uiDoc.Title} ({ViewModel.UiCanvasPreview.StatusSummary})");
                });
                return true;
            }
            uiDoc.Dispose();
        }

        return false;
    }
}
