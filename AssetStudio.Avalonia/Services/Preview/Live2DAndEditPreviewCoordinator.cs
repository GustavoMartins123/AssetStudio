#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview;

internal interface ILive2DAndEditPreviewHost : IEditingWorkflowHost
{
    Task<bool> PrecheckAssetEditCapabilityAsync(
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind,
        string dialogTitle);

    void OpenDockedMeshEditor(AssetItem item, Mesh? resolvedMesh, string sourcePath, string? serializedEntryName);
    void OpenDockedTexture2DEditor(AssetItem item, Texture2D? resolvedTexture, string sourcePath, string? serializedEntryName);
    void OpenDockedMonoBehaviourEditor(
        AssetItem item,
        string scriptTitle,
        TypeTree typeTree,
        OrderedDictionary parsedValues,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch);
    void ShowMonoBehaviourEditorDialog(
        string assetName,
        string scriptTitle,
        long pathId,
        TypeTree typeTree,
        OrderedDictionary parsedValues);
    string ResolveMonoBehaviourScriptTitle(MonoBehaviour monoBehaviour, AssetItem assetItem, SerializedFile? sourceFile);
}

internal sealed class Live2DAndEditPreviewCoordinator
{
    private const string MeshCopyDialogTitle = "Reimport .glb / .gltf into Mesh Copy";
    private const string TextAssetCopyDialogTitle = "Edit & Repack TextAsset Copy";
    private const string Texture2DCopyDialogTitle = "Edit & Repack Texture2D Copy";
    private const string MonoBehaviourCopyDialogTitle = "Edit & Repack MonoBehaviour Fields";

    private readonly ILive2DAndEditPreviewHost _host;
    private bool _isLive2DPanning;
    private double _live2DLastPanX;
    private double _live2DLastPanY;

    public Live2DAndEditPreviewCoordinator(ILive2DAndEditPreviewHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public Task<IReadOnlyList<Live2DLoadedModelBundle>?> DiscoverLive2DModelsAsync(
        IReadOnlyList<SerializedFile> loadedFiles)
        => DiscoverLive2DModelsAsync(loadedFiles, CancellationToken.None);

    public async Task<IReadOnlyList<Live2DLoadedModelBundle>?> DiscoverLive2DModelsAsync(
        IReadOnlyList<SerializedFile> loadedFiles,
        CancellationToken cancellationToken)
    {
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync("Interactive Live2D Preview", msg);
            return null;
        }

        _host.UpdateStatus("Discovering Live2D models for interactive preview...");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var models = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Live2DPreviewDiscoveryService.DiscoverModels(loadedFiles);
            }, cancellationToken);
            if (models.Count == 0)
            {
                const string msg = "No Live2D Cubism (.moc3 / CubismMoc) models were found in the loaded files.";
                _host.UpdateStatus(msg);
                await _host.Dialogs.ShowMessageAsync("Interactive Live2D Preview", msg);
                return null;
            }

            return models;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            await HandleLive2DPreviewFailureAsync(ex);
            return null;
        }
    }

    public async Task HandleLive2DPreviewFailureAsync(Exception ex)
    {
        using (GUILogger.SuppressInteractivePresentation())
        {
            Logger.Error("Error opening interactive Live2D preview", ex);
        }
        DiagnosticExceptionClassifier.MarkRecorded(ex);
        var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
        _host.UpdateStatus($"Live2D preview failed: {compact}");
        await _host.Dialogs.ShowErrorAsync("Interactive Live2D Preview Failed", compact);
    }

    public bool TryStepLive2DAnimationFrame(
        bool isShuttingDown,
        Live2DPreviewViewModel live2DPreview,
        ref DateTime lastTickUtc)
    {
        if (isShuttingDown || !live2DPreview.IsActive)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - lastTickUtc).TotalSeconds, 0.0, 0.1);
        lastTickUtc = now;
        if (live2DPreview.IsPlaying)
        {
            live2DPreview.StepFrame(dt);
        }

        return true;
    }

    public static (int Width, int Height) ClampViewportSize(double? viewportWidth, double? viewportHeight)
    {
        int width = Math.Clamp((int)Math.Ceiling(viewportWidth ?? 640), 256, 1600);
        int height = Math.Clamp((int)Math.Ceiling(viewportHeight ?? 480), 256, 1600);
        return (width, height);
    }

    public static void CopyBitmapPixelsToBuffer(SKBitmap skBitmap, IntPtr destinationAddress, int destinationRowBytes)
    {
        var srcSpan = skBitmap.GetPixelSpan();
        int rowBytes = Math.Min(skBitmap.RowBytes, destinationRowBytes);
        if (rowBytes <= 0 || skBitmap.Height <= 0)
        {
            return;
        }

        var rowBuffer = new byte[rowBytes];
        for (int y = 0; y < skBitmap.Height; y++)
        {
            srcSpan.Slice(y * skBitmap.RowBytes, rowBytes).CopyTo(rowBuffer);
            Marshal.Copy(rowBuffer, 0, destinationAddress + y * destinationRowBytes, rowBytes);
        }
    }

    public void BeginLive2DPan(double x, double y)
    {
        _isLive2DPanning = true;
        _live2DLastPanX = x;
        _live2DLastPanY = y;
    }

    public bool EndLive2DPan()
    {
        if (!_isLive2DPanning)
        {
            return false;
        }

        _isLive2DPanning = false;
        return true;
    }

    public bool HandleLive2DPointerMove(
        Live2DPreviewViewModel live2DPreview,
        double x,
        double y,
        double viewportWidth,
        double viewportHeight)
    {
        if (!live2DPreview.IsActive)
        {
            return false;
        }

        if (_isLive2DPanning)
        {
            float dx = (float)(x - _live2DLastPanX);
            float dy = (float)(y - _live2DLastPanY);
            _live2DLastPanX = x;
            _live2DLastPanY = y;
            live2DPreview.ApplyPanDelta(dx, dy);
            return true;
        }

        if (live2DPreview.EnableMouseGaze && viewportWidth > 1 && viewportHeight > 1)
        {
            float nx = (float)((x / viewportWidth) * 2.0 - 1.0);
            float ny = (float)(1.0 - (y / viewportHeight) * 2.0);
            live2DPreview.SetGazeNormalized(nx, ny);
        }

        return false;
    }

    public bool HandleLive2DWheel(Live2DPreviewViewModel live2DPreview, double deltaY)
    {
        if (!live2DPreview.IsActive)
        {
            return false;
        }

        double factor = deltaY > 0 ? 1.12 : 0.89;
        live2DPreview.Zoom *= factor;
        return true;
    }

    public Task ExportLive2DModelsAsync()
        => ExportLive2DModelsAsync(CancellationToken.None);

    public async Task ExportLive2DModelsAsync(CancellationToken cancellationToken)
    {
        var loadedFiles = _host.AssetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync("Export Live2D Models", msg);
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select folder to export Live2D models (Cubism 3/4/5)");
        if (string.IsNullOrWhiteSpace(savePath) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _host.SaveExportFolder(savePath);
        _host.UpdateStatus("Exporting Live2D models...");

        try
        {
            var summary = await Task.Run(() =>
                Live2DExportUseCases.ExportModels(loadedFiles, savePath, cancellationToken), cancellationToken);

            _host.UpdateStatus(summary.StatusMessage);

            if (summary.ModelCount == 0 || summary.Status != ExportOutcomeStatus.Completed)
            {
                var detail = string.IsNullOrWhiteSpace(summary.ReportPath)
                    ? summary.StatusMessage
                    : $"{summary.StatusMessage}\n\nReport: {summary.ReportPath}";
                await _host.Dialogs.ShowMessageAsync("Export Live2D Models", detail);
            }

            if (_host.OpenAfterExport && summary.ModelCount > 0)
            {
                _host.OpenFolder(savePath);
            }
        }
        catch (OperationCanceledException)
        {
            _host.UpdateStatus("Live2D export cancelled.");
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error exporting Live2D models", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"Live2D export failed: {compact}");
            await _host.Dialogs.ShowErrorAsync("Export Live2D Models Failed", compact);
        }
    }

    public async Task EditSelectedMeshCopyAsync()
    {
        var item = _host.ResolveSingleSelectedAsset(ClassIDType.Mesh);
        if (item == null)
        {
            const string msg = "Select a single Mesh in the Asset List to reimport an edited .glb / .gltf into a verified copy.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync(MeshCopyDialogTitle, msg);
            return;
        }

        await EditMeshCopyForItemAsync(item);
    }

    public async Task EditMeshCopyForItemAsync(AssetItem item)
    {
        var sourcePath = ResolveSourcePathWithOptionalSceneFallback(item, allowSceneDependencyFallback: true);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Mesh.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowErrorAsync(MeshCopyDialogTitle, msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await _host.PrecheckAssetEditCapabilityAsync(item, sourcePath, ClassIDType.Mesh, null, MeshCopyDialogTitle))
        {
            return;
        }

        if (_host.IsUiVisible)
        {
            Mesh? resolvedMesh = item.Asset as Mesh
                ?? await Task.Run(() => _host.ResolveAssetForPreview(item)) as Mesh;
            _host.OpenDockedMeshEditor(item, resolvedMesh, sourcePath, serializedEntryName);
            return;
        }

        var replacementPath = await PickSingleReplacementFileAsync(
            $"Select edited .glb / .gltf mesh for '{item.Name}' (PathID {item.PathID})",
            new FileTypeFilterSpec("glTF 2.0 Models", "*.glb", "*.gltf"));
        if (replacementPath == null)
        {
            return;
        }

        var choice = await _host.Modding.AskSaveNowOrQueueAsync(
            _host,
            MeshCopyDialogTitle,
            $"Mesh '{item.Name}' (PathID {item.PathID})",
            $"Reimport mesh from '{Path.GetFileName(replacementPath)}'");
        if (choice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (choice == ModEditDispatchChoice.AddToBatchQueue)
        {
            await StageMeshBatchEditAsync(item, sourcePath, serializedEntryName, replacementPath);
            return;
        }

        await CreateVerifiedMeshCopyAsync(item, sourcePath, serializedEntryName, replacementPath);
    }

    private async Task StageMeshBatchEditAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath)
    {
        try
        {
            var spec = await Task.Run(() => GltfMeshImporter.LoadFromFile(
                replacementPath,
                meshIndex: 0,
                mergeAllMeshes: false,
                writeToStreamedResS: null));
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(replacementPath)})");
            await _host.Modding.EnqueueBatchEditAndNotifyAsync(
                _host,
                sourcePath,
                serializedEntryName,
                assetType: "Mesh",
                assetName: item.Name,
                pathId: item.PathID,
                summary: summary,
                operation: new BatchMeshEdit(serializedEntryName, item.PathID, spec));
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error staging Mesh replacement in batch queue", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"Mesh batch staging failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{MeshCopyDialogTitle} Failed", compact);
        }
    }

    private async Task CreateVerifiedMeshCopyAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath,
        CancellationToken cancellationToken = default)
    {
        var outputRoot = await _host.PickExportFolderAsync("Select destination folder for verified Mesh edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _host.SaveExportFolder(outputRoot);
        _host.UpdateStatus($"Reimporting edited glTF/GLB into Mesh '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMeshEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementPath,
                outputRoot,
                meshIndex: 0,
                mergeAllMeshes: false,
                writeToStreamedResS: null,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: cancellationToken,
                projectRoot: projectRoot,
                assetName: item.Name), cancellationToken);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle,
                result.ContainerSignature,
                result.IsLegacyBundle,
                result.CompressionMode);
            _host.UpdateStatus($"Created verified Mesh {kind} copy: {result.EditedFilePath}");

            string detail = $"{result.VertexCount:N0} vertices, {result.TriangleCount:N0} triangles, {result.SubMeshCount} submesh(es), {(result.IsStreamed ? "streamed .resS" : "inline")}";
            string summary = BuildCopyEditSummary(
                header: $"Verified Mesh {kind} copy created successfully (original source file was not modified).",
                editedFilePath: result.EditedFilePath,
                backupFilePath: result.BackupFilePath,
                sidecarResSPath: result.SidecarResSPath,
                pathIdLine: $"PathID: {result.PathId} ({detail})",
                reEncryptedProfileId: result.ReEncryptedProfileId,
                catalogUpdate: result.CatalogUpdate,
                noCatalogFallbackLine: null);

            await _host.Dialogs.ShowMessageAsync(MeshCopyDialogTitle, summary);
            if (_host.OpenAfterExport)
            {
                _host.OpenFolder(result.OutputDirectory);
            }
        }
        catch (OperationCanceledException)
        {
            _host.UpdateStatus("Mesh GLB reimport cancelled.");
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Mesh edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"Mesh GLB reimport failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{MeshCopyDialogTitle} Failed", compact);
        }
    }

    public async Task EditSelectedTextAssetCopyAsync()
    {
        var item = _host.ResolveSingleSelectedAsset(ClassIDType.TextAsset);
        if (item == null)
        {
            const string msg = "Select a single TextAsset in the Asset List to create a verified edited copy.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync(TextAssetCopyDialogTitle, msg);
            return;
        }

        var sourcePath = ResolveSourcePathWithOptionalSceneFallback(item, allowSceneDependencyFallback: false);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected TextAsset.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowErrorAsync(TextAssetCopyDialogTitle, msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await _host.PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.TextAsset,
                AssetEditCommandKind.ReplaceTextAsset,
                TextAssetCopyDialogTitle))
        {
            return;
        }

        var replacementPath = await PickSingleReplacementFileAsync(
            $"Select replacement file for TextAsset '{item.Name}' (PathID {item.PathID})",
            new FileTypeFilterSpec("Text / Data Files", "*.txt", "*.json", "*.xml", "*.bytes", "*.csv", "*.yaml", "*.yml"));
        if (replacementPath == null)
        {
            return;
        }

        var choice = await _host.Modding.AskSaveNowOrQueueAsync(
            _host,
            TextAssetCopyDialogTitle,
            $"TextAsset '{item.Name}' (PathID {item.PathID})",
            $"Replace payload from '{Path.GetFileName(replacementPath)}'");
        if (choice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (choice == ModEditDispatchChoice.AddToBatchQueue)
        {
            await StageTextAssetBatchEditAsync(item, sourcePath, serializedEntryName, replacementPath);
            return;
        }

        await CreateVerifiedTextAssetCopyAsync(item, sourcePath, serializedEntryName, replacementPath);
    }

    private async Task StageTextAssetBatchEditAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath)
    {
        try
        {
            string fullReplacementPath = Path.GetFullPath(replacementPath);
            long replacementLength = await Task.Run(() =>
            {
                if (!File.Exists(fullReplacementPath))
                {
                    throw new FileNotFoundException($"Replacement TextAsset file not found: '{fullReplacementPath}'.", fullReplacementPath);
                }

                long length = new FileInfo(fullReplacementPath).Length;
                if (length > int.MaxValue)
                {
                    throw new NotSupportedException("Queued TextAsset content length must fit in a signed 32-bit field.");
                }

                return length;
            });

            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{replacementLength:N0} byte(s) ({Path.GetFileName(fullReplacementPath)})");
            await _host.Modding.EnqueueBatchEditAndNotifyAsync(
                _host,
                sourcePath,
                serializedEntryName,
                assetType: "TextAsset",
                assetName: item.Name,
                pathId: item.PathID,
                summary: summary,
                operation: BatchTextAssetEdit.FromFile(serializedEntryName, item.PathID, fullReplacementPath));
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error staging TextAsset replacement in batch queue", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"TextAsset batch staging failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{TextAssetCopyDialogTitle} Failed", compact);
        }
    }

    private async Task CreateVerifiedTextAssetCopyAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath,
        CancellationToken cancellationToken = default)
    {
        var outputRoot = await _host.PickExportFolderAsync("Select destination folder for verified edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _host.SaveExportFolder(outputRoot);
        _host.UpdateStatus($"Creating verified edited copy for TextAsset '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementPath,
                outputRoot,
                cancellationToken,
                compression: null,
                catalogPath: catalogPath,
                projectRoot: projectRoot,
                assetName: item.Name), cancellationToken);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle,
                result.ContainerSignature,
                result.IsLegacyBundle,
                result.CompressionMode);
            _host.UpdateStatus($"Created verified {kind} copy: {result.EditedFilePath}");

            string summary = BuildCopyEditSummary(
                header: $"Verified {kind} copy created successfully (original source file was not modified).",
                editedFilePath: result.EditedFilePath,
                backupFilePath: result.BackupFilePath,
                sidecarResSPath: null,
                pathIdLine: $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)",
                reEncryptedProfileId: result.ReEncryptedProfileId,
                catalogUpdate: result.CatalogUpdate,
                noCatalogFallbackLine: "\nNote: No matching adjacent Addressables catalog was updated.");

            await _host.Dialogs.ShowMessageAsync(TextAssetCopyDialogTitle, summary);
            if (_host.OpenAfterExport)
            {
                _host.OpenFolder(result.OutputDirectory);
            }
        }
        catch (OperationCanceledException)
        {
            _host.UpdateStatus("TextAsset copy edit cancelled.");
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified TextAsset edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"TextAsset copy edit failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{TextAssetCopyDialogTitle} Failed", compact);
        }
    }

    public async Task EditSelectedTexture2DCopyAsync()
    {
        var item = _host.ResolveSingleSelectedAsset(ClassIDType.Texture2D);
        if (item == null)
        {
            const string msg = "Select a single Texture2D in the Asset List to create a verified edited copy.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync(Texture2DCopyDialogTitle, msg);
            return;
        }

        await EditTexture2DCopyForItemAsync(item);
    }

    public async Task EditTexture2DCopyForItemAsync(AssetItem item)
    {
        var sourcePath = ResolveSourcePathWithOptionalSceneFallback(item, allowSceneDependencyFallback: true);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Texture2D.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowErrorAsync(Texture2DCopyDialogTitle, msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await _host.PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.Texture2D,
                AssetEditCommandKind.ReplaceTexture2D,
                Texture2DCopyDialogTitle))
        {
            return;
        }

        if (_host.IsUiVisible)
        {
            Texture2D? resolvedTex = item.Asset as Texture2D
                ?? await Task.Run(() => _host.ResolveAssetForPreview(item)) as Texture2D;
            _host.OpenDockedTexture2DEditor(item, resolvedTex, sourcePath, serializedEntryName);
            return;
        }

        var replacementPath = await PickSingleReplacementFileAsync(
            $"Select replacement image for Texture2D '{item.Name}' (PathID {item.PathID})",
            new FileTypeFilterSpec("Image Files", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tga", "*.webp"));
        if (replacementPath == null)
        {
            return;
        }

        var choice = await _host.Modding.AskSaveNowOrQueueAsync(
            _host,
            Texture2DCopyDialogTitle,
            $"Texture2D '{item.Name}' (PathID {item.PathID})",
            $"Replace image from '{Path.GetFileName(replacementPath)}'");
        if (choice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (choice == ModEditDispatchChoice.AddToBatchQueue)
        {
            await StageTexture2DBatchEditAsync(item, sourcePath, serializedEntryName, replacementPath);
            return;
        }

        await CreateVerifiedTexture2DCopyAsync(item, sourcePath, serializedEntryName, replacementPath);
    }

    private async Task StageTexture2DBatchEditAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath)
    {
        try
        {
            var spec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                replacementPath,
                generateMipmaps: true,
                writeToStreamedResS: null));
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.Width}x{spec.Height} {spec.Format}, {spec.MipCount} mip(s) ({Path.GetFileName(replacementPath)})");
            await _host.Modding.EnqueueBatchEditAndNotifyAsync(
                _host,
                sourcePath,
                serializedEntryName,
                assetType: "Texture2D",
                assetName: item.Name,
                pathId: item.PathID,
                summary: summary,
                operation: new BatchTexture2DEdit(serializedEntryName, item.PathID, spec));
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error staging Texture2D replacement in batch queue", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"Texture2D batch staging failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{Texture2DCopyDialogTitle} Failed", compact);
        }
    }

    private async Task CreateVerifiedTexture2DCopyAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        string replacementPath,
        CancellationToken cancellationToken = default)
    {
        var outputRoot = await _host.PickExportFolderAsync("Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _host.SaveExportFolder(outputRoot);
        _host.UpdateStatus($"Creating verified Texture2D edited copy for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedTexture2DEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementPath,
                outputRoot,
                generateMipmaps: true,
                writeToStreamedResS: null,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: cancellationToken,
                projectRoot: projectRoot,
                assetName: item.Name), cancellationToken);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle,
                result.ContainerSignature,
                result.IsLegacyBundle,
                result.CompressionMode);
            _host.UpdateStatus($"Created verified Texture2D {kind} copy: {result.EditedFilePath}");

            string detail = $"{result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")}";
            string summary = BuildCopyEditSummary(
                header: $"Verified Texture2D {kind} copy created successfully (original source file was not modified).",
                editedFilePath: result.EditedFilePath,
                backupFilePath: result.BackupFilePath,
                sidecarResSPath: result.SidecarResSPath,
                pathIdLine: $"PathID: {result.PathId} ({detail})",
                reEncryptedProfileId: result.ReEncryptedProfileId,
                catalogUpdate: result.CatalogUpdate,
                noCatalogFallbackLine: null);

            await _host.Dialogs.ShowMessageAsync(Texture2DCopyDialogTitle, summary);
            if (_host.OpenAfterExport)
            {
                _host.OpenFolder(result.OutputDirectory);
            }
        }
        catch (OperationCanceledException)
        {
            _host.UpdateStatus("Texture2D copy edit cancelled.");
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Texture2D edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"Texture2D copy edit failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{Texture2DCopyDialogTitle} Failed", compact);
        }
    }

    public async Task EditSelectedMonoBehaviourCopyAsync()
    {
        var item = _host.ResolveSingleSelectedAsset(ClassIDType.MonoBehaviour);
        if (item == null)
        {
            const string msg = "Select a single MonoBehaviour in the Asset List to patch serialized fields into a verified copy.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowMessageAsync(MonoBehaviourCopyDialogTitle, msg);
            return;
        }

        await EditMonoBehaviourCopyForItemAsync(item);
    }

    public async Task EditMonoBehaviourCopyForItemAsync(AssetItem item)
    {
        var sourcePath = ResolveSourcePathWithOptionalSceneFallback(item, allowSceneDependencyFallback: true);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected MonoBehaviour.";
            _host.UpdateStatus(msg);
            await _host.Dialogs.ShowErrorAsync(MonoBehaviourCopyDialogTitle, msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await _host.PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.MonoBehaviour,
                AssetEditCommandKind.ModifyMonoBehaviourField,
                MonoBehaviourCopyDialogTitle))
        {
            return;
        }

        TypeTree? externalTypeTreeForBatch = null;
        MonoBehaviour? resolvedMb = item.Asset as MonoBehaviour
            ?? await Task.Run(() => _host.ResolveAssetForPreview(item)) as MonoBehaviour;

        if (resolvedMb != null)
        {
            bool hasEmbeddedTypeTree = resolvedMb.serializedType?.m_Type?.m_Nodes is { Count: > 0 };
            var (typeTree, parsedValues) = await Task.Run(() => ResolveMonoBehaviourTypeTreeAndValuesForEditor(resolvedMb));
            if (typeTree != null && !hasEmbeddedTypeTree)
            {
                externalTypeTreeForBatch = typeTree;
            }

            if (typeTree != null && parsedValues != null)
            {
                string scriptTitle = _host.ResolveMonoBehaviourScriptTitle(resolvedMb, item, resolvedMb.assetsFile);
                if (_host.IsUiVisible)
                {
                    _host.OpenDockedMonoBehaviourEditor(
                        item,
                        scriptTitle,
                        typeTree,
                        parsedValues,
                        sourcePath,
                        serializedEntryName,
                        externalTypeTreeForBatch);
                    return;
                }

                _host.ShowMonoBehaviourEditorDialog(item.Name, scriptTitle, item.PathID, typeTree, parsedValues);
                return;
            }

            if (typeTree == null)
            {
                const string missingTreeMsg =
                    "This MonoBehaviour does not have an embedded TypeTree schema, so its fields cannot be opened in the visual editor.\n\n" +
                    "Load a matching .tpk or .json schema via Modding -> Load External TypeTree Schema (.tpk / .json)... and try again.";
                _host.UpdateStatus("MonoBehaviour TypeTree schema missing.");
                await _host.Dialogs.ShowMessageAsync(MonoBehaviourCopyDialogTitle, missingTreeMsg);
                return;
            }
        }

        await ApplyMonoBehaviourPatchFileWorkflowAsync(item, sourcePath, serializedEntryName, externalTypeTreeForBatch);
    }

    private async Task ApplyMonoBehaviourPatchFileWorkflowAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        var patchPath = await PickSingleReplacementFileAsync(
            $"Select field patch file (.json or field=value .txt) for MonoBehaviour '{item.Name}' (PathID {item.PathID})",
            new FileTypeFilterSpec("Patch Files (JSON / key=value)", "*.json", "*.txt", "*.cfg", "*.ini"));
        if (patchPath == null)
        {
            return;
        }

        IReadOnlyList<MonoBehaviourFieldPatch> patches;
        try
        {
            patches = EditPatchFiles.ParseMonoBehaviourPatchesFromFile(patchPath);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error parsing MonoBehaviour patch file", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"MonoBehaviour patch parse failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{MonoBehaviourCopyDialogTitle} Failed", compact);
            return;
        }

        var choice = await _host.Modding.AskSaveNowOrQueueAsync(
            _host,
            MonoBehaviourCopyDialogTitle,
            $"MonoBehaviour '{item.Name}' (PathID {item.PathID})",
            $"{patches.Count} field patch(es) from '{Path.GetFileName(patchPath)}'");
        if (choice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (choice == ModEditDispatchChoice.AddToBatchQueue)
        {
            string summary = string.Create(CultureInfo.InvariantCulture, $"{patches.Count} field patch(es)");
            await _host.Modding.EnqueueBatchEditAndNotifyAsync(
                _host,
                sourcePath,
                serializedEntryName,
                assetType: "MonoBehaviour",
                assetName: item.Name,
                pathId: item.PathID,
                summary: summary,
                operation: new BatchMonoBehaviourEdit(serializedEntryName, item.PathID, patches, externalTypeTreeForBatch));
            return;
        }

        await CreateVerifiedMonoBehaviourCopyAsync(item, sourcePath, serializedEntryName, patches);
    }

    private async Task CreateVerifiedMonoBehaviourCopyAsync(
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        CancellationToken cancellationToken = default)
    {
        var outputRoot = await _host.PickExportFolderAsync("Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _host.SaveExportFolder(outputRoot);
        _host.UpdateStatus($"Patching MonoBehaviour fields for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                patches,
                outputRoot,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: cancellationToken,
                projectRoot: projectRoot,
                assetName: item.Name), cancellationToken);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle,
                result.ContainerSignature,
                result.IsLegacyBundle,
                result.CompressionMode);
            _host.UpdateStatus($"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}");

            string summary = BuildCopyEditSummary(
                header: $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).",
                editedFilePath: result.EditedFilePath,
                backupFilePath: result.BackupFilePath,
                sidecarResSPath: null,
                pathIdLine: $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)",
                reEncryptedProfileId: result.ReEncryptedProfileId,
                catalogUpdate: result.CatalogUpdate,
                noCatalogFallbackLine: null);

            await _host.Dialogs.ShowMessageAsync(MonoBehaviourCopyDialogTitle, summary);
            if (_host.OpenAfterExport)
            {
                _host.OpenFolder(result.OutputDirectory);
            }
        }
        catch (OperationCanceledException)
        {
            _host.UpdateStatus("MonoBehaviour field edit cancelled.");
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified MonoBehaviour edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            _host.UpdateStatus($"MonoBehaviour field edit failed: {compact}");
            await _host.Dialogs.ShowErrorAsync($"{MonoBehaviourCopyDialogTitle} Failed", compact);
        }
    }

    public (TypeTree? TypeTree, OrderedDictionary? ParsedValues)
        ResolveMonoBehaviourTypeTreeAndValuesForEditor(MonoBehaviour monoBehaviour)
    {
        TypeTree? typeTree = monoBehaviour.serializedType?.m_Type;
        if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count == 0)
        {
            typeTree = null;
            byte[]? typeHash = monoBehaviour.serializedType?.m_OldTypeHash ?? monoBehaviour.serializedType?.m_TypeTreeHash;
            byte[]? scriptHash = monoBehaviour.serializedType?.m_ScriptID;
            if (_host.AssetsManager.TypeTreeStore.TryGetForType(
                (int)ClassIDType.MonoBehaviour,
                monoBehaviour.version,
                typeHash,
                scriptHash,
                out var externalTree)
                && externalTree.m_Nodes != null
                && externalTree.m_Nodes.Count > 0)
            {
                typeTree = externalTree;
            }
        }

        if (typeTree == null)
        {
            return (null, null);
        }

        try
        {
            var parsed = monoBehaviour.ToType(typeTree);
            return (typeTree, parsed);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to parse MonoBehaviour PathID {monoBehaviour.m_PathID} for visual editor: {ex.Message}");
            return (typeTree, null);
        }
    }

    public static AssetItem? ResolveSingleSelectedAsset(
        IReadOnlyList<AssetItem> selectedAssets,
        AssetItem? fallbackItem,
        ClassIDType expectedType)
    {
        var item = selectedAssets.Count == 1 ? selectedAssets[0] : fallbackItem;
        return item != null && item.Type == expectedType ? item : null;
    }

    public string? ResolveEditableSourceFilePath(AssetItem item)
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
            var resolved = _host.ResolveLazyHandleSourcePath(item.Handle);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return candidate;
    }

    public static string? TryFindMatchingAddressablesCatalog(string sourceFilePath)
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
        }

        return null;
    }

    private string? ResolveSourcePathWithOptionalSceneFallback(AssetItem item, bool allowSceneDependencyFallback)
    {
        string? sourcePath = _host.ResolveEditableSourceFilePath(item);
        if (allowSceneDependencyFallback && (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)))
        {
            string? fallbackSfName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
            string? diskPath = !string.IsNullOrWhiteSpace(fallbackSfName)
                ? _host.ResolveSceneDependencyDiskPath(fallbackSfName)
                : null;
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                sourcePath = diskPath;
            }
        }

        return !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath) ? sourcePath : null;
    }

    private async Task<string?> PickSingleReplacementFileAsync(string title, FileTypeFilterSpec primaryFilter)
    {
        var files = await _host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: title,
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                primaryFilter,
                new FileTypeFilterSpec("All Files", "*")
            }));
        return files.Count == 0 || string.IsNullOrWhiteSpace(files[0]) ? null : files[0];
    }

    private string? ResolveProjectRootForHistory()
    {
        return _host.Modding.ResolveCurrentProjectRootForHistory(_host.ProjectFolderPath, _host.CacheFolderPath);
    }

    private static string BuildCopyEditSummary(
        string header,
        string editedFilePath,
        string backupFilePath,
        string? sidecarResSPath,
        string pathIdLine,
        string? reEncryptedProfileId,
        AddressablesCatalogUpdateResult? catalogUpdate,
        string? noCatalogFallbackLine)
    {
        string sidecarLine = !string.IsNullOrWhiteSpace(sidecarResSPath)
            ? $"\nStreamed .resS: {sidecarResSPath}"
            : string.Empty;
        string reEncryptLine = !string.IsNullOrWhiteSpace(reEncryptedProfileId)
            ? $"\nRe-encrypted with profile: {reEncryptedProfileId}"
            : string.Empty;
        string catalogLine = catalogUpdate != null
            ? $"\nAddressables catalog updated: {catalogUpdate.OutputCatalogPath} (CRC 0x{catalogUpdate.NewCrc32:X8}, {catalogUpdate.NewBundleSize:N0} bytes)"
            : (noCatalogFallbackLine ?? string.Empty);

        return $"{header}\n\n" +
            $"Edited file: {editedFilePath}\n" +
            $"Backup (.bak): {backupFilePath}{sidecarLine}\n" +
            pathIdLine +
            reEncryptLine +
            catalogLine;
    }
}
