#nullable enable
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void InitializeAssetGallery()
    {
        if (AssetGalleryListBox == null)
        {
            return;
        }

        bool isAssetListTabActive = LeftTabControl?.SelectedIndex == 1 || AssetListTabContent?.IsVisible == true;
        AssetGalleryListBox.ItemsSource = SelectionCoordinator.InitializeGallery(isAssetListTabActive);
        AssetGalleryListBox.SizeChanged += AssetGalleryListBox_SizeChanged;
        AssetGalleryListBox.ContainerPrepared += AssetGalleryListBox_ContainerPrepared;
        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged += OnLeftTabControlSelectionChangedForGallery;
        }
    }

    private void DisposeAssetGallery()
    {
        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged -= OnLeftTabControlSelectionChangedForGallery;
        }

        if (AssetGalleryListBox != null)
        {
            AssetGalleryListBox.SizeChanged -= AssetGalleryListBox_SizeChanged;
            AssetGalleryListBox.ContainerPrepared -= AssetGalleryListBox_ContainerPrepared;
            AssetGalleryListBox.ItemsSource = null;
        }

        _assetSelectionCoordinator?.DisposeGallery();
    }

    private void ResetAssetGalleryThumbnails()
        => _assetSelectionCoordinator?.ResetGalleryThumbnails();

    private void SyncAssetGallerySelection()
        => _assetSelectionCoordinator?.SyncGallerySelection();

    private double GetGalleryAvailableWidth()
    {
        double availableWidth = AssetGalleryListBox?.Bounds.Width ?? 0.0;
        if (availableWidth <= 10.0)
        {
            availableWidth = AssetListTabContent?.Bounds.Width ?? AssetSelectionCoordinator.DefaultGalleryAvailableWidth;
        }

        return availableWidth;
    }

    private void OnLeftTabControlSelectionChangedForGallery(object? sender, SelectionChangedEventArgs e)
        => SelectionCoordinator.HandleAssetListTabActiveChanged(LeftTabControl?.SelectedIndex == 1);

    private void AssetGalleryListBox_SizeChanged(object? sender, SizeChangedEventArgs e)
        => SelectionCoordinator.HandleGalleryViewportResized();

    private void AssetGalleryListBox_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is ListBoxItem { DataContext: AssetGalleryRowViewModel row })
        {
            SelectionCoordinator.HandleGalleryRowPrepared(row);
        }
    }

    private void AssetGalleryCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AssetGalleryCardViewModel card } anchor)
        {
            return;
        }

        bool isRightClick = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        assetContextItem = card.Item;
        assetContextCellText = card.DisplayName;

        if (!isRightClick || !ReferenceEquals(AssetListDataGrid.SelectedItem, card.Item))
        {
            AssetListDataGrid.SelectedItem = card.Item;
        }

        SyncAssetGallerySelection();

        if (isRightClick && AssetListDataGrid.ContextMenu != null)
        {
            AssetListDataGrid.ContextMenu.Open(anchor);
            e.Handled = true;
        }
    }
}
