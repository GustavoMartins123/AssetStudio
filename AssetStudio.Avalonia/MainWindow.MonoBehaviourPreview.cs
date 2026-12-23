#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal static (string FullText, string DisplayText) BuildMonoBehaviourPreviewJson(
        OrderedDictionary fields, string header, long previewBudgetBytes, CancellationToken token) =>
        StructuredAssetPreviewCoordinator.BuildMonoBehaviourPreviewJson(fields, header, previewBudgetBytes, token);

    internal Dictionary<string, AssetReferenceItem>? BuildSemanticOutgoingLookupBackground(
        SerializedFile? sourceFile, long pathId, ProjectScanResult? scanResultSnapshot, string? folderPath) =>
        StructuredPreview.BuildSemanticOutgoingLookupBackground(sourceFile, pathId, scanResultSnapshot, folderPath);

    internal AssetReferenceItem? ResolvePPtrMetadataForInspector(
        SerializedFile? sourceFile, int fileId, long pathId, ClassIDType fallbackType, string relation, Dictionary<string, AssetReferenceItem>? semanticLookup) =>
        StructuredPreview.ResolvePPtrMetadataForInspector(sourceFile, fileId, pathId, fallbackType, relation, semanticLookup);

    private string ResolveMonoBehaviourScriptTitle(MonoBehaviour monoBehaviour, AssetItem assetItem, SerializedFile? sourceFile) =>
        StructuredPreview.ResolveMonoBehaviourScriptTitle(monoBehaviour, assetItem, sourceFile);

    private void PreviewMonoBehaviour(AssetItem assetItem, MonoBehaviour m_MonoBehaviour, string fbxHeader)
    {
        if (IsWindowClosingOrClosed) return;
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ClearFlatMonoBehaviourNodes();
        PreviewSession.ActivateSurface(PreviewSurfaceKind.MonoBehaviour, assetItem, isLoading: true, loadingStatusText: $"Loading MonoBehaviour preview: {assetItem.Name}...");
        PreviewSession.TextContent = "Loading MonoBehaviour preview...";
        TextPreviewBox.Text = PreviewSession.TextContent;
        TextPreviewBox.IsVisible = true;
        PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Loading MonoBehaviour preview: {assetItem.Name}...");
        _ = PreviewMonoBehaviourAsync(assetItem, m_MonoBehaviour, fbxHeader, requestId, previewVersion, token);
    }

    private async Task PreviewMonoBehaviourAsync(AssetItem assetItem, MonoBehaviour m_MonoBehaviour, string fbxHeader, long requestId, long previewVersion, CancellationToken token)
    {
        try
        {
            var outcome = await StructuredPreview.PrepareMonoBehaviourPreviewAsync(
                assetItem, m_MonoBehaviour, fbxHeader, () => IsPreviewRequestCurrent(requestId, previewVersion, token), token);
            if (outcome == null) return;

            if (outcome.Font != null) ApplyTmpFontPreview(assetItem, requestId, previewVersion, token, outcome.Font);
            else if (outcome.Tree != null) ApplyMonoBehaviourTreePreview(assetItem, requestId, previewVersion, token, outcome.Tree);
            else ApplyMonoBehaviourPreviewText(requestId, previewVersion, token, null, "MonoBehaviour has no TypeTree available.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"MonoBehaviour preview failed for {assetItem.Name}: {ex}");
            var errorText = TruncatePreviewText($"Failed to preview MonoBehaviour {assetItem.Name}:{Environment.NewLine}{ex.Message}");
            ApplyMonoBehaviourPreviewText(requestId, previewVersion, token, errorText, $"MonoBehaviour preview error: {ex.Message}");
        }
    }

    private void ApplyMonoBehaviourTreePreview(AssetItem assetItem, long requestId, long previewVersion, CancellationToken token, PreparedMonoBehaviourTreeResult prepared)
    {
        if (IsWindowClosingOrClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
            if (prepared.DeferredJsonFactory != null)
            {
                PreviewSession.ShowMonoBehaviourTreeDeferredJson(assetItem, prepared.TreeResult, prepared.DeferredJsonFactory);
            }
            else
            {
                PreviewSession.ShowMonoBehaviourTreeDeferredJson(
                    assetItem,
                    prepared.TreeResult,
                    deferredJsonFactory: null,
                    precomputedFullJson: prepared.FullJsonText,
                    precomputedDisplayJson: prepared.DisplayJsonText);
            }
            TextPreviewBox.Text = string.Empty;
            TextPreviewBox.IsVisible = false;
            PreviewLabel.IsVisible = false;
            StatusStripUpdate(prepared.StatusMessage);
        });
    }

    private void ApplyTmpFontPreview(AssetItem assetItem, long requestId, long previewVersion, CancellationToken token, PreparedTmpFontPreviewResult tmpPreview)
    {
        if (IsWindowClosingOrClosed) { tmpPreview.Dispose(); return; }
        Dispatcher.UIThread.Post(() =>
        {
            using var owned = tmpPreview;
            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
            global::Avalonia.Media.Imaging.WriteableBitmap? bitmap = null;
            try
            {
                bitmap = CreateWriteableBitmapFromSKBitmap(owned.Image);
                PreviewSession.ActivateSurface(PreviewSurfaceKind.Font, assetItem, metadataSummary: owned.InfoText, isLoading: false);
                ReplaceImagePreviewBitmap(bitmap, showImageBox: true);
                bitmap = null;
                TextPreviewBox.IsVisible = false;
                PreviewLabel.IsVisible = false;
                SetPreviewInfoOverlay(owned.InfoText);
                StatusStripUpdate(owned.StatusMessage);
            }
            catch (Exception ex)
            {
                bitmap?.Dispose();
                logger.Log(LoggerEvent.Error, $"MonoBehaviour TMP font preview failed for {assetItem.Name}: {ex}");
                var errorText = TruncatePreviewText($"Failed to preview MonoBehaviour {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                PreviewSession.ShowTextPreview(errorText, PreviewSurfaceKind.MonoBehaviour, assetItem, truncate: false);
                ClearImagePreviewBitmap();
                TextPreviewBox.Text = errorText;
                TextPreviewBox.IsVisible = true;
                PreviewLabel.IsVisible = false;
                ClearPreviewInfoOverlay();
                StatusStripUpdate($"MonoBehaviour preview error: {ex.Message}");
            }
        });
    }

    private void ApplyMonoBehaviourPreviewText(long requestId, long previewVersion, CancellationToken token, string? truncatedText, string statusMessage)
    {
        if (IsWindowClosingOrClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
            PreviewSession.ShowTextPreview(truncatedText ?? string.Empty, PreviewSurfaceKind.MonoBehaviour, truncate: false);
            TextPreviewBox.Text = truncatedText ?? string.Empty;
            TextPreviewBox.IsVisible = truncatedText != null;
            PreviewLabel.IsVisible = truncatedText == null && ViewModel.Options.DisplayInfo;
            StatusStripUpdate(statusMessage);
        });
    }

    private void MonoBehaviourTreeView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (MonoBehaviourTreeView?.SelectedItem is FlatMonoBehaviourNodeViewModel { IsLoadMoreNode: true, CanLoadMore: true } loadMoreRow)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed)
                {
                    PreviewSession.LoadMoreMonoBehaviourItems(loadMoreRow);
                }
            });
        }
    }

    private void MonoBehaviourTreeView_KeyDown(object? sender, KeyEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.Handled)
        {
            return;
        }

        if (MonoBehaviourTreeView?.SelectedItem is not FlatMonoBehaviourNodeViewModel row)
        {
            return;
        }

        if (row.IsLoadMoreNode && row.CanLoadMore && e.Key is Key.Enter or Key.Space)
        {
            PreviewSession.LoadMoreMonoBehaviourItems(row);
            e.Handled = true;
        }
        else if (row.HasExpandableChildren && e.Key == Key.Right && !row.IsExpanded)
        {
            row.IsExpanded = true;
            e.Handled = true;
        }
        else if (row.HasExpandableChildren && e.Key == Key.Left && row.IsExpanded)
        {
            row.IsExpanded = false;
            e.Handled = true;
        }
    }
}
