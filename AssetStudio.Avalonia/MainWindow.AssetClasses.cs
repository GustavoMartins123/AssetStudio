using Avalonia.Controls;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void ClassSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        PrioritizeUserInteraction();
        FilterAssetClasses();
    }

    private void FilterAssetClasses()
    {
        var scrollViewer = FindVisualChild<ScrollViewer>(AssetClassesDataGrid);
        var scrollOffset = scrollViewer?.Offset ?? default;
        var matchingSelected = SelectionCoordinator.FilterAssetClasses(classSearch.Text, AssetClassesDataGrid.SelectedItem as AssetClassItem);

        isRefreshingClassesList = true;
        try
        {
            if (!ReferenceEquals(AssetClassesDataGrid.ItemsSource, visibleAssetClassItems))
            {
                AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
            }
            if (matchingSelected != null) AssetClassesDataGrid.SelectedItem = matchingSelected;
        }
        finally { isRefreshingClassesList = false; }

        if (scrollViewer != null && scrollOffset != default)
        {
            Dispatcher.UIThread.Post(() => scrollViewer.Offset = scrollOffset, DispatcherPriority.Background);
        }
    }

    private void AssetClassesDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (isRefreshingClassesList) return;
        PrioritizeUserInteraction();
        if ((sender is DataGrid grid ? grid.SelectedItem : AssetClassesDataGrid.SelectedItem) is AssetClassItem item)
        {
            ShowAssetClassPreview(item);
        }
    }

    private void ShowAssetClassPreview(AssetClassItem item)
    {
        _lastPreviewedAssetUniqueId = null;
        _2dAnimWasPlayingBeforeTabSwitch = false;
        if (RightTabControl.SelectedIndex != 0)
        {
            _suppressNextRightTabSelectionPreview = true;
            RightTabControl.SelectedIndex = 0;
        }
        PreviewSession.ActiveRightTab = ViewModels.RightPanelTab.Preview;

        CancelPendingPreview();
        CloseAllDockedEditors(restoreLivePreview: false);
        ClearScene3DAndLive2DPreviewState();
        ClearUiAndParticlePreviewState();
        VideoReset();
        AudioReset();
        Stop2DAnimation();
        HideAnimationPlayback();
        ClearTextAssetPreview();
        PreviewSession.ClearMonoBehaviourTree();
        PreviewSession.ClearGameObjectInspector();
        ClearPreviewOverlaysAndControls();
        ClearCurrentPreviewAssetPins();
        if (ImagePreviewBox != null) { ImagePreviewBox.Source = null; ImagePreviewBox.IsVisible = false; }
        if (GLPreviewControl != null) { GLPreviewControl.StopAnimation(); GLPreviewControl.IsVisible = false; }
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;

        var preview = AssetSelectionCoordinator.PrepareAssetClassPreview(item);
        PreviewSession.ShowTextPreview(preview.FormattedText, PreviewSurfaceKind.Text, asset: null, title: preview.Title, truncate: false);
        TextPreviewBox.FontFamily = global::Avalonia.Media.FontFamily.Default;
        TextPreviewBox.FontSize = 14;
        TextPreviewBox.Text = preview.FormattedText;
        TextPreviewBox.IsVisible = true;
        PreviewLabel.IsVisible = false;
        StatusStripUpdate(preview.StatusText);
    }

    private static string FormatAssetClass(AssetClassItem item)
        => AssetSelectionCoordinator.FormatAssetClass(item);

    private void UpdateAssetClassesIncremental(List<AssetClassItem> updatedClassItems)
    {
        if (updatedClassItems == null) return;
        SelectionCoordinator.UpdateAssetClassesIncremental(classSearch.Text, updatedClassItems);
        if (!ReferenceEquals(AssetClassesDataGrid.ItemsSource, visibleAssetClassItems))
        {
            AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
        }
    }

    private void ExecuteShowClassInstances()
    {
        if (AssetClassesDataGrid.SelectedItem is not AssetClassItem item) return;
        SelectionCoordinator.ApplyShowClassInstances(item);
        LeftTabControl.SelectedIndex = 1;
        _ = FilterAssetListAsync(CancellationToken.None);
    }

    private void ExecuteClearClassFilter()
    {
        SelectionCoordinator.ClearClassFilterOverride();
        _ = FilterAssetListAsync(CancellationToken.None);
    }
}
