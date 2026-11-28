#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using SkiaSharp;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private DispatcherTimer? _live2DPreviewTimer;
    private DateTime _live2DLastTickUtc;
    private Point _live2DLastPanPoint;
    private bool _live2DIsPanning;
    private WriteableBitmap? _live2DDisplayBitmap;

    private void InitializeScene3DAndLive2DPreviewHooks()
    {
        ViewModel.Scene3DPreview.FiltersChanged += () => GLPreviewControl.SyncScene3DSettingsFromViewModel();
        ViewModel.Scene3DPreview.ResetCameraRequested += () => GLPreviewControl.ResetSceneFreeCamera();
        ViewModel.Scene3DPreview.ExitSceneModeRequested += () =>
        {
            GLPreviewControl.ClearScene3DMode();
            GLPreviewControl.IsVisible = false;
            PreviewLabel.IsVisible = true;
        };

        ViewModel.Live2DPreview.FrameInvalidated += RenderLive2DPreviewFrame;
        ViewModel.Live2DPreview.CloseRequested += () =>
        {
            _live2DPreviewTimer?.Stop();
            Live2DPreviewImage.Source = null;
            _live2DDisplayBitmap?.Dispose();
            _live2DDisplayBitmap = null;
            PreviewLabel.IsVisible = true;
        };

        if (Live2DPreviewViewport != null)
        {
            Live2DPreviewViewport.PointerPressed += Live2DPreviewViewport_PointerPressed;
            Live2DPreviewViewport.PointerReleased += Live2DPreviewViewport_PointerReleased;
            Live2DPreviewViewport.PointerMoved += Live2DPreviewViewport_PointerMoved;
            Live2DPreviewViewport.PointerWheelChanged += Live2DPreviewViewport_PointerWheelChanged;
        }

        _live2DPreviewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS
        };
        _live2DPreviewTimer.Tick += (_, _) =>
        {
            if (IsWindowClosingOrClosed || !ViewModel.Live2DPreview.IsActive)
            {
                _live2DPreviewTimer.Stop();
                return;
            }
            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - _live2DLastTickUtc).TotalSeconds, 0.0, 0.1);
            _live2DLastTickUtc = now;
            if (ViewModel.Live2DPreview.IsPlaying)
            {
                ViewModel.Live2DPreview.StepFrame(dt);
            }
        };
    }

    internal void ClearScene3DAndLive2DPreviewState()
    {
        if (ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            ViewModel.Scene3DPreview.IsSceneModeActive = false;
            GLPreviewControl?.ClearScene3DMode();
        }
        if (ViewModel.Live2DPreview.IsActive)
        {
            ViewModel.Live2DPreview.IsActive = false;
            _live2DPreviewTimer?.Stop();
        }
    }

    internal Task OpenFullScene3DPreviewCommandHandlerAsync()
        => PreviewSceneHierarchyNodeIn3DAsync(selectedNode: null, entireScene: true);

    internal async Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        // Resolve target node from Scene Hierarchy (selected item -> checked scene root -> fallback to loaded files)
        var targetNode = selectedNode
            ?? SceneTreeView?.SelectedItem as GameObjectNode
            ?? SceneHierarchy.SelectedNode;

        if (targetNode == null || targetNode.IsPlaceholder)
        {
            var checkedNodes = GetSelectedParentNodes();
            if (checkedNodes.Count > 0)
            {
                targetNode = checkedNodes[0];
            }
        }

        GameObjectNode? previewTargetNode = null;
        if (targetNode != null && !targetNode.IsPlaceholder)
        {
            var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
            if (sceneRoot.IsLazySceneRoot && !sceneRoot.IsSceneLoaded)
            {
                StatusStripUpdate($"Loading scene '{sceneRoot.Name}' on demand for 3D preview...");
                sceneRoot.IsExpanded = true;
                await ExpandLazySceneNodeAsync(sceneRoot);
                if (IsWindowClosingOrClosed)
                {
                    return;
                }
            }

            previewTargetNode = entireScene ? sceneRoot : targetNode;
        }

        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (previewTargetNode == null && loadedFiles.Count == 0)
        {
            const string msg = "Select a scene or GameObject in Scene Hierarchy and click 'Preview 3D', or load a scene/bundle first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", msg);
            return;
        }

        string title = previewTargetNode != null && !string.IsNullOrWhiteSpace(previewTargetNode.Name)
            ? previewTargetNode.Name
            : (loadedFiles.Count == 1 ? loadedFiles[0].fileName : $"Scene ({loadedFiles.Count} files)");

        StatusStripUpdate($"Building 3D preview for '{title}'...");
        try
        {
            var snapshot = await Task.Run(() =>
            {
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                var resolverContext = new SceneExportResolverContext();

                Mesh? ResolveColliderMesh(PPtr<Mesh> meshPtr)
                {
                    if (meshPtr == null || meshPtr.IsNull) return null;
                    if (meshPtr.TryGet(out var direct)) return direct;
                    if (!assetsManager.LazyLoading) return null;
                    if (meshPtr.TryGetAssetsFile(out var sf))
                    {
                        var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sf, meshPtr.m_PathID));
                        if (handle != null && handle.Type == ClassIDType.Mesh)
                        {
                            return ResolveSemanticRelationHandleForPreview(handle) as Mesh;
                        }
                    }
                    return null;
                }

                if (previewTargetNode != null)
                {
                    var roots = CollectRootGameObjectsForPreview(previewTargetNode);
                    if (roots.Count > 0)
                    {
                        // Reuse SceneGlbExporter's exact transitive dependency & object materialization pipeline!
                        var sceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
                        foreach (var r in roots)
                        {
                            if (r.assetsFile != null) sceneFiles.Add(r.assetsFile);
                        }

                        if (sceneFiles.Count > 0)
                        {
                            var cacheFolder = GetCurrentCacheFolderPath();
                            string? cacheSignature = null;
                            if (currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
                            {
                                cacheSignature = _sqliteCache.GetFolderSignature(currentScanResult);
                            }
                            var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot;

                            var closure = SceneGlbExportService.ResolveAndLoadSceneDependencies(
                                assetsManager: assetsManager,
                                seedFiles: sceneFiles.ToList(),
                                sqliteCache: _sqliteCache,
                                cacheFolderPath: cacheFolder,
                                cacheSignature: cacheSignature,
                                projectRoot: projectRoot,
                                resolveSourcePathByFileName: ResolveSceneDependencyDiskPath,
                                beforeLoadFile: RemovePendingFileFromProgressiveQueue,
                                maxDepth: 3,
                                maxAdditionalFiles: 128,
                                cancellationToken: CancellationToken.None);

                            if (assetsManager.LazyLoading)
                            {
                                var previewTypes = new HashSet<ClassIDType>
                                {
                                    ClassIDType.Mesh,
                                    ClassIDType.Material,
                                    ClassIDType.LODGroup,
                                    ClassIDType.BoxCollider,
                                    ClassIDType.SphereCollider,
                                    ClassIDType.CapsuleCollider,
                                    ClassIDType.MeshCollider
                                };
                                foreach (var sf in closure.AllLoadedFiles)
                                {
                                    SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, sf, previewTypes, CancellationToken.None);
                                }
                            }
                        }

                        return Scene3DSceneBuilder.BuildFromRootGameObjects(
                            roots,
                            title,
                            meshResolver: r => ResolveSceneMeshForRenderer(r, resolverContext),
                            materialResolver: (r, m, slot) => ResolveSceneMaterialForSubmesh(r, m, slot, resolverContext),
                            colliderMeshResolver: ResolveColliderMesh);
                    }
                }

                return Scene3DSceneBuilder.BuildFromSerializedFiles(loadedFiles, title);
            });

            if (IsWindowClosingOrClosed)
            {
                return;
            }

            if (snapshot.Items.Count == 0)
            {
                string msg = $"No renderable meshes or colliders were found in '{title}'.";
                StatusStripUpdate(msg);
                await ViewModel.DialogService.ShowMessageAsync("Full-Scene 3D Preview", msg);
                return;
            }

            // Dismiss any competing preview / inspector panels so Scene3DControlsOverlay never overlaps GameObjectInspectorPanel
            PreviewSession.ClearGameObjectInspector();
            PreviewSession.ShaderPreview.Clear();
            ViewModel.Live2DPreview.IsActive = false;
            _live2DPreviewTimer?.Stop();

            TextPreviewBox.IsVisible = false;
            PreviewLabel.IsVisible = false;
            ImagePreviewBox.IsVisible = false;
            TextureGLPreview.IsVisible = false;
            GLPreviewControl.IsVisible = true;
            if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
            {
                _suppressNextRightTabSelectionPreview = true;
                RightTabControl.SelectedIndex = 0;
            }

            ViewModel.Scene3DPreview.LoadSnapshot(snapshot);
            GLPreviewControl.LoadFullScene3D(snapshot, ViewModel.Scene3DPreview);
            GLPreviewControl.Focus();

            StatusStripUpdate($"3D Scene Preview '{title}': {snapshot.RendererItemCount} instance(s) ({snapshot.UniqueMeshCount} unique GPU mesh(es)), {snapshot.ColliderItemCount} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");
        }
        catch (Exception ex)
        {
            Logger.Error("Error opening full-scene 3D preview", ex);
            StatusStripUpdate($"Full-Scene 3D Preview failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Full-Scene 3D Preview Failed", ex.Message);
        }
    }

    private static List<GameObject> CollectRootGameObjectsForPreview(GameObjectNode node)
    {
        var roots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(node);
        if (roots.Count > 0)
        {
            return roots;
        }

        // Fallback for nested folder/group nodes whose direct children are container nodes
        var seen = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObjectNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur.IsPlaceholder) continue;
            if (cur.GameObject != null)
            {
                if (seen.Add(cur.GameObject)) roots.Add(cur.GameObject);
                continue;
            }
            var children = cur.Children;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
        return roots;
    }

    internal async Task OpenLive2DInteractivePreviewCommandHandlerAsync()
    {
        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Interactive Live2D Preview", msg);
            return;
        }

        StatusStripUpdate("Discovering Live2D models for interactive preview...");
        try
        {
            var models = await Task.Run(() => Live2DPreviewDiscoveryService.DiscoverModels(loadedFiles));
            if (models.Count == 0)
            {
                const string msg = "No Live2D Cubism (.moc3 / CubismMoc) models were found in the loaded files.";
                StatusStripUpdate(msg);
                await ViewModel.DialogService.ShowMessageAsync("Interactive Live2D Preview", msg);
                return;
            }

            ViewModel.Scene3DPreview.ClearScene();
            GLPreviewControl.ClearScene3DMode();
            GLPreviewControl.IsVisible = false;
            TextureGLPreview.IsVisible = false;
            ImagePreviewBox.IsVisible = false;
            PreviewLabel.IsVisible = false;
            RightTabControl.SelectedIndex = 0;

            ViewModel.Live2DPreview.LoadModels(models);
            RenderLive2DPreviewFrame();

            _live2DLastTickUtc = DateTime.UtcNow;
            _live2DPreviewTimer?.Start();
            StatusStripUpdate($"Interactive Live2D Preview loaded: {models.Count} model(s). Move pointer to steer gaze or use parameter sliders.");
        }
        catch (Exception ex)
        {
            Logger.Error("Error opening interactive Live2D preview", ex);
            StatusStripUpdate($"Live2D preview failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Interactive Live2D Preview Failed", ex.Message);
        }
    }

    private void RenderLive2DPreviewFrame()
    {
        if (IsWindowClosingOrClosed || !ViewModel.Live2DPreview.IsActive || Live2DPreviewImage == null)
        {
            return;
        }

        int width = Math.Clamp((int)Math.Ceiling(Live2DPreviewViewport?.Bounds.Width ?? 640), 256, 1600);
        int height = Math.Clamp((int)Math.Ceiling(Live2DPreviewViewport?.Bounds.Height ?? 480), 256, 1600);

        using var skBitmap = ViewModel.Live2DPreview.RenderCurrentFrame(width, height);
        if (skBitmap == null)
        {
            return;
        }

        var pixelSize = new PixelSize(skBitmap.Width, skBitmap.Height);
        if (_live2DDisplayBitmap == null || _live2DDisplayBitmap.PixelSize != pixelSize)
        {
            _live2DDisplayBitmap?.Dispose();
            _live2DDisplayBitmap = new WriteableBitmap(
                pixelSize,
                new global::Avalonia.Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
            Live2DPreviewImage.Source = _live2DDisplayBitmap;
        }

        using (var fb = _live2DDisplayBitmap.Lock())
        {
            var srcSpan = skBitmap.GetPixelSpan();
            int rowBytes = Math.Min(skBitmap.RowBytes, fb.RowBytes);
            for (int y = 0; y < skBitmap.Height; y++)
            {
                var row = srcSpan.Slice(y * skBitmap.RowBytes, rowBytes).ToArray();
                Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, rowBytes);
            }
        }

        Live2DPreviewImage.InvalidateVisual();
    }

    private void Live2DPreviewViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive || Live2DPreviewViewport == null) return;
        var props = e.GetCurrentPoint(Live2DPreviewViewport).Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _live2DIsPanning = true;
            _live2DLastPanPoint = e.GetPosition(Live2DPreviewViewport);
            e.Pointer.Capture(Live2DPreviewViewport);
            e.Handled = true;
        }
    }

    private void Live2DPreviewViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_live2DIsPanning)
        {
            _live2DIsPanning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void Live2DPreviewViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive || Live2DPreviewViewport == null) return;
        var pos = e.GetPosition(Live2DPreviewViewport);
        if (_live2DIsPanning)
        {
            float dx = (float)(pos.X - _live2DLastPanPoint.X);
            float dy = (float)(pos.Y - _live2DLastPanPoint.Y);
            _live2DLastPanPoint = pos;
            ViewModel.Live2DPreview.ApplyPanDelta(dx, dy);
            e.Handled = true;
            return;
        }

        if (ViewModel.Live2DPreview.EnableMouseGaze && Live2DPreviewViewport.Bounds.Width > 1 && Live2DPreviewViewport.Bounds.Height > 1)
        {
            float nx = (float)((pos.X / Live2DPreviewViewport.Bounds.Width) * 2.0 - 1.0);
            float ny = (float)(1.0 - (pos.Y / Live2DPreviewViewport.Bounds.Height) * 2.0);
            ViewModel.Live2DPreview.SetGazeNormalized(nx, ny);
        }
    }

    private void Live2DPreviewViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ViewModel.Live2DPreview.IsActive) return;
        double factor = e.Delta.Y > 0 ? 1.12 : 0.89;
        ViewModel.Live2DPreview.Zoom *= factor;
        e.Handled = true;
    }

    internal async Task EditSelectedMeshCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Mesh);
        if (item == null)
        {
            const string msg = "Select a single Mesh in the Asset List to reimport an edited .glb / .gltf into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Reimport .glb / .gltf into Mesh Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Mesh.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select edited .glb / .gltf mesh for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("glTF 2.0 Models", "*.glb", "*.gltf"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Mesh edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Reimporting edited glTF/GLB into Mesh '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedMeshEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                meshIndex: 0,
                mergeAllMeshes: false,
                writeToStreamedResS: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified Mesh {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Mesh {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.VertexCount:N0} vertices, {result.TriangleCount:N0} triangles, {result.SubMeshCount} submesh(es), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Reimport .glb / .gltf into Mesh Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Mesh edited copy", ex);
            StatusStripUpdate($"Mesh GLB reimport failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy Failed", ex.Message);
        }
    }
    internal async Task ExportLive2DModelsCommandHandlerAsync()
    {
        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", msg);
            return;
        }

        var savePath = await PickExportFolderDialogAsync("Select folder to export Live2D models (Cubism 3/4/5)");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        SaveExportFolder(savePath);
        StatusStripUpdate("Exporting Live2D models...");

        try
        {
            var summary = await Task.Run(() =>
                GuiFeatureBridgeService.ExportLive2DModels(loadedFiles, savePath, CancellationToken.None));

            StatusStripUpdate(summary.StatusMessage);

            if (summary.ModelCount == 0 || summary.Status != ExportOutcomeStatus.Completed)
            {
                var detail = string.IsNullOrWhiteSpace(summary.ReportPath)
                    ? summary.StatusMessage
                    : $"{summary.StatusMessage}\n\nReport: {summary.ReportPath}";
                await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", detail);
            }

            if (exportOptions.OpenAfterExport && summary.ModelCount > 0)
            {
                OpenFolder(savePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error exporting Live2D models", ex);
            StatusStripUpdate($"Live2D export failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Export Live2D Models Failed", ex.Message);
        }
    }

    internal async Task EditSelectedTextAssetCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.TextAsset);
        if (item == null)
        {
            const string msg = "Select a single TextAsset in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected TextAsset.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement file for TextAsset '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Text / Data Files", "*.txt", "*.json", "*.xml", "*.bytes", "*.csv", "*.yaml", "*.yml"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified edited copy for TextAsset '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedTextAssetEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                CancellationToken.None,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified {kind} copy: {result.EditedFilePath}");

            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : "\nNote: No matching adjacent Addressables catalog was updated.";

            string summary =
                $"Verified {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified TextAsset edited copy", ex);
            StatusStripUpdate($"TextAsset copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedTexture2DCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Texture2D);
        if (item == null)
        {
            const string msg = "Select a single Texture2D in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Texture2D.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement image for Texture2D '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Image Files", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tga", "*.webp"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified Texture2D edited copy for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedTexture2DEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                generateMipmaps: true,
                writeToStreamedResS: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified Texture2D {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Texture2D {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Texture2D edited copy", ex);
            StatusStripUpdate($"Texture2D copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedMonoBehaviourCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.MonoBehaviour);
        if (item == null)
        {
            const string msg = "Select a single MonoBehaviour in the Asset List to patch serialized fields into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected MonoBehaviour.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var patchFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select field patch file (.json or field=value .txt) for MonoBehaviour '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Patch Files (JSON / key=value)", "*.json", "*.txt", "*.cfg", "*.ini"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (patchFiles.Count == 0 || string.IsNullOrWhiteSpace(patchFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Patching MonoBehaviour fields for '{item.Name}'...");

        try
        {
            var patches = GuiFeatureBridgeService.ParseMonoBehaviourPatchesFromFile(patchFiles[0]);
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                patches,
                outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}");

            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified MonoBehaviour edited copy", ex);
            StatusStripUpdate($"MonoBehaviour field edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields Failed", ex.Message);
        }
    }

    private AssetItem? ResolveSingleSelectedAsset(ClassIDType expectedType)
    {
        var selectedAssets = GetSelectedAssets();
        var item = selectedAssets.Count == 1
            ? selectedAssets[0]
            : (assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem);
        return item != null && item.Type == expectedType ? item : null;
    }

    private string? ResolveEditableSourceFilePath(AssetItem item)
    {
        string? candidate = !string.IsNullOrWhiteSpace(item.SourceFile?.originalPath)
            ? item.SourceFile!.originalPath
            : item.SourceFile?.fullName;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = item.Handle?.OriginalPath;
        }

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            return candidate;
        }

        if (item.Handle != null)
        {
            var resolved = ResolveLazyHandleSourcePath(item.Handle);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return candidate;
    }

    private static string? TryFindMatchingAddressablesCatalog(string sourceFilePath)
    {
        try
        {
            string bundleName = Path.GetFileName(sourceFilePath);
            if (string.IsNullOrWhiteSpace(bundleName))
            {
                return null;
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(sourceFilePath));
            for (int depth = 0; depth < 3 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                foreach (var candidateName in new[] { "catalog.bin", "catalog.json" })
                {
                    string candidate = Path.Combine(dir, candidateName);
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }

                    bool parsed = candidateName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                        ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(candidate, out var info)
                            && info != null
                            && info.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase))
                        : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(candidate, out var jsonInfo)
                            && jsonInfo != null
                            && jsonInfo.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase));
                    if (parsed)
                    {
                        return candidate;
                    }
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch
        {
            // Best-effort auto-discovery only.
        }

        return null;
    }
}
