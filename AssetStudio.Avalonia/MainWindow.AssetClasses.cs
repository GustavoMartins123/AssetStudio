using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private ScrollViewer? GetCachedAssetClassesScrollViewer()
    {
        if (AssetClassesDataGrid == null)
        {
            DetachAssetClassesScrollViewer();
            return null;
        }

        if (!_uiVirtualizationState.AssetClassesScrollHooksAttached)
        {
            _uiVirtualizationState.AssetClassesScrollHooksAttached = true;
            AssetClassesDataGrid.DetachedFromVisualTree += AssetClassesDataGrid_DetachedFromVisualTree;
            AssetClassesDataGrid.Unloaded += AssetClassesDataGrid_Unloaded;
        }

        if (_uiVirtualizationState.CachedAssetClassesScrollViewer == null)
        {
            _uiVirtualizationState.CachedAssetClassesScrollViewer = FindVisualChild<ScrollViewer>(AssetClassesDataGrid);
            if (_uiVirtualizationState.CachedAssetClassesScrollViewer != null)
            {
                _uiVirtualizationState.CachedAssetClassesScrollViewer.ScrollChanged += AssetClassesScrollViewer_ScrollChanged;
            }
        }

        return _uiVirtualizationState.CachedAssetClassesScrollViewer;
    }

    private void DetachAssetClassesScrollViewer()
    {
        if (_uiVirtualizationState.CachedAssetClassesScrollViewer != null)
        {
            _uiVirtualizationState.CachedAssetClassesScrollViewer.ScrollChanged -= AssetClassesScrollViewer_ScrollChanged;
            _uiVirtualizationState.CachedAssetClassesScrollViewer = null;
        }

        if (_uiVirtualizationState.AssetClassesScrollHooksAttached && AssetClassesDataGrid != null)
        {
            AssetClassesDataGrid.DetachedFromVisualTree -= AssetClassesDataGrid_DetachedFromVisualTree;
            AssetClassesDataGrid.Unloaded -= AssetClassesDataGrid_Unloaded;
        }

        _uiVirtualizationState.AssetClassesScrollHooksAttached = false;
    }

    private void AssetClassesDataGrid_DetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        => DetachAssetClassesScrollViewer();

    private void AssetClassesDataGrid_Unloaded(object? sender, RoutedEventArgs e)
        => DetachAssetClassesScrollViewer();

    private void AssetClassesScrollViewer_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!_uiVirtualizationState.IsApplyingProgrammaticAssetClassesScroll)
        {
            Interlocked.Increment(ref _uiVirtualizationState.AssetClassesScrollVersion);
        }
    }

    private void ClassSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (isRefreshingClassesList)
        {
            return;
        }

        PrioritizeUserInteraction();
        FilterAssetClasses();
    }

    private void FilterAssetClasses()
    {
        var scrollViewer = GetCachedAssetClassesScrollViewer();
        var scrollOffset = scrollViewer?.Offset ?? default;
        var scrollVersion = Volatile.Read(ref _uiVirtualizationState.AssetClassesScrollVersion);
        var restoreVersion = Interlocked.Increment(ref _uiVirtualizationState.AssetClassesScrollRestoreVersion);
        var preFilterCount = visibleAssetClassItems.Count;

        var currentSelected = AssetClassesDataGrid.SelectedItem as AssetClassItem ?? ViewModel.AssetList.SelectedAssetClass;
        var selectedKey = currentSelected != null
            ? AssetClassSelectionKey.From(currentSelected)
            : _uiVirtualizationState.LastKnownSelectedAssetClassKey;

        var trimmed = (classSearch.Text ?? string.Empty).Trim();
        AssetClassItem? matchingSelected;
        if (ViewModel.AssetList.HasAppliedClassSearchFilter(trimmed))
        {
            matchingSelected = AssetSelectionCoordinator.FindMatchingAssetClass(ViewModel.AssetList.AssetClasses, selectedKey);
            if (!ReferenceEquals(ViewModel.AssetList.SelectedAssetClass, matchingSelected))
            {
                ViewModel.AssetList.SelectedAssetClass = matchingSelected;
            }
        }
        else
        {
            matchingSelected = SelectionCoordinator.FilterAssetClasses(classSearch.Text, currentSelected);
            if (matchingSelected == null && selectedKey != null)
            {
                matchingSelected = AssetSelectionCoordinator.FindMatchingAssetClass(ViewModel.AssetList.AssetClasses, selectedKey);
            }
        }

        var postFilterCount = visibleAssetClassItems.Count;
        isRefreshingClassesList = true;
        try
        {
            if (!ReferenceEquals(AssetClassesDataGrid.ItemsSource, visibleAssetClassItems))
            {
                AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
            }

            if (matchingSelected != null && !ReferenceEquals(AssetClassesDataGrid.SelectedItem, matchingSelected))
            {
                AssetClassesDataGrid.SelectedItem = matchingSelected;
            }
        }
        finally { isRefreshingClassesList = false; }

        if (scrollViewer != null && scrollOffset != default)
        {
            var narrowed = postFilterCount < preFilterCount || postFilterCount == 0;
            Dispatcher.UIThread.Post(() =>
            {
                if (restoreVersion != Volatile.Read(ref _uiVirtualizationState.AssetClassesScrollRestoreVersion)
                    || scrollVersion != Volatile.Read(ref _uiVirtualizationState.AssetClassesScrollVersion))
                {
                    return;
                }

                var target = GetCachedAssetClassesScrollViewer();
                if (target == null)
                {
                    return;
                }

                _uiVirtualizationState.IsApplyingProgrammaticAssetClassesScroll = true;
                try
                {
                    if (narrowed)
                    {
                        target.Offset = new Vector(scrollOffset.X, 0.0);
                    }
                    else
                    {
                        var maxX = Math.Max(0.0, target.Extent.Width - target.Viewport.Width);
                        var maxY = Math.Max(0.0, target.Extent.Height - target.Viewport.Height);
                        target.Offset = new Vector(
                            Math.Clamp(scrollOffset.X, 0.0, maxX),
                            Math.Clamp(scrollOffset.Y, 0.0, maxY));
                    }
                }
                finally
                {
                    _uiVirtualizationState.IsApplyingProgrammaticAssetClassesScroll = false;
                }
            }, DispatcherPriority.Background);
        }
    }

    private void AssetClassesDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (isRefreshingClassesList) return;
        PrioritizeUserInteraction();
        if ((sender is DataGrid grid ? grid.SelectedItem : AssetClassesDataGrid.SelectedItem) is AssetClassItem item)
        {
            _uiVirtualizationState.LastKnownSelectedAssetClassKey = AssetClassSelectionKey.From(item);
            ViewModel.AssetList.SelectedAssetClass = item;
            ShowAssetClassPreview(item);
        }
        else
        {
            _uiVirtualizationState.LastKnownSelectedAssetClassKey = null;
            ViewModel.AssetList.SelectedAssetClass = null;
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
        if (ImagePreviewBox != null) { ClearImagePreviewBitmap(); }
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
        var selectedKey = (AssetClassesDataGrid.SelectedItem as AssetClassItem) is { } selected
            ? AssetClassSelectionKey.From(selected)
            : _uiVirtualizationState.LastKnownSelectedAssetClassKey;

        isRefreshingClassesList = true;
        try
        {
            SelectionCoordinator.UpdateAssetClassesIncremental(classSearch.Text, updatedClassItems);
            if (!ReferenceEquals(AssetClassesDataGrid.ItemsSource, visibleAssetClassItems))
            {
                AssetClassesDataGrid.ItemsSource = visibleAssetClassItems;
            }

            if (selectedKey != null)
            {
                var matching = AssetSelectionCoordinator.FindMatchingAssetClass(ViewModel.AssetList.AssetClasses, selectedKey);
                if (matching != null && !ReferenceEquals(AssetClassesDataGrid.SelectedItem, matching))
                {
                    AssetClassesDataGrid.SelectedItem = matching;
                }
            }
        }
        finally
        {
            isRefreshingClassesList = false;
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
