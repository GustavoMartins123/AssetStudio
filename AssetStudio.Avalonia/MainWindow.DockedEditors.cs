#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Threading;
using SkiaSharp;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private IReadOnlyList<Scene3DResolvedSurface>? _lastPreviewMeshUnifiedSurfaces;

    // Docked MonoBehaviour Editor state
    private MonoBehaviourEditorViewModel? _dockedMonoBehaviourEditorVm;
    private AssetItem? _dockedMonoBehaviourEditorItem;
    private string? _dockedMonoBehaviourEditorSourcePath;
    private string? _dockedMonoBehaviourEditorSerializedEntryName;
    private TypeTree? _dockedMonoBehaviourExternalTypeTree;

    // Docked Texture2D Editor state
    private Texture2DEditorViewModel? _dockedTexture2DEditorVm;
    private AssetItem? _dockedTexture2DEditorItem;
    private Texture2D? _dockedTexture2DEditorTexture;
    private string? _dockedTexture2DEditorSourcePath;
    private string? _dockedTexture2DEditorSerializedEntryName;
    private CancellationTokenSource? _dockedTexture2DPreviewCts;
    private bool _dockedTexture2DLivePreviewApplied;

    // Docked Mesh Editor state
    private MeshEditorViewModel? _dockedMeshEditorVm;
    private AssetItem? _dockedMeshEditorItem;
    private Mesh? _dockedMeshEditorMesh;
    private string? _dockedMeshEditorSourcePath;
    private string? _dockedMeshEditorSerializedEntryName;
    private IReadOnlyList<Scene3DResolvedSurface>? _dockedMeshEditorOriginalSurfaces;
    private bool _dockedMeshLivePreviewApplied;

    // Docked Scene 3D Transform & Visibility Editor state
    private SceneTransformEditorViewModel? _dockedTransformEditorVm;
    private string? _dockedTransformEditorSourcePath;
    private string? _dockedTransformEditorSerializedEntryName;
    private bool _dockedTransformLivePreviewApplied;
    private Scene3DGizmoMode _preferredScene3DGizmoMode = Scene3DGizmoMode.Translate;
    private Scene3DGizmoSpace _preferredScene3DGizmoSpace = Scene3DGizmoSpace.World;

    internal void UpdateDockedEditorHostVisibility()
    {
        bool anyVisible =
            (DockedMaterialEditorPanel?.IsVisible == true)
            || (DockedMonoBehaviourEditorPanel?.IsVisible == true)
            || (DockedTexture2DEditorPanel?.IsVisible == true)
            || (DockedMeshEditorPanel?.IsVisible == true)
            || (DockedTransformEditorPanel?.IsVisible == true);

        if (DockedMaterialEditorHost != null)
        {
            DockedMaterialEditorHost.IsVisible = anyVisible;
        }
        if (DockedMaterialEditorSplitter != null)
        {
            DockedMaterialEditorSplitter.IsVisible = anyVisible;
        }
    }

    internal void CloseAllDockedEditors(bool restoreLivePreview = true, bool deferHostVisibilityUpdate = false)
    {
        CloseDockedMaterialEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedMonoBehaviourEditor(updateHostVisibility: false);
        CloseDockedTexture2DEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedMeshEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedTransformEditor(restoreLivePreview, updateHostVisibility: false);
        if (!deferHostVisibilityUpdate)
        {
            UpdateDockedEditorHostVisibility();
        }
    }

    private void ShowDockedEditorHost()
    {
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
        {
            RightTabControl.SelectedIndex = 0;
        }
        UpdateDockedEditorHostVisibility();
    }

    // -------------------------------------------------------------------------
    // Docked MonoBehaviour Editor
    // -------------------------------------------------------------------------

    private void OpenDockedMonoBehaviourEditor(
        AssetItem item,
        string scriptTitle,
        TypeTree typeTree,
        System.Collections.Specialized.OrderedDictionary parsedValues,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);

        var editorVm = new MonoBehaviourEditorViewModel(
            item.Name,
            scriptTitle,
            item.PathID,
            typeTree,
            parsedValues)
        {
            IsDockedMode = true
        };

        _dockedMonoBehaviourEditorVm = editorVm;
        _dockedMonoBehaviourEditorItem = item;
        _dockedMonoBehaviourEditorSourcePath = sourcePath;
        _dockedMonoBehaviourEditorSerializedEntryName = serializedEntryName;
        _dockedMonoBehaviourExternalTypeTree = externalTypeTreeForBatch;
        StartAssetEditorHistory(
            Scene3DAssetEditKind.MonoBehaviour,
            editorVm,
            item,
            sourcePath,
            serializedEntryName,
            externalTypeTreeForBatch,
            $"MonoBehaviour '{item.Name}'",
            () => CaptureMonoBehaviourState(editorVm),
            state => ApplyMonoBehaviourState(editorVm, state),
            static () => true);
        editorVm.EditsChanged += OnDockedMonoBehaviourEditsChanged;

        editorVm.RequestClose += OnDockedMonoBehaviourEditorRequestClose;

        if (DockedMonoBehaviourEditorPanel != null)
        {
            DockedMonoBehaviourEditorPanel.DataContext = editorVm;
            DockedMonoBehaviourEditorPanel.IsVisible = true;
        }

        ShowDockedEditorHost();
        StatusStripUpdate($"Editing MonoBehaviour '{item.Name}' fields (docked panel).");
    }

    internal void CloseDockedMonoBehaviourEditor(bool updateHostVisibility = true)
    {
        if (_dockedMonoBehaviourEditorVm != null)
        {
            _dockedMonoBehaviourEditorVm.RequestClose -= OnDockedMonoBehaviourEditorRequestClose;
            _dockedMonoBehaviourEditorVm.EditsChanged -= OnDockedMonoBehaviourEditsChanged;
            var closingMonoBehaviourVm = _dockedMonoBehaviourEditorVm;
            _dockedMonoBehaviourEditorVm = null;
            CloseScene3DSessionAssetEditor(closingMonoBehaviourVm);
        }

        _dockedMonoBehaviourEditorItem = null;
        _dockedMonoBehaviourEditorSourcePath = null;
        _dockedMonoBehaviourEditorSerializedEntryName = null;
        _dockedMonoBehaviourExternalTypeTree = null;

        if (DockedMonoBehaviourEditorPanel != null)
        {
            DockedMonoBehaviourEditorPanel.DataContext = null;
            DockedMonoBehaviourEditorPanel.IsVisible = false;
        }

        if (updateHostVisibility)
        {
            UpdateDockedEditorHostVisibility();
        }
    }

    private void OnDockedMonoBehaviourEditorRequestClose(bool confirmed)
    {
        var vm = _dockedMonoBehaviourEditorVm;
        var item = _dockedMonoBehaviourEditorItem;
        var sourcePath = _dockedMonoBehaviourEditorSourcePath;
        var serializedEntryName = _dockedMonoBehaviourEditorSerializedEntryName;
        var externalTypeTree = _dockedMonoBehaviourExternalTypeTree;

        if (!confirmed
            || vm == null
            || item == null
            || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MonoBehaviourEditorDialogOutcome.Cancelled
            || vm.ConfirmedPatches == null
            || vm.ConfirmedPatches.Count == 0)
        {
            CloseDockedMonoBehaviourEditor();
            return;
        }

        _ = HandleConfirmedDockedMonoBehaviourEditorAsync(
            vm,
            item,
            sourcePath,
            serializedEntryName,
            externalTypeTree);
    }

    private async Task HandleConfirmedDockedMonoBehaviourEditorAsync(
        MonoBehaviourEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        var patches = vm.ConfirmedPatches;
        var sessionEdit = ReferenceEquals(_dockedEditorHistoryOwner, vm) ? _dockedAssetSessionEdit : null;
        if (patches == null || patches.Count == 0)
        {
            CloseDockedMonoBehaviourEditor();
            return;
        }

        if (vm.Outcome == MonoBehaviourEditorDialogOutcome.AddToBatchQueue)
        {
            CloseDockedMonoBehaviourEditor();
            string mbSummary = string.Create(CultureInfo.InvariantCulture, $"{patches.Count} field patch(es)");
            var queuedMonoBehaviour = await EnqueueBatchEditAndNotifyAsync(
                sourcePath,
                serializedEntryName,
                assetType: "MonoBehaviour",
                assetName: item.Name,
                pathId: item.PathID,
                summary: mbSummary,
                operation: new BatchMonoBehaviourEdit(serializedEntryName, item.PathID, patches, externalTypeTreeForBatch),
                replaceExistingSameTarget: sessionEdit != null);
            MarkScene3DSessionEntryQueued(sessionEdit, new[] { queuedMonoBehaviour.Id });
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync(
            "Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Patching MonoBehaviour fields for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                patches,
                outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            CloseDockedMonoBehaviourEditor();
            ForgetScene3DSessionAsset(sessionEdit);

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)" +
                reEncryptLine +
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

    // -------------------------------------------------------------------------
    // Docked Texture2D Editor (with live viewport replacement preview)
    // -------------------------------------------------------------------------

    private void OpenDockedTexture2DEditor(
        AssetItem item,
        Texture2D? resolvedTexture,
        string sourcePath,
        string? serializedEntryName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);

        var editorVm = resolvedTexture != null
            ? new Texture2DEditorViewModel(resolvedTexture, originalThumbnailPngBytes: null, isDockedMode: true)
            : new Texture2DEditorViewModel(item.Name, item.PathID, 0, 0, "Unknown", originalThumbnailPngBytes: null, isDockedMode: true);

        _dockedTexture2DEditorVm = editorVm;
        _dockedTexture2DEditorItem = item;
        _dockedTexture2DEditorTexture = resolvedTexture;
        _dockedTexture2DEditorSourcePath = sourcePath;
        _dockedTexture2DEditorSerializedEntryName = serializedEntryName;
        _dockedTexture2DLivePreviewApplied = false;
        StartAssetEditorHistory(
            Scene3DAssetEditKind.Texture2D,
            editorVm,
            item,
            sourcePath,
            serializedEntryName,
            null,
            $"Texture2D '{editorVm.AssetName}'",
            () => CaptureTextureState(editorVm),
            state => ApplyTextureState(editorVm, state),
            () => editorVm.LivePreviewEnabled);
        editorVm.PropertyChanged += OnDockedTexture2DEditorPropertyChanged;

        editorVm.LivePreviewChanged += OnDockedTexture2DEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedTexture2DEditorRequestClose;

        if (DockedTexture2DEditorPanel != null)
        {
            DockedTexture2DEditorPanel.DataContext = editorVm;
            DockedTexture2DEditorPanel.IsVisible = true;
        }

        ShowDockedEditorHost();
        StatusStripUpdate($"Editing Texture2D '{editorVm.AssetName}' (docked live preview).");

        // Hydrate original thumbnail off the UI thread so Original vs Replacement sit side-by-side.
        if (resolvedTexture != null)
        {
            var cts = new CancellationTokenSource();
            _dockedTexture2DPreviewCts = cts;
            var token = cts.Token;
            _ = Task.Run(() =>
            {
                try
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }
                    using var thumb = LoadTexturePreviewThumbnail(resolvedTexture, 144);
                    byte[]? png = thumb?.Image != null
                        ? MaterialEditorPanel.EncodeDownscaledPng(thumb.Image, 112)
                        : null;
                    if (png is { Length: > 0 } && !token.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!token.IsCancellationRequested && ReferenceEquals(_dockedTexture2DEditorVm, editorVm))
                            {
                                editorVm.SetOriginalThumbnail(png);
                            }
                        });
                    }
                }
                catch
                {
                }
            }, token);
        }
    }

    internal void CloseDockedTexture2DEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        if (_dockedTexture2DPreviewCts != null)
        {
            try { _dockedTexture2DPreviewCts.Cancel(); } catch { }
            _dockedTexture2DPreviewCts.Dispose();
            _dockedTexture2DPreviewCts = null;
        }

        if (_dockedTexture2DEditorVm != null)
        {
            _dockedTexture2DEditorVm.LivePreviewChanged -= OnDockedTexture2DEditorLivePreviewChanged;
            _dockedTexture2DEditorVm.RequestClose -= OnDockedTexture2DEditorRequestClose;
            _dockedTexture2DEditorVm.PropertyChanged -= OnDockedTexture2DEditorPropertyChanged;
            var closingTextureVm = _dockedTexture2DEditorVm;
            _dockedTexture2DEditorVm = null;
            CloseScene3DSessionAssetEditor(closingTextureVm);
        }

        bool shouldRestore = restoreLivePreview && _dockedTexture2DLivePreviewApplied && currentPreviewTexture != null;
        _dockedTexture2DLivePreviewApplied = false;
        _dockedTexture2DEditorItem = null;
        _dockedTexture2DEditorTexture = null;
        _dockedTexture2DEditorSourcePath = null;
        _dockedTexture2DEditorSerializedEntryName = null;

        if (DockedTexture2DEditorPanel != null)
        {
            DockedTexture2DEditorPanel.DataContext = null;
            DockedTexture2DEditorPanel.IsVisible = false;
        }

        if (updateHostVisibility)
        {
            UpdateDockedEditorHostVisibility();
        }

        if (shouldRestore && !IsWindowClosingOrClosed)
        {
            UpdateImagePreview();
        }
    }

    private void OnDockedTexture2DEditorLivePreviewChanged()
    {
        var vm = _dockedTexture2DEditorVm;
        if (vm == null || IsWindowClosingOrClosed)
        {
            return;
        }

        if (TryHandleScene3DSessionAssetChange(vm))
        {
            return;
        }

        if (!vm.LivePreviewEnabled || !vm.HasReplacementImage || string.IsNullOrWhiteSpace(vm.ReplacementFilePath) || !File.Exists(vm.ReplacementFilePath))
        {
            if (_dockedTexture2DLivePreviewApplied)
            {
                _dockedTexture2DLivePreviewApplied = false;
                if (currentPreviewTexture != null)
                {
                    UpdateImagePreview();
                }
            }
            return;
        }

        string filePath = vm.ReplacementFilePath!;
        bool useGpu = useGpuTexturePreview && TextureGLPreview != null;
        var glCaps = TextureGLPreview?.CurrentGlCapabilities ?? default;

        _ = Task.Run(() =>
        {
            try
            {
                using var decoded = SKBitmap.Decode(filePath);
                if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
                {
                    return;
                }

                if (useGpu)
                {
                    var prepared = TextureGLPreviewControl.PrepareGpuImagePayload(decoded, glCaps, CancellationToken.None);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsWindowClosingOrClosed || !ReferenceEquals(_dockedTexture2DEditorVm, vm) || !vm.LivePreviewEnabled)
                        {
                            return;
                        }
                        if (TextureGLPreview != null)
                        {
                            ImagePreviewBox.IsVisible = false;
                            GLPreviewControl.IsVisible = false;
                            TextPreviewBox.IsVisible = false;
                            PreviewLabel.IsVisible = false;
                            TextureGLPreview.IsVisible = true;
                            TextureGLPreview.SetPreparedTexture(prepared);
                            TextureGLPreview.SetChannels(textureChannels);
                            _dockedTexture2DLivePreviewApplied = true;
                            StatusStripUpdate($"Live Texture2D preview: {Path.GetFileName(filePath)} ({decoded.Width}x{decoded.Height}) — toggle Live Preview to compare before/after.");
                        }
                    });
                }
                else
                {
                    var wb = CreateWriteableBitmapFromSKBitmap(decoded);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsWindowClosingOrClosed || !ReferenceEquals(_dockedTexture2DEditorVm, vm) || !vm.LivePreviewEnabled)
                        {
                            wb.Dispose();
                            return;
                        }
                        if (TextureGLPreview != null)
                        {
                            TextureGLPreview.IsVisible = false;
                        }
                        ImagePreviewBox.Source = wb;
                        ImagePreviewBox.IsVisible = true;
                        TextPreviewBox.IsVisible = false;
                        PreviewLabel.IsVisible = false;
                        _dockedTexture2DLivePreviewApplied = true;
                        StatusStripUpdate($"Live Texture2D preview: {Path.GetFileName(filePath)} ({decoded.Width}x{decoded.Height}) — toggle Live Preview to compare before/after.");
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Docked Texture2D live preview decode failed: {ex.Message}");
            }
        });
    }

    private void OnDockedTexture2DEditorRequestClose(bool confirmed)
    {
        var vm = _dockedTexture2DEditorVm;
        var item = _dockedTexture2DEditorItem;
        var sourcePath = _dockedTexture2DEditorSourcePath;
        var serializedEntryName = _dockedTexture2DEditorSerializedEntryName;

        if (!confirmed
            || vm == null
            || item == null
            || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled
            || string.IsNullOrWhiteSpace(vm.ConfirmedReplacementFilePath))
        {
            CloseDockedTexture2DEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedDockedTexture2DEditorAsync(vm, item, sourcePath, serializedEntryName);
    }

    private async Task HandleConfirmedDockedTexture2DEditorAsync(
        Texture2DEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName)
    {
        string replacementFile = vm.ConfirmedReplacementFilePath!;
        bool generateMipmaps = vm.GenerateMipmaps;
        var sessionEdit = ReferenceEquals(_dockedEditorHistoryOwner, vm) ? _dockedAssetSessionEdit : null;

        if (vm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            try
            {
                var spec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                    replacementFile,
                    generateMipmaps: generateMipmaps,
                    writeToStreamedResS: null));
                CloseDockedTexture2DEditor(restoreLivePreview: true);

                string texSummary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{spec.Width}x{spec.Height} {spec.Format}, {spec.MipCount} mip(s) ({Path.GetFileName(replacementFile)})");
                var queuedTexture = await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "Texture2D",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: texSummary,
                    operation: new BatchTexture2DEdit(serializedEntryName, item.PathID, spec),
                    replaceExistingSameTarget: sessionEdit != null);
                MarkScene3DSessionEntryQueued(sessionEdit, new[] { queuedTexture.Id });
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging Texture2D replacement in batch queue", ex);
                StatusStripUpdate($"Texture2D batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync(
            "Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified Texture2D edited copy for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedTexture2DEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFile,
                outputRoot,
                generateMipmaps: generateMipmaps,
                writeToStreamedResS: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            CloseDockedTexture2DEditor(restoreLivePreview: true);
            ForgetScene3DSessionAsset(sessionEdit);

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified Texture2D {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Texture2D {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                reEncryptLine +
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

    // -------------------------------------------------------------------------
    // Docked Mesh Editor (with live 3D glTF/GLB replacement preview)
    // -------------------------------------------------------------------------

    private void OpenDockedMeshEditor(
        AssetItem item,
        Mesh? resolvedMesh,
        string sourcePath,
        string? serializedEntryName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);

        resolvedMesh?.EnsureProcessed();
        var editorVm = resolvedMesh != null
            ? new MeshEditorViewModel(resolvedMesh, isDockedMode: true)
            : new MeshEditorViewModel(item.Name, item.PathID, 0, 0, 0, isDockedMode: true);

        _dockedMeshEditorVm = editorVm;
        _dockedMeshEditorItem = item;
        _dockedMeshEditorMesh = resolvedMesh;
        _dockedMeshEditorSourcePath = sourcePath;
        _dockedMeshEditorSerializedEntryName = serializedEntryName;
        _dockedMeshEditorOriginalSurfaces = _lastPreviewMeshUnifiedSurfaces;
        _dockedMeshLivePreviewApplied = false;
        StartAssetEditorHistory(
            Scene3DAssetEditKind.Mesh,
            editorVm,
            item,
            sourcePath,
            serializedEntryName,
            null,
            $"Mesh '{editorVm.AssetName}'",
            () => CaptureMeshState(editorVm),
            state => ApplyMeshState(editorVm, state),
            () => editorVm.LivePreviewEnabled);

        editorVm.LivePreviewChanged += OnDockedMeshEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedMeshEditorRequestClose;

        if (DockedMeshEditorPanel != null)
        {
            DockedMeshEditorPanel.DataContext = editorVm;
            DockedMeshEditorPanel.IsVisible = true;
        }

        ShowDockedEditorHost();
        StatusStripUpdate($"Editing Mesh '{editorVm.AssetName}' (docked live 3D preview).");
    }

    internal void CloseDockedMeshEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        if (_dockedMeshEditorVm != null)
        {
            _dockedMeshEditorVm.LivePreviewChanged -= OnDockedMeshEditorLivePreviewChanged;
            _dockedMeshEditorVm.RequestClose -= OnDockedMeshEditorRequestClose;
            var closingMeshVm = _dockedMeshEditorVm;
            _dockedMeshEditorVm = null;
            CloseScene3DSessionAssetEditor(closingMeshVm);
        }

        var itemToRestore = _dockedMeshEditorItem;
        var meshToRestore = _dockedMeshEditorMesh;
        bool shouldRestore = restoreLivePreview && _dockedMeshLivePreviewApplied && itemToRestore != null && meshToRestore != null;

        _dockedMeshLivePreviewApplied = false;
        _dockedMeshEditorItem = null;
        _dockedMeshEditorMesh = null;
        _dockedMeshEditorSourcePath = null;
        _dockedMeshEditorSerializedEntryName = null;
        _dockedMeshEditorOriginalSurfaces = null;

        if (DockedMeshEditorPanel != null)
        {
            DockedMeshEditorPanel.DataContext = null;
            DockedMeshEditorPanel.IsVisible = false;
        }

        if (updateHostVisibility)
        {
            UpdateDockedEditorHostVisibility();
        }

        if (shouldRestore && !IsWindowClosingOrClosed)
        {
            PreviewMesh(itemToRestore!, meshToRestore!, rebuildCandidateControls: false, preferModelGroup: false);
        }
    }

    private void OnDockedMeshEditorLivePreviewChanged()
    {
        var vm = _dockedMeshEditorVm;
        if (vm == null || IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        if (TryHandleScene3DSessionAssetChange(vm))
        {
            return;
        }

        if (!vm.LivePreviewEnabled || vm.ReplacementSpec == null)
        {
            if (_dockedMeshLivePreviewApplied && _dockedMeshEditorItem != null && _dockedMeshEditorMesh != null)
            {
                _dockedMeshLivePreviewApplied = false;
                PreviewMesh(_dockedMeshEditorItem, _dockedMeshEditorMesh, rebuildCandidateControls: false, preferModelGroup: false);
            }
            return;
        }

        var spec = vm.ReplacementSpec;
        var surfaces = _dockedMeshEditorOriginalSurfaces;
        string title = vm.AssetName;
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildFromReplacementSpec(spec, title, surfaces);

        GLPreviewControl.LoadUnifiedAssetScene(snapshot, preserveCamera: _dockedMeshLivePreviewApplied);
        GLPreviewControl.IsVisible = true;
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        _dockedMeshLivePreviewApplied = true;

        if (snapshot.UniqueTextureCount > 0)
        {
            _ = Task.Run(() => StreamSnapshotTexturesToGpu(
                snapshot,
                shouldCancel: () => IsWindowClosingOrClosed || !ReferenceEquals(_dockedMeshEditorVm, vm)));
        }

        StatusStripUpdate($"Live Mesh preview: {vm.ReplacementFileName} ({vm.ReplacementStatsSummary}) — toggle Live Preview to compare before/after.");
    }

    private void OnDockedMeshEditorRequestClose(bool confirmed)
    {
        var vm = _dockedMeshEditorVm;
        var item = _dockedMeshEditorItem;
        var sourcePath = _dockedMeshEditorSourcePath;
        var serializedEntryName = _dockedMeshEditorSerializedEntryName;

        if (!confirmed
            || vm == null
            || item == null
            || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled
            || vm.ConfirmedSpec == null
            || string.IsNullOrWhiteSpace(vm.ConfirmedReplacementFilePath))
        {
            CloseDockedMeshEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedDockedMeshEditorAsync(vm, item, sourcePath, serializedEntryName);
    }

    private async Task HandleConfirmedDockedMeshEditorAsync(
        MeshEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName)
    {
        var spec = vm.ConfirmedSpec!;
        string replacementPath = vm.ConfirmedReplacementFilePath!;
        var sessionEdit = ReferenceEquals(_dockedEditorHistoryOwner, vm) ? _dockedAssetSessionEdit : null;

        if (vm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            CloseDockedMeshEditor(restoreLivePreview: true);
            string meshSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(replacementPath)})");
            var queuedMesh = await EnqueueBatchEditAndNotifyAsync(
                sourcePath,
                serializedEntryName,
                assetType: "Mesh",
                assetName: item.Name,
                pathId: item.PathID,
                summary: meshSummary,
                operation: new BatchMeshEdit(serializedEntryName, item.PathID, spec),
                replaceExistingSameTarget: sessionEdit != null);
            MarkScene3DSessionEntryQueued(sessionEdit, new[] { queuedMesh.Id });
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync(
            "Select destination folder for verified Mesh edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Reimporting edited glTF/GLB into Mesh '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMeshEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementPath,
                outputRoot,
                meshIndex: 0,
                mergeAllMeshes: false,
                writeToStreamedResS: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                projectRoot: projectRoot,
                assetName: item.Name));

            CloseDockedMeshEditor(restoreLivePreview: true);
            ForgetScene3DSessionAsset(sessionEdit);

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified Mesh {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Mesh {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.VertexCount:N0} vertices, {result.TriangleCount:N0} triangles, {result.SubMeshCount} submesh(es), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                reEncryptLine +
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

    // -------------------------------------------------------------------------
    // Docked Scene 3D Transform & Visibility Editor
    // -------------------------------------------------------------------------

    private void OnScene3DEditTransformRequested(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null)
        {
            return;
        }

        _ = EditScene3DTransformAsync(item);
    }

    private async Task EditScene3DTransformAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        int requestVersion = ++_scene3DTransformEditRequestVersion;

        StatusStripUpdate($"Resolving Transform for '{item.Name}'...");

        // Zero-I/O lookup first: avoid calling ResolveScene3DAssetItemAsync which forces LoadFilesForPreview
        // and WaitForAssetsFileLoaded(5000ms) for the entire scene file just to edit one Transform.
        var goItem = ResolveScene3DAssetItem(
            item.SourceFileName,
            item.GameObjectPathId,
            ClassIDType.GameObject,
            item.Name);

        string? sourcePath = goItem != null ? ResolveEditableSourceFilePath(goItem) : null;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string? fallbackSfName = goItem?.SourceFile?.fileName ?? goItem?.Handle?.SerializedFileName ?? item.SourceFileName;
            if (!string.IsNullOrWhiteSpace(fallbackSfName))
            {
                string? diskPath = ResolveSceneDependencyDiskPath(fallbackSfName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    sourcePath = diskPath;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string msg = goItem == null
                ? $"Could not locate GameObject '{item.Name}' (PathID {item.GameObjectPathId}) or its scene file on disk for Transform editing."
                : "Could not locate the source file on disk for the selected GameObject.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit Transform & Visibility", msg);
            return;
        }

        string? serializedEntryName = goItem?.SourceFile?.fileName ?? goItem?.Handle?.SerializedFileName ?? item.SourceFileName;
        string? projectRootForReader = assetsManager.ProjectRoot ?? ResolveCurrentProjectRootForHistory();
        string? specifyUnityVer = assetsManager.SpecifyUnityVersion;
        var externalTypeTrees = assetsManager.TypeTreeStore;

        var resolvedTuple = await Task.Run(() =>
        {
            string objectNameResolved = item.Name;
            long goPathIdResolved = item.GameObjectPathId;
            long trPathIdResolved = 0L;
            bool isActiveResolved = item.IsActive;
            int layerResolved = item.Layer;
            var initPosResolved = System.Numerics.Vector3.Zero;
            var initRotResolved = System.Numerics.Quaternion.Identity;
            var initScaleResolved = System.Numerics.Vector3.One;
            bool hasRealTransform = false;
            System.Numerics.Matrix4x4? resolvedParentWorldLH = null;

            // Targeted O(depth) resolution when the SerializedFile is already in memory:
            // materialize ONLY the target GameObject, its single Transform, and its direct m_Father chain
            // instead of loading all 30,000+ objects in the entire scene file!
            GameObject? go = goItem?.Asset as GameObject;
            if (go == null && goItem?.SourceFile != null && goItem.SourceFile.TryGetObject(item.GameObjectPathId, out var existingGoObj))
            {
                go = existingGoObj as GameObject;
            }
            if (go == null && goItem?.Handle?.SourceFile != null)
            {
                go = ResolveAssetForPreview(goItem) as GameObject;
            }

            if (go != null)
            {
                goPathIdResolved = go.m_PathID;
                if (!string.IsNullOrWhiteSpace(go.m_Name)) objectNameResolved = go.m_Name;
                isActiveResolved = go.m_IsActive;
                layerResolved = go.m_Layer;

                var tr = ResolveGameObjectTransformTargeted(go);
                if (tr != null)
                {
                    trPathIdResolved = tr.m_PathID;
                    initPosResolved = new System.Numerics.Vector3(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
                    initRotResolved = new System.Numerics.Quaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
                    initScaleResolved = new System.Numerics.Vector3(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z);
                    hasRealTransform = true;
                    resolvedParentWorldLH = ResolveTransformParentWorldTargeted(tr);
                }
            }

            // Streaming / lazy Scene 3D fallback: ephemerally read the target GameObject, its Transform, and its
            // full m_Father ancestor chain directly from disk so TransformPathId and local/parent matrices are ALWAYS real!
            bool needsEphemeralRead = !hasRealTransform
                || trPathIdResolved == 0L
                || !resolvedParentWorldLH.HasValue;
            if (needsEphemeralRead && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                using var scope = Scene3DEphemeralBundleReader.Open(
                    sourcePath,
                    projectRoot: projectRootForReader,
                    specifyUnityVersion: specifyUnityVer,
                    externalTypeTreeStore: externalTypeTrees,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: true);
                if (scope != null)
                {
                    var ephGo = scope.MaterializeObject<GameObject>(serializedEntryName, item.GameObjectPathId, cacheInSerializedFile: true);
                    if (ephGo != null)
                    {
                        goPathIdResolved = ephGo.m_PathID;
                        if (!string.IsNullOrWhiteSpace(ephGo.m_Name)) objectNameResolved = ephGo.m_Name;
                        isActiveResolved = ephGo.m_IsActive;
                        layerResolved = ephGo.m_Layer;

                        Transform? ephTr = null;
                        if (ephGo.m_Components != null)
                        {
                            for (int c = 0; c < ephGo.m_Components.Length; c++)
                            {
                                var compPtr = ephGo.m_Components[c];
                                if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0) continue;
                                var compObj = scope.MaterializeObject(serializedEntryName, compPtr.m_PathID, cacheInSerializedFile: true);
                                if (compObj is Transform foundEphTr)
                                {
                                    ephTr = foundEphTr;
                                    break;
                                }
                            }
                        }

                        if (ephTr != null)
                        {
                            trPathIdResolved = ephTr.m_PathID;
                            initPosResolved = new System.Numerics.Vector3(ephTr.m_LocalPosition.X, ephTr.m_LocalPosition.Y, ephTr.m_LocalPosition.Z);
                            initRotResolved = new System.Numerics.Quaternion(ephTr.m_LocalRotation.X, ephTr.m_LocalRotation.Y, ephTr.m_LocalRotation.Z, ephTr.m_LocalRotation.W);
                            initScaleResolved = new System.Numerics.Vector3(ephTr.m_LocalScale.X, ephTr.m_LocalScale.Y, ephTr.m_LocalScale.Z);
                            hasRealTransform = true;

                            // Walk ancestor m_Father transforms ephemerally
                            var chain = new List<Transform>();
                            var visitedIds = new HashSet<long> { ephTr.m_PathID };
                            var fatherPtr = ephTr.m_Father;
                            int guard = 0;
                            while (fatherPtr != null && !fatherPtr.IsNull && fatherPtr.m_FileID == 0 && guard++ < 64 && visitedIds.Add(fatherPtr.m_PathID))
                            {
                                var parentTr = scope.MaterializeObject<Transform>(serializedEntryName, fatherPtr.m_PathID, cacheInSerializedFile: true);
                                if (parentTr == null) break;
                                chain.Add(parentTr);
                                fatherPtr = parentTr.m_Father;
                            }

                            var accumParent = System.Numerics.Matrix4x4.Identity;
                            for (int p = 0; p < chain.Count; p++)
                            {
                                var pt = chain[p];
                                var localMat = Scene3DGizmoMath.BuildUnityLocalMatrixLH(
                                    new System.Numerics.Vector3(pt.m_LocalPosition.X, pt.m_LocalPosition.Y, pt.m_LocalPosition.Z),
                                    new System.Numerics.Quaternion(pt.m_LocalRotation.X, pt.m_LocalRotation.Y, pt.m_LocalRotation.Z, pt.m_LocalRotation.W),
                                    new System.Numerics.Vector3(pt.m_LocalScale.X, pt.m_LocalScale.Y, pt.m_LocalScale.Z));
                                accumParent *= localMat;
                            }
                            resolvedParentWorldLH = accumParent;
                        }
                    }
                }
            }

            if (!hasRealTransform)
            {
                Scene3DGizmoMath.TryDecomposeRightHandedToUnityLocalTrs(
                    item.WorldMatrix,
                    out initPosResolved,
                    out initRotResolved,
                    out initScaleResolved);
            }

            // Guarantee mathematical alignment with item.WorldMatrix so opening the Transform editor or dragging
            // the 3D gizmo NEVER teleports the object from its true visible position in Scene 3D!
            var anchoredParentWorldLH = Scene3DGizmoMath.AnchorParentWorldMatrixLH(
                item.WorldMatrix,
                initPosResolved,
                initRotResolved,
                initScaleResolved,
                resolvedParentWorldLH);

            return (
                ObjectName: objectNameResolved,
                GoPathId: goPathIdResolved,
                TrPathId: trPathIdResolved,
                InitPos: initPosResolved,
                InitRot: initRotResolved,
                InitScale: initScaleResolved,
                IsActive: isActiveResolved,
                Layer: layerResolved,
                ParentWorldLH: anchoredParentWorldLH);
        });

        if (IsWindowClosingOrClosed || resolvedTuple.GoPathId == 0 || requestVersion != _scene3DTransformEditRequestVersion)
        {
            return;
        }

        string sfKey = !string.IsNullOrWhiteSpace(item.SourceFileName) ? item.SourceFileName : (serializedEntryName ?? string.Empty);

        OpenDockedTransformEditor(
            resolvedTuple.ObjectName,
            sfKey,
            resolvedTuple.GoPathId,
            resolvedTuple.TrPathId,
            resolvedTuple.InitPos,
            resolvedTuple.InitRot,
            resolvedTuple.InitScale,
            resolvedTuple.IsActive,
            resolvedTuple.Layer,
            resolvedTuple.ParentWorldLH,
            sourcePath,
            serializedEntryName);
    }

    private void OpenDockedTransformEditor(
        string objectName,
        string sourceFileName,
        long gameObjectPathId,
        long transformPathId,
        System.Numerics.Vector3 initialLocalPos,
        System.Numerics.Quaternion initialLocalRot,
        System.Numerics.Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer,
        System.Numerics.Matrix4x4 parentWorldMatrixLH,
        string sourcePath,
        string? serializedEntryName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);

        var vm = new SceneTransformEditorViewModel(
            objectName: objectName,
            sourceFileName: sourceFileName,
            gameObjectPathId: gameObjectPathId,
            transformPathId: transformPathId,
            initialLocalPos: initialLocalPos,
            initialLocalRot: initialLocalRot,
            initialLocalScale: initialLocalScale,
            initialIsActive: initialIsActive,
            initialLayer: initialLayer,
            parentWorldMatrixLH: parentWorldMatrixLH)
        {
            GizmoMode = _preferredScene3DGizmoMode,
            GizmoSpace = _preferredScene3DGizmoSpace
        };

        _dockedTransformEditorVm = vm;
        _dockedTransformEditorSourcePath = sourcePath;
        _dockedTransformEditorSerializedEntryName = serializedEntryName;
        _dockedTransformLivePreviewApplied = false;
        AttachScene3DSessionToTransformEditor(
            vm,
            sourcePath,
            serializedEntryName,
            initialLocalPos,
            initialLocalRot,
            initialLocalScale,
            initialIsActive,
            initialLayer);

        vm.LivePreviewChanged += OnDockedTransformEditorLivePreviewChanged;
        vm.GizmoStateChanged += SyncDockedTransformGizmo;
        vm.RequestClose += OnDockedTransformEditorRequestClose;

        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DGizmoTransformUpdated += OnScene3DGizmoTransformUpdated;
            GLPreviewControl.Scene3DGizmoModeShortcutRequested += OnScene3DGizmoModeShortcutRequested;
            GLPreviewControl.Scene3DGizmoSpaceToggleRequested += OnScene3DGizmoSpaceToggleRequested;
        }

        if (DockedTransformEditorPanel != null)
        {
            DockedTransformEditorPanel.DataContext = vm;
            DockedTransformEditorPanel.IsVisible = true;
        }

        ShowDockedEditorHost();
        SyncDockedTransformGizmo();
        StatusStripUpdate($"Editing Transform & Visibility for '{objectName}' (drag XYZ gizmo in 3D or edit values).");
    }

    private void SyncDockedTransformGizmo()
    {
        var vm = _dockedTransformEditorVm;
        if (vm == null || GLPreviewControl == null || IsWindowClosingOrClosed)
        {
            return;
        }

        if (!vm.CanEditTransform)
        {
            GLPreviewControl.DisableTransformGizmo();
            ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: false, vm.GizmoSpace);
            return;
        }

        _preferredScene3DGizmoMode = vm.GizmoMode;
        _preferredScene3DGizmoSpace = vm.GizmoSpace;
        ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: true, vm.GizmoSpace);

        var worldRh = vm.ComputeLiveWorldMatrixRH();
        GLPreviewControl.SetTransformGizmoState(
            enabled: true,
            mode: vm.GizmoMode,
            space: vm.GizmoSpace,
            liveWorldMatrixRH: worldRh,
            parentWorldMatrixLH: vm.ParentWorldMatrixLH,
            localPos: vm.CurrentLocalPosition,
            localRot: vm.CurrentLocalRotation,
            localScale: vm.CurrentLocalScale);
    }

    private void OnScene3DGizmoTransformUpdated(
        System.Numerics.Vector3 localPos,
        System.Numerics.Quaternion localRot,
        System.Numerics.Vector3 localScale)
    {
        var vm = _dockedTransformEditorVm;
        if (vm == null || IsWindowClosingOrClosed)
        {
            return;
        }

        vm.ApplyFromGizmo(localPos, localRot, localScale);
    }

    private void OnScene3DGizmoModeShortcutRequested(Scene3DGizmoMode mode)
    {
        if (_dockedTransformEditorVm != null && !IsWindowClosingOrClosed)
        {
            _dockedTransformEditorVm.GizmoMode = mode;
        }
    }

    private void OnScene3DGizmoSpaceToggleRequested()
    {
        if (_dockedTransformEditorVm != null && !IsWindowClosingOrClosed)
        {
            _dockedTransformEditorVm.ToggleGizmoSpaceCommand.Execute();
        }
    }

    private void OnScene3DGizmoSpaceChangedRequested(Scene3DGizmoSpace space)
    {
        _preferredScene3DGizmoSpace = space;
        if (_dockedTransformEditorVm != null && !IsWindowClosingOrClosed)
        {
            _dockedTransformEditorVm.GizmoSpace = space;
        }
    }

    internal void CloseDockedTransformEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        var sessionEdit = _dockedTransformSessionEdit;
        _dockedTransformSessionEdit = null;
        if (_dockedTransformEditorVm != null)
        {
            _preferredScene3DGizmoMode = _dockedTransformEditorVm.GizmoMode;
            _preferredScene3DGizmoSpace = _dockedTransformEditorVm.GizmoSpace;
            _dockedTransformEditorVm.LivePreviewChanged -= OnDockedTransformEditorLivePreviewChanged;
            _dockedTransformEditorVm.GizmoStateChanged -= SyncDockedTransformGizmo;
            _dockedTransformEditorVm.RequestClose -= OnDockedTransformEditorRequestClose;
            _dockedTransformEditorVm = null;
        }

        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DGizmoTransformUpdated -= OnScene3DGizmoTransformUpdated;
            GLPreviewControl.Scene3DGizmoModeShortcutRequested -= OnScene3DGizmoModeShortcutRequested;
            GLPreviewControl.Scene3DGizmoSpaceToggleRequested -= OnScene3DGizmoSpaceToggleRequested;
            GLPreviewControl.DisableTransformGizmo();
        }
        ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: false, _preferredScene3DGizmoSpace);

        bool shouldRestore = restoreLivePreview && _dockedTransformLivePreviewApplied;
        _dockedTransformLivePreviewApplied = false;
        _dockedTransformEditorSourcePath = null;
        _dockedTransformEditorSerializedEntryName = null;

        if (DockedTransformEditorPanel != null)
        {
            DockedTransformEditorPanel.DataContext = null;
            DockedTransformEditorPanel.IsVisible = false;
        }

        if (updateHostVisibility)
        {
            UpdateDockedEditorHostVisibility();
        }

        if (sessionEdit != null)
        {
            if (!IsWindowClosingOrClosed)
            {
                SyncScene3DSessionTransformRenderer(sessionEdit);
            }
            return;
        }

        if (shouldRestore && !IsWindowClosingOrClosed)
        {
            GLPreviewControl?.ClearScene3DLiveTransformOverrides();
        }
    }

    internal Transform? ResolveGameObjectTransformTargeted(GameObject go)
    {
        if (go == null)
        {
            return null;
        }

        if (go.m_Transform != null)
        {
            return go.m_Transform;
        }

        if (go.m_Components == null)
        {
            return null;
        }

        var sf = go.assetsFile;
        for (int c = 0; c < go.m_Components.Length; c++)
        {
            var ptr = go.m_Components[c];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            if (ptr.TryGet(out var loadedComp) && loadedComp is Transform loadedTr)
            {
                go.m_Transform = loadedTr;
                return loadedTr;
            }

            if (ptr.m_FileID == 0 && sf != null && TryMaterializeSingleObjectFromSerializedFile<Transform>(sf, ptr.m_PathID, out var materializedTr) && materializedTr != null)
            {
                go.m_Transform = materializedTr;
                return materializedTr;
            }
        }

        return null;
    }

    internal System.Numerics.Matrix4x4? ResolveTransformParentWorldTargeted(Transform tr)
    {
        if (tr.m_Father == null || tr.m_Father.IsNull)
        {
            return System.Numerics.Matrix4x4.Identity;
        }

        var chain = new List<Transform>(8);
        var visited = new HashSet<long> { tr.m_PathID };
        var fatherPtr = tr.m_Father;
        var currentSf = tr.assetsFile;
        int guard = 0;

        while (fatherPtr != null && !fatherPtr.IsNull && guard++ < 64 && visited.Add(fatherPtr.m_PathID))
        {
            Transform? parentTr = null;
            if (!fatherPtr.TryGet(out parentTr) || parentTr == null)
            {
                if (fatherPtr.m_FileID == 0 && currentSf != null)
                {
                    TryMaterializeSingleObjectFromSerializedFile(currentSf, fatherPtr.m_PathID, out parentTr);
                }
            }

            if (parentTr == null)
            {
                return null;
            }

            chain.Add(parentTr);
            currentSf = parentTr.assetsFile ?? currentSf;
            fatherPtr = parentTr.m_Father;
        }

        var accum = System.Numerics.Matrix4x4.Identity;
        for (int i = 0; i < chain.Count; i++)
        {
            var pt = chain[i];
            accum *= Scene3DGizmoMath.BuildUnityLocalMatrixLH(
                new System.Numerics.Vector3(pt.m_LocalPosition.X, pt.m_LocalPosition.Y, pt.m_LocalPosition.Z),
                new System.Numerics.Quaternion(pt.m_LocalRotation.X, pt.m_LocalRotation.Y, pt.m_LocalRotation.Z, pt.m_LocalRotation.W),
                new System.Numerics.Vector3(pt.m_LocalScale.X, pt.m_LocalScale.Y, pt.m_LocalScale.Z));
        }

        return accum;
    }

    internal bool TryMaterializeSingleObjectFromSerializedFile<T>(SerializedFile sf, long pathId, out T? resolved)
        where T : AssetStudio.Object
    {
        resolved = null;
        if (sf == null || pathId == 0)
        {
            return false;
        }

        if (sf.TryGetObject(pathId, out var existing) && existing is T existingTyped)
        {
            resolved = existingTyped;
            return true;
        }

        if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
        {
            var classId = (ClassIDType)info.classID;
            if (typeof(T) == typeof(Transform) && classId is not (ClassIDType.Transform or ClassIDType.RectTransform))
            {
                return false;
            }
            if (typeof(T) == typeof(MonoBehaviour) && classId != ClassIDType.MonoBehaviour)
            {
                return false;
            }
        }

        var handle = TryFindIndexedHandle(sf.fileName, pathId);
        if (handle != null)
        {
            handle.SourceFile ??= sf;
            try
            {
                var obj = assetsManager.ResolveHandle(handle);
                if (obj is T typed)
                {
                    resolved = typed;
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private void OnDockedTransformEditorLivePreviewChanged()
    {
        var vm = _dockedTransformEditorVm;
        if (vm == null || IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        if (TryHandleScene3DSessionTransformLivePreview(vm))
        {
            return;
        }

        if (!vm.LivePreviewEnabled)
        {
            if (_dockedTransformLivePreviewApplied)
            {
                _dockedTransformLivePreviewApplied = false;
                GLPreviewControl.ClearScene3DLiveTransformOverrides();
            }
            SyncDockedTransformGizmo();
            return;
        }

        var worldRh = vm.ComputeLiveWorldMatrixRH();
        GLPreviewControl.ApplyScene3DLiveTransformOverride(new Scene3DLiveTransformOverride(
            vm.SourceFileName,
            vm.GameObjectPathId,
            worldRh,
            vm.EffectiveLiveIsActive));
        _dockedTransformLivePreviewApplied = true;
        SyncDockedTransformGizmo();
    }

    private void OnDockedTransformEditorRequestClose(bool confirmed)
    {
        var vm = _dockedTransformEditorVm;
        var sourcePath = _dockedTransformEditorSourcePath;
        var serializedEntryName = _dockedTransformEditorSerializedEntryName;

        if (!confirmed
            || vm == null
            || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == SceneTransformEditorOutcome.Cancelled
            || (vm.ConfirmedTransformSpec == null && vm.ConfirmedGameObjectSpec == null))
        {
            CloseDockedTransformEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedDockedTransformEditorAsync(vm, sourcePath, serializedEntryName);
    }

    private async Task HandleConfirmedDockedTransformEditorAsync(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName)
    {
        var trSpec = vm.ConfirmedTransformSpec;
        var goSpec = vm.ConfirmedGameObjectSpec;
        var sessionEdit = _dockedTransformSessionEdit;
        string? projectRoot = ResolveCurrentProjectRootForHistory();
        string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);

        if (vm.Outcome == SceneTransformEditorOutcome.AddToBatchQueue)
        {
            int added = 0;
            var queuedIds = new List<string>(2);
            if (trSpec != null && vm.TransformPathId != 0)
            {
                queuedIds.Add(ModBatchQueueService.Default.Enqueue(ModBatchQueuedItem.Create(
                    sourceFilePath: sourcePath,
                    serializedEntryName: serializedEntryName,
                    assetType: "Transform",
                    assetName: vm.ObjectName,
                    pathId: vm.TransformPathId,
                    summary: DescribeTransformSpecSummary(trSpec),
                    operation: new BatchTransformEdit(serializedEntryName, vm.TransformPathId, trSpec),
                    projectRoot: projectRoot,
                    catalogPath: catalogPath), replaceExistingSameTarget: sessionEdit != null).Id);
                added++;
            }

            if (goSpec != null && vm.GameObjectPathId != 0)
            {
                queuedIds.Add(ModBatchQueueService.Default.Enqueue(ModBatchQueuedItem.Create(
                    sourceFilePath: sourcePath,
                    serializedEntryName: serializedEntryName,
                    assetType: "GameObject",
                    assetName: vm.ObjectName,
                    pathId: vm.GameObjectPathId,
                    summary: DescribeGameObjectSpecSummary(goSpec),
                    operation: new BatchGameObjectEdit(serializedEntryName, vm.GameObjectPathId, goSpec),
                    projectRoot: projectRoot,
                    catalogPath: catalogPath), replaceExistingSameTarget: sessionEdit != null).Id);
                added++;
            }

            CloseDockedTransformEditor(restoreLivePreview: true);
            MarkScene3DSessionEntryQueued(sessionEdit, queuedIds);

            int totalQueued = ModBatchQueueService.Default.Count;
            int distinctFiles = ModBatchQueueService.Default.GroupBySourceFile().Count;
            StatusStripUpdate($"Queued {added} Transform/GameObject edit(s) for '{vm.ObjectName}' ({totalQueued} total across {distinctFiles} file(s)).");

            if (IsVisible)
            {
                bool openHub = await MessageBox.ShowConfirmationAsync(
                    this,
                    $"Staged {added} edit(s) for '{vm.ObjectName}' in the Batch Queue.\n\n" +
                    $"Queue total: {totalQueued} edit(s) across {distinctFiles} file(s).\n\n" +
                    "Open Modding Hub now to review or execute the Batch Queue?",
                    title: "Added to Batch Queue",
                    confirmLabel: "Open Modding Hub",
                    cancelLabel: "Keep Editing");

                if (openHub)
                {
                    await OpenModdingHubCommandHandlerAsync(initialTabIndex: 2);
                }
            }
            return;
        }

        // SaveImmediate — execute via an isolated ModBatchQueueService so Transform + GameObject
        // edits inside the same scene file/bundle repack cleanly together in a single pass!
        var outputRoot = await PickExportFolderDialogAsync(
            "Select destination folder for verified Transform/GameObject edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Saving verified Transform/GameObject edited copy for '{vm.ObjectName}'...");

        try
        {
            var batchResult = await Task.Run(() =>
            {
                var localQueue = new ModBatchQueueService();
                if (trSpec != null && vm.TransformPathId != 0)
                {
                    localQueue.Enqueue(ModBatchQueuedItem.Create(
                        sourceFilePath: sourcePath,
                        serializedEntryName: serializedEntryName,
                        assetType: "Transform",
                        assetName: vm.ObjectName,
                        pathId: vm.TransformPathId,
                        summary: DescribeTransformSpecSummary(trSpec),
                        operation: new BatchTransformEdit(serializedEntryName, vm.TransformPathId, trSpec),
                        projectRoot: projectRoot,
                        catalogPath: catalogPath));
                }

                if (goSpec != null && vm.GameObjectPathId != 0)
                {
                    localQueue.Enqueue(ModBatchQueuedItem.Create(
                        sourceFilePath: sourcePath,
                        serializedEntryName: serializedEntryName,
                        assetType: "GameObject",
                        assetName: vm.ObjectName,
                        pathId: vm.GameObjectPathId,
                        summary: DescribeGameObjectSpecSummary(goSpec),
                        operation: new BatchGameObjectEdit(serializedEntryName, vm.GameObjectPathId, goSpec),
                        projectRoot: projectRoot,
                        catalogPath: catalogPath));
                }

                return localQueue.ExecuteQueue(
                    outputRootDirectory: outputRoot,
                    compression: UnityFsCompressionMode.Lz4HC,
                    clearQueueOnSuccess: true,
                    historyStore: ModHistoryStore.Default,
                    cancellationToken: CancellationToken.None);
            });

            CloseDockedTransformEditor(restoreLivePreview: true);
            ForgetScene3DSessionTransform(sessionEdit);

            StatusStripUpdate($"Created verified Transform/GameObject edited copy ({batchResult.TotalOperationsApplied} edit(s)).");

            var sb = new StringBuilder();
            sb.AppendLine($"Created verified edited copy for '{vm.ObjectName}' ({batchResult.TotalOperationsApplied} edit(s)) — original game files were not modified.");
            sb.AppendLine();
            foreach (var fileRes in batchResult.Files)
            {
                sb.AppendLine($"• Edited: {fileRes.EditedFilePath}");
                sb.AppendLine($"  Backup: {fileRes.BackupFilePath}");
                if (!string.IsNullOrWhiteSpace(fileRes.ReEncryptedProfileId))
                {
                    sb.AppendLine($"  Re-encrypted profile: {fileRes.ReEncryptedProfileId}");
                }
                if (fileRes.CatalogUpdate != null)
                {
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  Catalog updated: {fileRes.CatalogUpdate.OutputCatalogPath} (CRC 0x{fileRes.CatalogUpdate.NewCrc32:X8}, {fileRes.CatalogUpdate.NewBundleSize:N0} bytes)"));
                }
            }

            await ViewModel.DialogService.ShowMessageAsync("Edit Transform & Visibility", sb.ToString().TrimEnd());

            if (exportOptions.OpenAfterExport)
            {
                string folderToOpen = batchResult.Files.Count == 1
                    ? batchResult.Files[0].OutputDirectory
                    : batchResult.OutputRootDirectory;
                OpenFolder(folderToOpen);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Transform/GameObject edited copy", ex);
            StatusStripUpdate($"Transform edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit Transform & Visibility Failed", ex.Message);
        }
    }

    private static string DescribeTransformSpecSummary(TransformEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.LocalPosition.HasValue) parts.Add("Position");
        if (spec.LocalRotation.HasValue) parts.Add("Rotation");
        if (spec.LocalScale.HasValue) parts.Add("Scale");
        return parts.Count > 0 ? $"Transform ({string.Join(", ", parts)})" : "Transform";
    }

    private static string DescribeGameObjectSpecSummary(GameObjectEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.IsActive.HasValue) parts.Add(spec.IsActive.Value ? "Active=True" : "Active=False");
        if (spec.Layer.HasValue) parts.Add(string.Create(CultureInfo.InvariantCulture, $"Layer={spec.Layer.Value}"));
        if (spec.Name != null) parts.Add($"Name='{spec.Name}'");
        return parts.Count > 0 ? $"GameObject ({string.Join(", ", parts)})" : "GameObject";
    }
}
