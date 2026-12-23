#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Modding;
using AssetStudio.Models;
using Xunit;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

public sealed class AvaloniaUiVirtualizationTests
{
    private const string BundleFixtureRelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";

    [Fact]
    public void BulkObservableCollection_NestedBeginEndUpdate_EmitsSingleResetOnOutermostEnd()
    {
        var collection = new BulkObservableCollection<int>();
        var events = new List<NotifyCollectionChangedEventArgs>();
        var propertyNames = new List<string?>();
        collection.CollectionChanged += (_, e) => events.Add(e);
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, e) => propertyNames.Add(e.PropertyName);

        collection.BeginUpdate();
        collection.Add(1);
        collection.Add(2);
        collection.BeginUpdate();
        collection.Add(3);
        collection.Remove(1);
        collection.EndUpdate();

        Assert.Empty(events);
        Assert.Empty(propertyNames);

        collection.EndUpdate();

        var single = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, single.Action);
        Assert.Equal(new[] { "Count", "Item[]" }, propertyNames);
        Assert.Equal(new[] { 2, 3 }, collection);

        events.Clear();
        propertyNames.Clear();
        collection.EndUpdate();
        Assert.Empty(events);
        Assert.Empty(propertyNames);
    }

    [Fact]
    public void BulkObservableCollection_InsertRangeRemoveRangeAppendRange_EmitSingleTargetedEventsWithoutReset()
    {
        var collection = new BulkObservableCollection<int>(new[] { 10, 40 });
        var events = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, e) => events.Add(e);

        collection.InsertRange(1, new[] { 20, 30 });
        var insertEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, insertEvent.Action);
        Assert.Equal(1, insertEvent.NewStartingIndex);
        Assert.NotNull(insertEvent.NewItems);
        Assert.Equal(new[] { 20, 30 }, insertEvent.NewItems!.Cast<int>());
        Assert.Equal(new[] { 10, 20, 30, 40 }, collection);

        events.Clear();
        collection.AppendRange(new[] { 50, 60 });
        var appendEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, appendEvent.Action);
        Assert.Equal(4, appendEvent.NewStartingIndex);
        Assert.NotNull(appendEvent.NewItems);
        Assert.Equal(new[] { 50, 60 }, appendEvent.NewItems!.Cast<int>());
        Assert.Equal(new[] { 10, 20, 30, 40, 50, 60 }, collection);

        events.Clear();
        collection.RemoveRange(2, 3);
        var removeEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, removeEvent.Action);
        Assert.Equal(2, removeEvent.OldStartingIndex);
        Assert.NotNull(removeEvent.OldItems);
        Assert.Equal(new[] { 30, 40, 50 }, removeEvent.OldItems!.Cast<int>());
        Assert.Equal(new[] { 10, 20, 60 }, collection);

        events.Clear();
        collection.InsertRange(0, Array.Empty<int>());
        collection.AppendRange(Array.Empty<int>());
        collection.RemoveRange(0, 0);
        Assert.Empty(events);
    }

    [Fact]
    public void BulkObservableCollection_ReplaceAllEmptyToEmpty_EmitsZeroEvents()
    {
        var collection = new BulkObservableCollection<string>();
        var collectionEvents = 0;
        var propertyEvents = 0;
        collection.CollectionChanged += (_, _) => collectionEvents++;
        ((INotifyPropertyChanged)collection).PropertyChanged += (_, _) => propertyEvents++;

        collection.ReplaceAll(Array.Empty<string>());

        Assert.Equal(0, collectionEvents);
        Assert.Equal(0, propertyEvents);
    }

    [Fact]
    public void VirtualAssetList_PinnedRows_PreserveIdentityAndIndexOfAcrossEvictions()
    {
        const int totalRows = 10_000;
        const int lruCapacity = 64;
        var list = new VirtualAssetList();
        list.ReplaceWithProvider(
            totalRows,
            index => CreateSyntheticAssetItem(index, ClassIDType.Texture2D, $"Tex_{index}"),
            lruCapacity);

        list.PinRow(12);
        list.PinRow(5000);
        list.SetPinnedRows(new[] { 12, 5000, 9999 });
        Assert.Equal(0, list.PinnedItemCount);

        var pinned12 = list[12];
        var pinned5000 = list[5000];
        var pinned9999 = list[9999];
        Assert.Equal(3, list.PinnedItemCount);

        for (var i = 100; i < 1400; i++)
        {
            _ = list[i];
        }

        Assert.InRange(list.CachedItemCount, 1, lruCapacity);
        Assert.Same(pinned12, list[12]);
        Assert.Same(pinned5000, list[5000]);
        Assert.Same(pinned9999, list[9999]);
        Assert.Equal(12, list.IndexOf(pinned12));
        Assert.Equal(5000, list.IndexOf(pinned5000));
        Assert.Equal(9999, list.IndexOf(pinned9999));

        list.UnpinRow(5000);
        Assert.Equal(2, list.PinnedItemCount);
        var fresh5000 = list[5000];
        Assert.NotSame(pinned5000, fresh5000);
        Assert.Equal(-1, list.IndexOf(pinned5000));
        Assert.Equal(5000, list.IndexOf(fresh5000));
    }

    [Fact]
    public void VirtualAssetList_ConfigureCacheCapacityAndPrefetchRange_BoundMaterialization()
    {
        const int totalRows = 5_000;
        var materializeCalls = 0;
        var list = new VirtualAssetList();
        list.ReplaceWithProvider(
            totalRows,
            index =>
            {
                materializeCalls++;
                return CreateSyntheticAssetItem(index, ClassIDType.Mesh, $"Mesh_{index}");
            },
            lruCapacity: 128);

        list.PinRow(7);
        var pinned7 = list[7];
        materializeCalls = 0;

        list.PrefetchRange(200, 300);
        Assert.Equal(128, materializeCalls);
        Assert.Equal(128, list.CachedItemCount);

        list.PrefetchRange(200, 16);
        Assert.Equal(128, materializeCalls);

        list.ConfigureCacheCapacity(32);
        Assert.Equal(32, list.CacheCapacity);
        Assert.Equal(32, list.CachedItemCount);
        Assert.Same(pinned7, list[7]);
        Assert.Equal(7, list.IndexOf(pinned7));
    }

    [Fact]
    public void AssetListViewModel_LocateVisibleRowIndexByUniqueId_ResolvesWithoutMaterializingOthers()
    {
        var (projectIndex, _) = BuildSyntheticProjectIndex(2_000);
        var materializationCount = 0;
        using var vm = new AssetListViewModel();
        vm.SetArenaAssets(
            projectIndex,
            materializer: index =>
            {
                materializationCount++;
                return new AssetItem(projectIndex.MaterializeHandle(index), index);
            });

        materializationCount = 0;
        Assert.Equal(1500, vm.LocateVisibleRowIndexByUniqueId("uid#001500"));
        Assert.Equal(42, vm.LocateVisibleRowIndexByUniqueId(" #42"));
        Assert.Equal(-1, vm.LocateVisibleRowIndexByUniqueId("uid#missing"));
        Assert.Equal(0, materializationCount);

        var reversed = Enumerable.Range(0, 2_000).Reverse().ToArray();
        vm.ApplyVisibleArenaIndices(reversed, reversed.Length, isStrictlyIncreasing: false, isIdentity: false);

        materializationCount = 0;
        Assert.Equal(499, vm.LocateVisibleRowIndexByUniqueId("uid#001500"));
        Assert.Equal(1999, vm.LocateVisibleRowIndexByUniqueId("uid#000000"));
        Assert.Equal(0, materializationCount);
    }

    [Fact]
    public void AssetListViewModel_UpdateAssetClassesIncremental_BatchesRemovesAndPreservesSurvivors()
    {
        var initialClasses = BuildAssetClasses(500);
        using var vm = new AssetListViewModel();
        vm.SetAssetClasses(initialClasses);
        Assert.Equal(500, vm.AssetClasses.Count);

        var modifiedSurvivor = vm.AssetClasses[100];
        var unchangedSurvivor = vm.AssetClasses[101];
        var modifiedProps = new List<string?>();
        var unchangedProps = new List<string?>();
        modifiedSurvivor.PropertyChanged += (_, e) => modifiedProps.Add(e.PropertyName);
        unchangedSurvivor.PropertyChanged += (_, e) => unchangedProps.Add(e.PropertyName);

        var collectionEvents = new List<NotifyCollectionChangedEventArgs>();
        vm.AssetClasses.CollectionChanged += (_, e) => collectionEvents.Add(e);

        var updated = new List<AssetClassItem>(480);
        for (var i = 50; i < 530; i++)
        {
            var nextCount = i == 100 ? 999 : i + 1;
            updated.Add(CreateAssetClassItem(i, nextCount));
        }

        vm.UpdateAssetClassesIncremental(updated);

        Assert.Single(collectionEvents);
        Assert.Equal(480, vm.AssetClasses.Count);
        Assert.DoesNotContain(vm.AssetClasses, c => c.ClassID < 50);
        Assert.Contains(vm.AssetClasses, c => c.ClassID == 529);
        Assert.Same(modifiedSurvivor, vm.AssetClasses.First(c => c.ClassID == 100));
        Assert.Same(unchangedSurvivor, vm.AssetClasses.First(c => c.ClassID == 101));
        Assert.Equal(999, modifiedSurvivor.ObjectCount);
        Assert.Equal(new[] { nameof(AssetClassItem.ObjectCount) }, modifiedProps);
        Assert.Empty(unchangedProps);

        var direct = CreateAssetClassItem(777, 10);
        var directProps = new List<string?>();
        direct.PropertyChanged += (_, e) => directProps.Add(e.PropertyName);
        direct.CopyFrom(CreateAssetClassItem(777, 10));
        Assert.Empty(directProps);
        direct.CopyFrom(CreateAssetClassItem(777, 25));
        Assert.Equal(new[] { nameof(AssetClassItem.ObjectCount) }, directProps);
    }

    [Fact]
    public void AssetListViewModel_NotificationsDoNotHoldUiApplyLock_AllowsConcurrentReEntrantReads()
    {
        using var vm = new AssetListViewModel();
        var callbacksObserved = 0;

        void AssertReentrantReadDoesNotDeadlock()
        {
            callbacksObserved++;
            var completed = Task.Run(() =>
            {
                _ = vm.HasAppliedClassSearchFilter(string.Empty);
                _ = vm.LocateVisibleRowIndexByUniqueId("uid#000001");
                vm.ConfigureViewportLruCapacity(256);
                _ = vm.VisibleItems.Count;
            }).Wait(TimeSpan.FromSeconds(5));
            Assert.True(completed, "Concurrent read deadlocked while event callback ran.");
        }

        vm.AssetClasses.CollectionChanged += (_, _) => AssertReentrantReadDoesNotDeadlock();
        vm.VisibleItems.CollectionChanged += (_, _) => AssertReentrantReadDoesNotDeadlock();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AssetListViewModel.VisibleAssetCount) or nameof(AssetListViewModel.IsArenaMode))
            {
                AssertReentrantReadDoesNotDeadlock();
            }
        };

        var items = Enumerable.Range(0, 20)
            .Select(i => CreateSyntheticAssetItem(i, ClassIDType.TextAsset, $"Text_{i}"))
            .ToList();
        vm.SetEagerAssets(items);

        Assert.True(callbacksObserved >= 2);
    }

    [Fact]
    public void AssetGalleryThumbnailCache_ComputeAdaptiveCapacity_ScalesAndHonorsMemoryBudget()
    {
        var small = AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(visibleRows: 3, columnsPerRow: 3);
        var large = AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(visibleRows: 12, columnsPerRow: 8);
        Assert.Equal(64, small);
        Assert.Equal(288, large);
        Assert.True(large > small);

        var constrained = AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(
            visibleRows: 12,
            columnsPerRow: 8,
            thumbnailBudgetBytes: 96 * 1024,
            thumbnailSide: 96);
        Assert.Equal(21, constrained);

        var tinyBudget = AssetGalleryThumbnailCache.ComputeAdaptiveCapacity(
            visibleRows: 10,
            columnsPerRow: 10,
            thumbnailBudgetBytes: 1024,
            thumbnailSide: 96);
        Assert.Equal(16, tinyBudget);
    }

    [Fact]
    public void VirtualAssetGalleryRowList_ReflowReusesCards_NoRedundantSwatchEventsAndDisposesBitmaps()
    {
        var source = new VirtualAssetList(
            Enumerable.Range(0, 24)
                .Select(i => CreateSyntheticAssetItem(i, ClassIDType.Texture2D, $"Sprite_{i}"))
                .ToList());
        var disposed = new List<TrackingDisposableBitmap>();
        using var rows = new VirtualAssetGalleryRowList(
            source,
            keySelector: item => item.UniqueID,
            isSelectedSelector: _ => false,
            bitmapDisposer: obj =>
            {
                if (obj is TrackingDisposableBitmap bmp)
                {
                    bmp.Dispose();
                    disposed.Add(bmp);
                }
            });

        rows.UpdateLayout(columnsPerRow: 4, cardWidth: 132, thumbHeight: 84);
        var row0 = rows[0];
        var row1 = rows[1];
        var card0 = row0.Cards[0];
        var card5 = row1.Cards[1];

        var firstBitmap = new TrackingDisposableBitmap();
        card0.ApplyHydratedThumbnail(new byte[] { 1, 2, 3, 4 }, "64x64 RGBA32", "#FF0000", firstBitmap);
        Assert.True(card0.HasThumbnail);
        Assert.False(card0.HasSwatch);

        var cardEvents = new List<string?>();
        card0.PropertyChanged += (_, e) => cardEvents.Add(e.PropertyName);

        var secondBitmap = new TrackingDisposableBitmap();
        card0.ApplyHydratedThumbnail(new byte[] { 1, 2, 3, 4 }, "64x64 RGBA32", "#00FF00", secondBitmap);

        Assert.Equal(1, firstBitmap.DisposeCount);
        Assert.DoesNotContain(nameof(AssetGalleryCardViewModel.SwatchHex), cardEvents);
        Assert.DoesNotContain(nameof(AssetGalleryCardViewModel.HasSwatch), cardEvents);

        rows.UpdateLayout(columnsPerRow: 3, cardWidth: 104, thumbHeight: 64);
        var reflowedRow0 = rows[0];
        var reflowedRow1 = rows[1];
        Assert.Same(card0, reflowedRow0.Cards[0]);
        Assert.Same(card5, reflowedRow1.Cards[2]);

        rows.Dispose();
        Assert.Equal(1, secondBitmap.DisposeCount);
        Assert.Contains(firstBitmap, disposed);
        Assert.Contains(secondBitmap, disposed);
    }

    [Fact]
    public async Task AssetSelectionCoordinator_HandleGalleryRowCleared_CancelsOffScreenCardHydrations()
    {
        var policy = new MemoryBudgetPolicy { MaxCpuConcurrency = 1 };
        using var tracker = new MemoryBudgetTracker(policy);
        using var heldLease = await tracker.AcquireCpuSlotAsync(WorkPriority.Interactive);

        using var assetList = new AssetListViewModel();
        assetList.SetViewMode(AssetListViewMode.Gallery);
        var fakeTexture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        var texItem = CreateSyntheticAssetItem(0, ClassIDType.Texture2D, "Albedo", fakeTexture);
        assetList.SetEagerAssets(new[] { texItem });

        var decodeBitmapCalls = 0;
        var host = new AssetSelectionHostContext
        {
            GetAssetsManager = () => new AssetsManager(),
            GetAssetListViewModel = () => assetList,
            IsClosingOrClosed = () => false,
            GetPrimarySelectedAsset = () => null,
            GetGalleryAvailableWidth = () => 600.0,
            PrioritizeUserInteraction = () => { },
            UpdateStatus = _ => { },
            LogError = (_, _) => { },
            EnsureAssetListItemsSource = () => { },
            SyncFilterInputsToViewModel = () => { },
            CaptureSelectionToViewModel = () => { },
            RestoreSelectionFromViewModel = () => { },
            UpdateSortHeaderIndicators = () => { },
            CopyTextToClipboardAsync = _ => Task.FromResult(true),
            ShowOriginalFile = _ => { },
            GetMemoryBudgetTracker = () => tracker,
            DecodeThumbnailBitmap = _ =>
            {
                Interlocked.Increment(ref decodeBitmapCalls);
                return new TrackingDisposableBitmap();
            }
        };

        using var coordinator = new AssetSelectionCoordinator(host);
        var galleryRows = coordinator.InitializeGallery(isAssetListTabActive: true);
        var firstRow = galleryRows[0];

        coordinator.HandleGalleryRowPrepared(firstRow);
        Assert.True(coordinator.ActiveBackgroundDecodeCount >= 1);

        coordinator.HandleGalleryRowCleared(firstRow);
        var drained = await WaitUntilAsync(() => coordinator.ActiveBackgroundDecodeCount == 0, TimeSpan.FromSeconds(5));
        Assert.True(drained, "Off-screen gallery card hydration was not cancelled promptly.");
        Assert.Equal(0, Volatile.Read(ref decodeBitmapCalls));
    }

    [Fact]
    public void PreviewSessionViewModel_IncomingAndOutgoingSelections_StayDistinctAndSynced()
    {
        using var vm = new PreviewSessionViewModel();
        var inc = CreateReferenceItem("inc#1", AssetReferenceDirection.ReferencedBy);
        var outgoing = CreateReferenceItem("out#1", AssetReferenceDirection.References);

        vm.SelectedIncomingReferenceItem = inc;
        Assert.Same(inc, vm.SelectedIncomingReferenceItem);
        Assert.Null(vm.SelectedOutgoingReferenceItem);
        Assert.Same(inc, vm.SelectedReferenceItem);

        vm.SelectedOutgoingReferenceItem = outgoing;
        Assert.Same(outgoing, vm.SelectedOutgoingReferenceItem);
        Assert.Null(vm.SelectedIncomingReferenceItem);
        Assert.Same(outgoing, vm.SelectedReferenceItem);

        vm.SelectedIncomingReferenceItem = null;
        Assert.Same(outgoing, vm.SelectedOutgoingReferenceItem);
        Assert.Same(outgoing, vm.SelectedReferenceItem);

        vm.SelectedIncomingReferenceItem = inc;
        vm.SelectedOutgoingReferenceItem = null;
        Assert.Same(inc, vm.SelectedIncomingReferenceItem);
        Assert.Same(inc, vm.SelectedReferenceItem);

        vm.SelectedReferenceItem = null;
        Assert.Null(vm.SelectedIncomingReferenceItem);
        Assert.Null(vm.SelectedOutgoingReferenceItem);
        Assert.Null(vm.SelectedReferenceItem);
    }

    [Fact]
    public void PreviewSessionViewModel_HiddenTabPreservesReferenceBrowser_MemoryPressureAndClearDisposeIt()
    {
        using var vm = new PreviewSessionViewModel();
        vm.ActiveRightTab = RightPanelTab.References;
        vm.BeginReferencesRequest(out var req1);
        var browser1 = CreateTestReferenceBrowser(150);
        Assert.True(vm.CompleteReferenceBrowserRequest(
            req1,
            browser1,
            browser1.ReadPages(),
            string.Empty,
            ReferencesTypeFilter.All,
            assetUniqueId: "asset#1",
            sessionKey: "session-A"));

        vm.ActiveRightTab = RightPanelTab.Preview;
        Assert.True(vm.TryReusePreservedReferenceBrowser(
            "asset#1",
            "session-A",
            string.Empty,
            ReferencesTypeFilter.All,
            out var reusedReq));
        Assert.True(reusedReq > req1);
        Assert.NotEmpty(vm.FilteredReferencesItems);
        Assert.False(vm.TryReusePreservedReferenceBrowser(
            "asset#2",
            "session-A",
            string.Empty,
            ReferencesTypeFilter.All,
            out _));
        Assert.False(vm.TryReusePreservedReferenceBrowser(
            "asset#1",
            "session-B",
            string.Empty,
            ReferencesTypeFilter.All,
            out _));

        vm.ReleaseReferencesForMemoryPressure();
        Assert.False(vm.TryReusePreservedReferenceBrowser(
            "asset#1",
            "session-A",
            string.Empty,
            ReferencesTypeFilter.All,
            out _));
        Assert.Equal(0, vm.TotalReferencedByCount);
        Assert.Equal(0, vm.TotalReferencesCount);
        Assert.Throws<ObjectDisposedException>(() => browser1.ReadPages());

        vm.ActiveRightTab = RightPanelTab.References;
        vm.BeginReferencesRequest(out var req2);
        var browser2 = CreateTestReferenceBrowser(40);
        Assert.True(vm.CompleteReferenceBrowserRequest(
            req2,
            browser2,
            browser2.ReadPages(),
            string.Empty,
            ReferencesTypeFilter.All,
            assetUniqueId: "asset#3",
            sessionKey: "session-A"));

        vm.ClearReferences();
        Assert.Throws<ObjectDisposedException>(() => browser2.ReadPages());
    }

    [Fact]
    public void PreviewSessionViewModel_UpdateVisualTextureThumbnailsBatch_UpdatesCardsAndDisposesRejectedBitmaps()
    {
        using var vm = new PreviewSessionViewModel();
        vm.BeginReferencesRequest(out var reqId);
        var linkedTextures = Enumerable.Range(0, 3)
            .Select(i => new VisualLinkedTextureItem
            {
                TextureReference = CreateReferenceItem($"tex#{i}", AssetReferenceDirection.References, ClassIDType.Texture2D),
                TextureName = $"Texture_{i}",
                SlotLabel = $"Slot_{i}"
            })
            .ToArray();
        Assert.True(vm.SetVisualReferencesSnapshot(reqId, new AssetVisualReferencesSnapshot
        {
            LinkedTextures = linkedTextures
        }));

        var bmp0 = new TrackingDisposableBitmap();
        var bmp2 = new TrackingDisposableBitmap();
        var bmpOutOfRange = new TrackingDisposableBitmap();
        var bmpStale = new TrackingDisposableBitmap();
        var png = new byte[] { 10, 20, 30 };

        vm.UpdateVisualTextureThumbnailsBatch(
            reqId,
            new (int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)[]
            {
                (0, png, "256x256", bmp0),
                (2, png, "512x512", bmp2),
                (99, png, "128x128", bmpOutOfRange)
            },
            bitmapDisposer: obj => (obj as TrackingDisposableBitmap)?.Dispose());

        Assert.True(vm.VisualLinkedTextures[0].HasThumbnail);
        Assert.Equal("256x256", vm.VisualLinkedTextures[0].ResolutionText);
        Assert.False(vm.VisualLinkedTextures[1].HasThumbnail);
        Assert.True(vm.VisualLinkedTextures[2].HasThumbnail);
        Assert.Equal("512x512", vm.VisualLinkedTextures[2].ResolutionText);
        Assert.Equal(0, bmp0.DisposeCount);
        Assert.Equal(0, bmp2.DisposeCount);
        Assert.Equal(1, bmpOutOfRange.DisposeCount);

        vm.UpdateVisualTextureThumbnailsBatch(
            reqId + 999,
            new (int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)[]
            {
                (0, png, "1024x1024", bmpStale)
            },
            bitmapDisposer: obj => (obj as TrackingDisposableBitmap)?.Dispose());

        Assert.Equal(1, bmpStale.DisposeCount);
        Assert.Equal("256x256", vm.VisualLinkedTextures[0].ResolutionText);

        vm.ClearReferences();
        Assert.Equal(1, bmp0.DisposeCount);
        Assert.Equal(1, bmp2.DisposeCount);
    }

    [Fact]
    public void GameObjectNode_DepthBeyond128AndReparenting_UpdatesAccurately()
    {
        const int targetDepth = 200;
        var nodes = new GameObjectNode[targetDepth + 1];
        nodes[0] = new GameObjectNode { Name = "Root" };
        for (var i = 1; i <= targetDepth; i++)
        {
            nodes[i] = new GameObjectNode { Name = $"Node_{i}" };
            nodes[i - 1].AddChild(nodes[i]);
        }

        Assert.Equal(0, nodes[0].Depth);
        Assert.Equal(targetDepth, nodes[targetDepth].Depth);
        Assert.Equal(targetDepth * 16.0, nodes[targetDepth].IndentWidth);

        nodes[0].AddChild(nodes[100]);
        Assert.Equal(1, nodes[100].Depth);
        Assert.Equal(101, nodes[targetDepth].Depth);
        Assert.Equal(101 * 16.0, nodes[targetDepth].IndentWidth);
    }

    [Fact]
    public void GameObjectNode_IsCheckedPropagation_SilentOnCollapsedNotifiesExpanded()
    {
        var root = new GameObjectNode { Name = "Root", IsExpanded = true };
        var collapsedBranch = new GameObjectNode { Name = "CollapsedBranch", IsExpanded = false };
        var expandedBranch = new GameObjectNode { Name = "ExpandedBranch", IsExpanded = true };
        root.AddChild(collapsedBranch);
        root.AddChild(expandedBranch);

        var collapsedDescendants = new List<GameObjectNode>(9_990);
        var collapsedNotifications = 0;
        for (var i = 0; i < 9_990; i++)
        {
            var child = new GameObjectNode { Name = $"Collapsed_{i}" };
            child.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(GameObjectNode.IsChecked))
                {
                    collapsedNotifications++;
                }
            };
            collapsedBranch.AddChild(child);
            collapsedDescendants.Add(child);
        }

        var expandedDescendants = new List<GameObjectNode>(10);
        var expandedNotifications = 0;
        for (var i = 0; i < 10; i++)
        {
            var child = new GameObjectNode { Name = $"Expanded_{i}" };
            child.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(GameObjectNode.IsChecked))
                {
                    expandedNotifications++;
                }
            };
            expandedBranch.AddChild(child);
            expandedDescendants.Add(child);
        }

        root.IsChecked = true;

        Assert.True(collapsedBranch.IsChecked);
        Assert.True(expandedBranch.IsChecked);
        Assert.All(collapsedDescendants, n => Assert.True(n.IsChecked));
        Assert.All(expandedDescendants, n => Assert.True(n.IsChecked));
        Assert.Equal(0, collapsedNotifications);
        Assert.Equal(10, expandedNotifications);
    }

    [Fact]
    public void SceneHierarchyViewModel_SingleCollapseAndExpand_10kNodes_EmitIncrementalRemoveAndAddWithZeroResets()
    {
        var root = new GameObjectNode { Name = "Root", IsExpanded = true };
        GameObjectNode? sampleChild = null;
        for (var i = 0; i < 10_000; i++)
        {
            var child = new GameObjectNode { Name = $"Child_{i}" };
            if (i == 5_000)
            {
                sampleChild = child;
            }
            root.AddChild(child);
        }

        using var vm = new SceneHierarchyViewModel();
        vm.SetRootNodes(new[] { root });
        Assert.Equal(10_001, vm.VisibleNodes.Count);
        Assert.True(vm.ContainsVisibleNode(sampleChild));

        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.VisibleNodes.CollectionChanged += (_, e) => events.Add(e);

        root.IsExpanded = false;
        var collapseEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, collapseEvent.Action);
        Assert.Equal(1, collapseEvent.OldStartingIndex);
        Assert.Equal(10_000, collapseEvent.OldItems!.Count);
        Assert.True(vm.LastVisibleNodesUpdateWasIncremental);
        Assert.Single(vm.VisibleNodes);
        Assert.True(vm.ContainsVisibleNode(root));
        Assert.False(vm.ContainsVisibleNode(sampleChild));

        events.Clear();
        root.IsExpanded = true;
        var expandEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, expandEvent.Action);
        Assert.Equal(1, expandEvent.NewStartingIndex);
        Assert.Equal(10_000, expandEvent.NewItems!.Count);
        Assert.True(vm.LastVisibleNodesUpdateWasIncremental);
        Assert.Equal(10_001, vm.VisibleNodes.Count);
        Assert.True(vm.ContainsVisibleNode(sampleChild));
    }

    [Fact]
    public async Task SceneHierarchyViewModel_ExpandSelectedSubtreeAsync_ExpandsOver2500NodesAndHonorsCancellation()
    {
        var (root, expandableNodes) = BuildExpandableChainTree(2_600);
        using var vm = new SceneHierarchyViewModel();
        vm.SetRootNodes(new[] { root });
        vm.SelectedNode = root;

        await vm.ExpandSelectedSubtreeAsync();

        Assert.Equal(2_600, expandableNodes.Count);
        Assert.All(expandableNodes, node => Assert.True(node.IsExpanded));

        var (cancelRoot, cancelNodes) = BuildExpandableChainTree(2_600);
        using var cancelVm = new SceneHierarchyViewModel();
        cancelVm.SetRootNodes(new[] { cancelRoot });
        cancelVm.SelectedNode = cancelRoot;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await cancelVm.ExpandSelectedSubtreeAsync(cts.Token);

        Assert.Contains(cancelNodes, node => !node.IsExpanded);
    }

    [Fact]
    public void MonoBehaviourTreeBuilder_DefaultOptions_LazilyPagesOver600ItemsWithout256Truncation()
    {
        var items = Enumerable.Range(0, 650).Select(i => (object)$"item_{i:D3}").ToList();
        var dict = new OrderedDictionary
        {
            ["entries"] = items
        };

        var result = MonoBehaviourTreeBuilder.Build(dict);

        Assert.False(result.WasTruncated);
        var entriesNode = Assert.Single(result.Roots);
        entriesNode.EnsureChildrenMaterialized();

        var collectedNames = new List<string>();
        var currentPage = entriesNode.Children;
        var sawLoadMore = false;
        while (true)
        {
            AssetPropertyNode? loadMore = null;
            for (var i = 0; i < currentPage.Count; i++)
            {
                var node = currentPage[i];
                if (node.IsLoadMoreNode)
                {
                    sawLoadMore = true;
                    loadMore = node;
                }
                else
                {
                    collectedNames.Add(node.Name);
                }
            }

            if (loadMore == null)
            {
                break;
            }

            currentPage = loadMore.LoadMoreItems();
        }

        Assert.True(sawLoadMore);
        Assert.Equal(650, collectedNames.Count);
        Assert.Equal("[0]", collectedNames[0]);
        Assert.Equal("[649]", collectedNames[^1]);
    }

    [Fact]
    public async Task PreviewSessionViewModel_FlatMonoBehaviourNodes_SupportsIncrementalTogglePagingBatchFilterAndDeferredJson()
    {
        var items = Enumerable.Range(0, 650).Select(i => (object)$"item_{i:D3}").ToList();
        var dict = new OrderedDictionary
        {
            ["entries"] = items
        };
        var treeResult = MonoBehaviourTreeBuilder.Build(dict);

        var jsonFactoryCalls = 0;
        using var vm = new PreviewSessionViewModel();
        vm.ShowMonoBehaviourTreeDeferredJson(
            asset: null,
            treeResult,
            deferredJsonFactory: _ =>
            {
                Interlocked.Increment(ref jsonFactoryCalls);
                return ("{\"ok\":true}", "{\"ok\":true}");
            });

        Assert.True(vm.HasDeferredMonoBehaviourJson);
        Assert.Equal(0, jsonFactoryCalls);

        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.FlatMonoBehaviourNodes.CollectionChanged += (_, e) => events.Add(e);

        var rootRow = Assert.Single(vm.FlatMonoBehaviourNodes);
        rootRow.IsExpanded = true;
        var expandEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, expandEvent.Action);
        Assert.Equal(257, expandEvent.NewItems!.Count);
        Assert.Equal(258, vm.FlatMonoBehaviourNodes.Count);

        var loadMoreRow = vm.FlatMonoBehaviourNodes[^1];
        Assert.True(loadMoreRow.IsLoadMoreNode);
        events.Clear();
        vm.LoadMoreMonoBehaviourItems(loadMoreRow);
        Assert.DoesNotContain(events, e => e.Action == NotifyCollectionChangedAction.Reset);
        Assert.Contains(events, e => e.Action == NotifyCollectionChangedAction.Remove);
        Assert.Contains(events, e => e.Action == NotifyCollectionChangedAction.Add);
        Assert.Equal(514, vm.FlatMonoBehaviourNodes.Count);

        events.Clear();
        rootRow.IsExpanded = false;
        var collapseEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, collapseEvent.Action);
        Assert.Equal(513, collapseEvent.OldItems!.Count);
        Assert.Single(vm.FlatMonoBehaviourNodes);

        events.Clear();
        vm.ExpandAllFlatMonoBehaviourNodes();
        var expandAllEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, expandAllEvent.Action);
        Assert.Equal(258, vm.FlatMonoBehaviourNodes.Count);

        events.Clear();
        vm.CollapseAllFlatMonoBehaviourNodes();
        var collapseAllEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, collapseAllEvent.Action);
        Assert.Single(vm.FlatMonoBehaviourNodes);

        var filterTreeResult = MonoBehaviourTreeBuilder.Build(dict);
        vm.ShowMonoBehaviourTreeDeferredJson(
            asset: null,
            filterTreeResult,
            deferredJsonFactory: _ =>
            {
                Interlocked.Increment(ref jsonFactoryCalls);
                return ("{\"ok\":true}", "{\"ok\":true}");
            });

        var staleTask = vm.FilterFlatMonoBehaviourNodesAsync("item_001", debounceMs: 250);
        await vm.FilterFlatMonoBehaviourNodesAsync("item_500", debounceMs: 0);
        await staleTask;
        Assert.Contains(vm.FlatMonoBehaviourNodes, n => n.ValueText.Contains("item_500", StringComparison.Ordinal));
        Assert.DoesNotContain(vm.FlatMonoBehaviourNodes, n => n.ValueText.Contains("item_001", StringComparison.Ordinal));

        var jsonResult = await vm.EnsureMonoBehaviourJsonMaterializedAsync();
        Assert.Equal(1, jsonFactoryCalls);
        Assert.False(vm.HasDeferredMonoBehaviourJson);
        Assert.Equal("{\"ok\":true}", jsonResult.FullText);
        Assert.Equal("{\"ok\":true}", vm.MonoBehaviourFullJsonText);
    }

    [Fact]
    public async Task StructuredInspectorViewModel_10kCollapsedChildren_LazyPagesIncrementalToggleAndDebouncedFilter()
    {
        var children = new StructuredInspectorNode[10_000];
        for (var i = 0; i < children.Length; i++)
        {
            children[i] = new StructuredInspectorNode
            {
                DisplayName = $"item_{i:D4}",
                CanonicalFieldPath = $"root.item_{i:D4}",
                TypeName = "int",
                ValueText = i.ToString(CultureInfo.InvariantCulture)
            };
        }

        var doc = new StructuredInspectorDocument
        {
            ObjectName = "LargeObject",
            ClassName = "MonoBehaviour",
            Roots = new[]
            {
                new StructuredInspectorNode
                {
                    DisplayName = "root",
                    CanonicalFieldPath = "root",
                    TypeName = "Array",
                    Children = children
                }
            }
        };

        using var vm = new StructuredInspectorViewModel(doc);
        var rootVm = Assert.Single(vm.VisibleRoots);
        Assert.False(rootVm.IsChildrenMaterialized);
        Assert.Single(vm.VisibleFlatNodes);

        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.VisibleFlatNodes.CollectionChanged += (_, e) => events.Add(e);

        rootVm.IsExpanded = true;
        var expandEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, expandEvent.Action);
        Assert.Equal(256, rootVm.LoadedChildCount);
        Assert.Equal(258, vm.VisibleFlatNodes.Count);
        var loadMoreRow = vm.VisibleFlatNodes[^1];
        Assert.True(loadMoreRow.IsLoadMoreRow);

        events.Clear();
        vm.LoadMoreChildren(loadMoreRow);
        Assert.DoesNotContain(events, e => e.Action == NotifyCollectionChangedAction.Reset);
        Assert.Contains(events, e => e.Action == NotifyCollectionChangedAction.Remove);
        Assert.Contains(events, e => e.Action == NotifyCollectionChangedAction.Add);
        Assert.Equal(512, rootVm.LoadedChildCount);
        Assert.Equal(514, vm.VisibleFlatNodes.Count);

        events.Clear();
        rootVm.IsExpanded = false;
        var collapseEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, collapseEvent.Action);
        Assert.Equal(513, collapseEvent.OldItems!.Count);
        Assert.Single(vm.VisibleFlatNodes);

        vm.SearchQueryInput = "item_9999";
        vm.SearchQueryInput = "item_0042";
        var filtered = await WaitUntilAsync(() => vm.SearchQuery == "item_0042" && vm.MatchCount == 1, TimeSpan.FromSeconds(5));
        Assert.True(filtered, "Debounced structured inspector filter did not apply latest query.");
        Assert.Contains(vm.VisibleFlatNodes, n => n.DisplayName == "item_0042");
        Assert.DoesNotContain(vm.VisibleFlatNodes, n => n.DisplayName == "item_9999");
    }

    [Fact]
    public async Task ManagedReferenceNodeEditor_SummarizesAndPagesLargeByteArrayAndArray_AndHonorsCancel()
    {
        var fakeFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        var schema = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new() { m_Level = 0, m_Type = "MonoBehaviour", m_Name = "Base" }
            }
        };
        var layout = new ManagedReferenceEditLayout(
            fakeFile,
            schema,
            new OrderedDictionary(),
            "references",
            version: 2,
            records: Array.Empty<ManagedReferenceEditor.RegistryRecord>());

        var payloadData = new OrderedDictionary
        {
            ["rawBytes"] = Enumerable.Range(0, 256).Select(i => (byte)(i & 0xFF)).ToArray(),
            ["values"] = Enumerable.Range(0, 600).ToList()
        };
        var payload = new ManagedReferenceEditLayout.Payload(1L, "references.RefIds[0].data", "LargeNode", schema, payloadData);
        var template = new ManagedReferenceTemplate(payload, new Dictionary<string, long>());
        using var editor = new ManagedReferenceNodeEditor(
            rid: 1L,
            label: "#1 LargeNode",
            template,
            targets: Array.Empty<ManagedReferenceTarget>(),
            navigate: _ => { },
            layout);

        var fields = editor.Fields;
        var byteSummary = fields.Single(f => f.Path == "rawBytes" && f.IsSummary);
        var byteLoadMore = fields.Single(f => f.Path == "rawBytes" && f.IsLoadMore);
        var listSummary = fields.Single(f => f.Path == "values" && f.IsSummary);
        var listLoadMore = fields.Single(f => f.Path == "values" && f.IsLoadMore);
        Assert.Contains("byte[256]", byteSummary.SummaryText);
        Assert.Contains("Array[600]", listSummary.SummaryText);
        Assert.DoesNotContain(fields, f => f.Path == "rawBytes[0]");
        Assert.Contains(fields, f => f.Path == "values[255]");
        Assert.DoesNotContain(fields, f => f.Path == "values[256]");

        byteLoadMore.LoadMoreCommand!.Execute();
        Assert.Contains(editor.Fields, f => f.Path == "rawBytes[0]");
        Assert.Contains(editor.Fields, f => f.Path == "rawBytes[63]");
        Assert.Contains(editor.Fields, f => f.Path == "rawBytes" && f.IsLoadMore);

        listLoadMore.LoadMoreCommand!.Execute();
        Assert.Contains(editor.Fields, f => f.Path == "values[256]");
        Assert.Contains(editor.Fields, f => f.Path == "values[511]");
        Assert.Contains(editor.Fields, f => f.Path == "values" && f.IsLoadMore);

        using var cancelEditor = new ManagedReferenceNodeEditor(
            rid: 2L,
            label: "#2 CancelNode",
            template,
            targets: Array.Empty<ManagedReferenceTarget>(),
            navigate: _ => { },
            layout);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await cancelEditor.LoadFieldsAsync(cts.Token);
        Assert.False(cancelEditor.IsLoadingFields);
        Assert.Empty(cancelEditor.AsyncFields);
    }

    [Fact]
    public async Task MonoBehaviourEditorViewModel_BatchesReplaceAllAndDebouncedOffUiFilterWithCancellation()
    {
        var extracted = Enumerable.Range(0, 600)
            .Select(i => new MonoBehaviourExtractedField($"field_{i:D3}", "int", i.ToString(CultureInfo.InvariantCulture), IsBool: false))
            .ToArray();
        using var vm = new MonoBehaviourEditorViewModel(
            "SampleBehaviour",
            "SampleScript",
            42L,
            new MonoBehaviourFieldExtractionResult(extracted, SkippedUnsupportedCount: 0, WasTruncated: false));

        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.FilteredFields.CollectionChanged += (_, e) => events.Add(e);

        vm.SearchText = "field_5";
        Assert.Single(events);
        Assert.Equal(100, vm.FilteredFields.Count);

        vm.SearchTextInput = "field_500";
        vm.SearchTextInput = "field_007";
        var applied = await WaitUntilAsync(
            () => vm.SearchText == "field_007" && vm.FilteredFields.Count == 1,
            TimeSpan.FromSeconds(5));
        Assert.True(applied, "Debounced MonoBehaviour editor filter did not converge to latest query.");
        Assert.Equal("field_007", vm.FilteredFields[0].FieldPath);
    }

    [Fact]
    public async Task MaterialEditorViewModel_BatchesReplaceAllAndDebouncedOffUiFilterWithCancellation()
    {
        var colors = Enumerable.Range(0, 400)
            .Select(i => new KeyValuePair<string, UnityColor>($"_Color_{i:D3}", new UnityColor(1f, 0.5f, 0.25f, 1f)))
            .ToArray();
        var floats = Enumerable.Range(0, 400)
            .Select(i => new KeyValuePair<string, float>($"_Float_{i:D3}", i * 0.1f))
            .ToArray();
        var textures = Enumerable.Range(0, 400)
            .Select(i => new MaterialEditorTextureSnapshot($"_Tex_{i:D3}", 0, i + 1, new Vector2(1f, 1f), new Vector2(0f, 0f)))
            .ToArray();
        var snapshot = new MaterialEditorSnapshot(
            MaterialName: "SampleMat",
            PathId: 1001L,
            Colors: colors,
            Floats: floats,
            Ints: Array.Empty<KeyValuePair<string, int>>(),
            Textures: textures,
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: -1,
            EnableInstancingVariants: false,
            DoubleSidedGI: false);

        using var vm = new MaterialEditorViewModel(snapshot);
        var colorEvents = 0;
        var scalarEvents = 0;
        var textureEvents = 0;
        vm.FilteredColors.CollectionChanged += (_, _) => colorEvents++;
        vm.FilteredScalars.CollectionChanged += (_, _) => scalarEvents++;
        vm.FilteredTextures.CollectionChanged += (_, _) => textureEvents++;

        vm.SearchText = "_3";
        Assert.Equal(1, colorEvents);
        Assert.Equal(1, scalarEvents);
        Assert.Equal(1, textureEvents);
        Assert.Equal(100, vm.FilteredColors.Count);
        Assert.Equal(100, vm.FilteredScalars.Count);
        Assert.Equal(100, vm.FilteredTextures.Count);

        vm.SearchTextInput = "_Color_399";
        vm.SearchTextInput = "_Color_005";
        var applied = await WaitUntilAsync(
            () => vm.SearchText == "_Color_005" && vm.FilteredColors.Count == 1,
            TimeSpan.FromSeconds(5));
        Assert.True(applied, "Debounced Material editor filter did not converge to latest query.");
        Assert.Equal("_Color_005", vm.FilteredColors[0].PropertyName);
    }

    [Fact]
    public async Task StructuredEditWorkbenchViewModel_ObjectFilterBatchesAndRefreshJournalsAsyncAppliesCleanly()
    {
        using var temp = new ScopedTempDir("as-virt-wb-");
        var bundleCopy = Path.Combine(temp.Root, "sample.unity3d");
        File.Copy(UnityFixtureCorpus.File(BundleFixtureRelativePath), bundleCopy);
        var journalDir = Path.Combine(temp.Root, "journals");

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());
        Assert.NotEmpty(vm.EditableObjects);

        var filterEvents = new List<NotifyCollectionChangedEventArgs>();
        vm.FilteredEditableObjects.CollectionChanged += (_, e) => filterEvents.Add(e);

        vm.ObjectFilterText = "TextAsset";
        Assert.Single(filterEvents);
        Assert.NotEmpty(vm.FilteredEditableObjects);

        await vm.RefreshJournalsAsync();
        Assert.Empty(vm.Journals);
    }

    [Fact]
    public async Task GlobalSearchDialogViewModel_LoadMoreResultsAsync_AppendsViaAddWithZeroReset()
    {
        var page1 = Enumerable.Range(0, 50)
            .Select(i => new GlobalSearchHit
            {
                AssetUniqueId = $"uid#{i:D4}",
                Name = $"Asset_{i:D4}",
                AssetType = ClassIDType.Texture2D,
                TypeName = "Texture2D",
                PathId = i + 1
            })
            .ToArray();
        var page2 = Enumerable.Range(0, 100)
            .Select(i => new GlobalSearchHit
            {
                AssetUniqueId = $"uid#{i:D4}",
                Name = $"Asset_{i:D4}",
                AssetType = ClassIDType.Texture2D,
                TypeName = "Texture2D",
                PathId = i + 1
            })
            .ToArray();

        using var vm = new GlobalSearchDialogViewModel(
            projectIndex: null,
            searchRunner: (query, _) =>
            {
                if (query.MaxResults <= GlobalSearchQuery.DefaultMaxResults)
                {
                    return new GlobalSearchResult
                    {
                        Hits = page1,
                        IsTruncated = true,
                        Summary = "50 results"
                    };
                }

                return new GlobalSearchResult
                {
                    Hits = page2,
                    IsTruncated = false,
                    Summary = "100 results"
                };
            });

        vm.QueryText = "Asset";
        await vm.ExecuteQueryCommand.ExecuteAsync();
        Assert.Equal(50, vm.Results.Count);
        Assert.True(vm.CanLoadMore);

        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.Results.CollectionChanged += (_, e) => events.Add(e);

        await vm.LoadMoreCommand.ExecuteAsync();

        var addEvent = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, addEvent.Action);
        Assert.Equal(50, addEvent.NewStartingIndex);
        Assert.Equal(50, addEvent.NewItems!.Count);
        Assert.Equal(100, vm.Results.Count);
    }

    [Fact]
    public void SceneExportDialogViewModel_Filtering1000Scenes_EmitsSingleCollectionChanged()
    {
        var scenes = Enumerable.Range(0, 1_000)
            .Select(i => new SceneExportCandidate
            {
                Id = $"scene#{i}",
                Name = $"Scene_{i:D4}",
                ScenePath = $"Assets/Scenes/Scene_{i:D4}.unity",
                SerializedFileName = "level0"
            })
            .ToArray();
        var vm = new SceneExportDialogViewModel(new SceneExportDialogRequest(scenes));
        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.FilteredScenes.CollectionChanged += (_, e) => events.Add(e);

        vm.SearchText = "Scene_09";

        Assert.Single(events);
        Assert.Equal(100, vm.FilteredScenes.Count);
    }

    [Fact]
    public void TaskCenterViewModel_ClosedPanelCoalescesBurstsAndFlushesOnOpenPreservingIdentity()
    {
        long nowTicks = 10_000;
        using var service = new TaskCenterService();
        using var vm = new TaskCenterViewModel(
            service,
            dispatchToUi: static a => a(),
            throttleMs: 50,
            clockTicksProvider: () => Interlocked.Read(ref nowTicks));

        Assert.False(vm.IsPanelOpen);
        var collectionEvents = 0;
        vm.Tasks.CollectionChanged += (_, _) => collectionEvents++;

        var handles = Enumerable.Range(0, 5)
            .Select(i => service.BeginTrackedTask(TaskCenterCategory.Export, $"Task_{i}", "init", startImmediately: true))
            .ToArray();

        for (var burst = 0; burst < 200; burst++)
        {
            if (burst % 40 == 0)
            {
                Interlocked.Add(ref nowTicks, 60);
            }

            handles[burst % handles.Length].ReportProgress((burst % 100), $"Item {burst}");
        }

        Interlocked.Add(ref nowTicks, 60);
        handles[0].ReportProgress(99, "Finalizing");

        Assert.Equal(0, collectionEvents);
        Assert.Equal(5, vm.TotalTaskCount);
        Assert.Equal(5, vm.ActiveTaskCount);

        vm.IsPanelOpen = true;
        Assert.Equal(5, vm.Tasks.Count);
        var initialById = vm.Tasks.ToDictionary(t => t.Id, t => t, StringComparer.Ordinal);

        Interlocked.Add(ref nowTicks, 60);
        handles[0].ReportProgress(100, "Updated");
        vm.FlushPendingUpdates();

        Assert.Equal(5, vm.Tasks.Count);
        foreach (var item in vm.Tasks)
        {
            Assert.Same(initialById[item.Id], item);
        }
    }

    [Fact]
    public void MainWindowViewModel_IndexingAndExportSnapshots_SyncToTaskCenterOncePerSnapshot()
    {
        using var taskService = new TaskCenterService();
        using var vm = new MainWindowViewModel(
            dialogService: null,
            dispatchToUi: static a => a(),
            taskCenterService: taskService);

        var indexingSnapshotCount = 0;
        var exportSnapshotCount = 0;
        var taskChangedCount = 0;
        vm.IndexingProgress.SnapshotApplied += () => indexingSnapshotCount++;
        vm.Export.SnapshotApplied += () => exportSnapshotCount++;
        taskService.TaskChanged += _ => Interlocked.Increment(ref taskChangedCount);

        vm.IndexingProgress.BeginIndexing(100, "a.assets");
        indexingSnapshotCount = 0;
        taskChangedCount = 0;

        vm.IndexingProgress.UpdateIndexingProgress(50, 100, "b.assets");
        Assert.Equal(1, indexingSnapshotCount);
        Assert.Equal(1, taskChangedCount);

        _ = vm.Export.BeginExport(ExportOperationMode.Convert, 100, "out", "Starting");
        exportSnapshotCount = 0;
        taskChangedCount = 0;

        vm.Export.ReportProgress(50, 100, "item_50", succeeded: 50, skipped: 0, failed: 0, force: true);
        Assert.Equal(1, exportSnapshotCount);
        Assert.Equal(1, taskChangedCount);
    }

    [Fact]
    public async Task GUILogger_Spills5000WarningsAndErrors_PreservesCountsCoalescesDialogsAndDeletesSpillFile()
    {
        var dialogMessages = new List<string>();
        var dialogLock = new object();
        var logger = new GUILogger(
            _ => { },
            showErrorDialog: (_, message) =>
            {
                lock (dialogLock)
                {
                    dialogMessages.Add(message);
                }
            },
            errorBatchDelay: TimeSpan.FromMilliseconds(40))
        {
            ShowErrorMessage = true
        };

        string? spillPath;
        try
        {
            for (var i = 0; i < 2_500; i++)
            {
                logger.Log(LoggerEvent.Warning, $"warn_{i}");
                logger.Log(LoggerEvent.Error, $"err_{i}");
            }

            Assert.Equal(2_500, logger.WarningCount);
            Assert.Equal(2_500, logger.ErrorCount);

            var warnings = logger.GetMessages(LoggerEvent.Warning);
            var errors = logger.GetMessages(LoggerEvent.Error);
            Assert.Equal(2_500, warnings.Length);
            Assert.Equal(2_500, errors.Length);
            Assert.Equal("warn_0", warnings[0]);
            Assert.Equal("warn_2499", warnings[^1]);
            Assert.Equal("err_0", errors[0]);
            Assert.Equal("err_2499", errors[^1]);

            spillPath = typeof(GUILogger)
                .GetField("_spillFilePath", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(logger) as string;
            Assert.False(string.IsNullOrWhiteSpace(spillPath));
            Assert.True(File.Exists(spillPath));

            var flushed = await WaitUntilAsync(() =>
            {
                lock (dialogLock)
                {
                    return SumReportedDialogErrors(dialogMessages) >= 2_500;
                }
            }, TimeSpan.FromSeconds(5));
            Assert.True(flushed, "Coalesced error dialogs did not flush all errors.");
            lock (dialogLock)
            {
                Assert.True(dialogMessages.Count < 2_500);
                Assert.Equal(2_500, SumReportedDialogErrors(dialogMessages));
            }
        }
        finally
        {
            logger.Dispose();
        }

        Assert.False(File.Exists(spillPath));
    }

    [Fact]
    public void UndoRedoHistory_And_EditHistoryViewModel_500MergedEditsEmitSingleChangedAndMinimalPropertyChanged()
    {
        var history = new UndoRedoHistory();
        var editVm = new EditHistoryViewModel();
        editVm.Attach(history);

        var historyChangedCount = 0;
        var vmPropertyChanges = new List<string?>();
        history.Changed += () => historyChangedCount++;
        editVm.PropertyChanged += (_, e) => vmPropertyChanges.Add(e.PropertyName);

        for (var i = 0; i < 500; i++)
        {
            history.Record(new MergeableTestEdit(i));
        }

        Assert.Equal(1, history.UndoCount);
        Assert.Equal(1, historyChangedCount);
        Assert.Equal(new[] { nameof(EditHistoryViewModel.CanUndo), nameof(EditHistoryViewModel.UndoToolTip) }, vmPropertyChanges);
    }

    [Fact]
    public async Task ModdingHubViewModel_ReloadFromStoreAsyncAndFiltering_BatchIntoSingleCollectionChanged()
    {
        using var temp = new ScopedTempDir("as-virt-modhub-");
        var store = new ModHistoryStore(Path.Combine(temp.Root, "history.json"));
        var queue = new ModBatchQueueService();

        for (var i = 0; i < 20; i++)
        {
            var manifest = new ModRestoreManifest(
                SchemaVersion: 1,
                InstallId: $"install_{i:D2}",
                ModId: $"mod_{i:D2}",
                ModName: $"entry_{i:D2}",
                ModVersion: "1.0.0",
                AppliedUtc: DateTimeOffset.UtcNow,
                TargetRootPath: temp.Root,
                PackageFileName: $"entry_{i:D2}.zip",
                Entries: Array.Empty<ModRestoreFileEntry>());
            store.RecordModInstall(new ModApplyResult(
                RestoreManifestPath: string.Empty,
                BackupDirectory: temp.Root,
                Manifest: manifest));
        }

        for (var i = 0; i < 40; i++)
        {
            store.RecordAssetEdit(new ModAssetEditHistoryEntry
            {
                Id = $"edit_{i:D2}",
                TimestampUtc = DateTimeOffset.UtcNow,
                ProjectRoot = temp.Root,
                AssetType = "TextAsset",
                AssetName = $"entry_{i:D2}",
                PathId = i + 1,
                SourceFilePath = Path.Combine(temp.Root, "sample.assets"),
                OutputFilePath = Path.Combine(temp.Root, $"out_{i:D2}.assets"),
                OutputDirectory = temp.Root,
                Summary = $"summary_{i:D2}"
            });
        }

        for (var i = 0; i < 15; i++)
        {
            queue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: Path.Combine(temp.Root, "sample.assets"),
                serializedEntryName: "entry0",
                assetType: "TextAsset",
                assetName: $"entry_{i:D2}",
                pathId: i + 1,
                summary: $"queued_{i:D2}",
                operation: new BatchTextAssetEdit("entry0", i + 1, Encoding.UTF8.GetBytes("data")),
                projectRoot: temp.Root));
        }

        using var vm = new ModdingHubViewModel(
            historyStore: store,
            currentProjectRoot: temp.Root,
            defaultBackupDirectory: Path.Combine(temp.Root, "backups"),
            batchQueue: queue);

        var installEvents = 0;
        var editEvents = 0;
        var queueEvents = 0;
        vm.FilteredModInstalls.CollectionChanged += (_, _) => installEvents++;
        vm.FilteredAssetEdits.CollectionChanged += (_, _) => editEvents++;
        vm.FilteredBatchQueueItems.CollectionChanged += (_, _) => queueEvents++;

        await vm.ReloadFromStoreAsync();
        Assert.Equal(1, installEvents);
        Assert.Equal(1, editEvents);
        Assert.Equal(1, queueEvents);

        installEvents = 0;
        editEvents = 0;
        queueEvents = 0;
        vm.SearchText = "entry_0";
        Assert.Equal(1, installEvents);
        Assert.Equal(1, editEvents);
        Assert.Equal(1, queueEvents);
        Assert.Equal(10, vm.FilteredModInstalls.Count);
        Assert.Equal(10, vm.FilteredAssetEdits.Count);
        Assert.Equal(10, vm.FilteredBatchQueueItems.Count);
    }

    [Fact]
    public async Task BuildDiffExternalMiddlewareAndAnimatorGraph_BatchCollectionReplacements()
    {
        var diffEntries = Enumerable.Range(0, 200)
            .Select(i => new SnapshotAssetDiffEntry
            {
                ChangeKind = SnapshotAssetChangeKind.Modified,
                SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                Confidence = SnapshotMatchConfidence.ExactIdentity,
                TargetAsset = new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "data.assets",
                    SerializedFileName = "data.assets",
                    PathId = i + 1,
                    Type = ClassIDType.Texture2D,
                    Name = $"Asset_{i:D3}",
                    ByteSize = 1024
                },
                Reason = "Modified bytes"
            })
            .ToArray();

        using var diffVm = new BuildDiffDialogViewModel(
            initialBaselinePath: "baseline",
            initialTargetPath: "target",
            diffRunner: (_, _, _, _) => new SnapshotBuildComparisonReport
            {
                AssetDiffs = diffEntries,
                ModifiedCount = diffEntries.Length
            });

        var diffEvents = 0;
        diffVm.FilteredResults.CollectionChanged += (_, _) => diffEvents++;
        await diffVm.RunDiffCommand.ExecuteAsync();
        Assert.Equal(1, diffEvents);
        Assert.Equal(200, diffVm.FilteredResults.Count);

        diffEvents = 0;
        diffVm.SearchText = "Asset_19";
        Assert.Equal(1, diffEvents);
        Assert.Equal(10, diffVm.FilteredResults.Count);

        using var temp = new ScopedTempDir("as-virt-mw-");
        for (var i = 0; i < 50; i++)
        {
            File.WriteAllText(Path.Combine(temp.Root, $"entry_{i:D2}.csv"), "k,v\na,b\n", Encoding.UTF8);
        }

        using var mwVm = new ExternalMiddlewareViewModel(initialRootDirectory: temp.Root);
        var mwEvents = 0;
        mwVm.FilteredResources.CollectionChanged += (_, _) => mwEvents++;
        var report = await mwVm.ScanAsync();
        Assert.NotNull(report);
        Assert.Equal(1, mwEvents);
        Assert.Equal(50, mwVm.FilteredResources.Count);

        mwEvents = 0;
        mwVm.SearchText = "entry_0";
        Assert.Equal(1, mwEvents);
        Assert.Equal(10, mwVm.FilteredResources.Count);

        var states = Enumerable.Range(0, 200)
            .Select(i => new AnimatorGraphState
            {
                StateIndex = i,
                Name = $"State_{i:D3}",
                FullPath = $"Base.State_{i:D3}",
                IsDefault = i == 0
            })
            .ToArray();
        var animDoc = new AnimatorGraphDocument
        {
            ControllerName = "SampleController",
            AssetKind = "AnimatorController",
            Layers = new[]
            {
                new AnimatorGraphLayer
                {
                    LayerIndex = 0,
                    Name = "Base",
                    DefaultWeight = 1f,
                    DefaultStateIndex = 0,
                    DefaultStateName = "State_000",
                    States = states
                }
            }
        };

        var animVm = new AnimatorGraphViewModel(animDoc);
        var animEvents = 0;
        animVm.FilteredStates.CollectionChanged += (_, _) => animEvents++;
        animVm.FilterText = "State_19";
        Assert.Equal(1, animEvents);
        Assert.Equal(10, animVm.FilteredStates.Count);
    }

    [Fact]
    public void AvaloniaAxaml_StaticVirtualizationAndMvvmGuard()
    {
        var repoRoot = FindRepoRoot();
        var avaloniaDir = Path.Combine(repoRoot, "AssetStudio.Avalonia");
        var axamlFiles = Directory.GetFiles(avaloniaDir, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(axamlFiles);

        var treeViewPattern = new Regex(@"<TreeView(\s|>)", RegexOptions.CultureInvariant);
        var clickAttrPattern = new Regex(@"\bClick=""", RegexOptions.CultureInvariant);

        foreach (var file in axamlFiles)
        {
            var content = File.ReadAllText(file);
            var relative = Path.GetRelativePath(repoRoot, file);
            Assert.False(treeViewPattern.IsMatch(content), $"Disallowed <TreeView found in {relative}.");
            Assert.False(clickAttrPattern.IsMatch(content), $"Disallowed Click=\" attribute found in {relative}.");
        }

        var mainWindowContent = File.ReadAllText(Path.Combine(avaloniaDir, "MainWindow.axaml"));
        var mainWindowVirtualizedControls = new[]
        {
            "SceneTreeView",
            "ContainersTreeView",
            "AssetGalleryListBox",
            "MonoBehaviourTreeView",
            "InspectorComponentsList",
            "ReferencedByListBox",
            "ReferencesListBox",
            "TaskCenterListBox"
        };

        foreach (var controlName in mainWindowVirtualizedControls)
        {
            var block = ExtractNamedListBoxBlock(mainWindowContent, controlName);
            Assert.Contains("<VirtualizingStackPanel", block, StringComparison.Ordinal);
        }

        var virtualizedViews = new[]
        {
            "GlobalSearchDialog.axaml",
            "SceneExportDialog.axaml",
            "StructuredInspectorWindow.axaml",
            "StructuredEditWorkbenchWindow.axaml",
            "ModdingHubWindow.axaml",
            "ExternalMiddlewareWindow.axaml",
            Path.Combine("Controls", "MonoBehaviourEditorPanel.axaml"),
            Path.Combine("Controls", "MaterialEditorPanel.axaml"),
            "UnreadableFilesWindow.axaml"
        };

        foreach (var relativePath in virtualizedViews)
        {
            var fullPath = Path.Combine(avaloniaDir, relativePath);
            var content = File.ReadAllText(fullPath);
            Assert.True(
                content.Contains("<VirtualizingStackPanel", StringComparison.Ordinal),
                $"Missing <VirtualizingStackPanel in {relativePath}.");
        }
    }

    private static AssetItem CreateSyntheticAssetItem(int index, ClassIDType type, string name, AssetStudio.Object? realObject = null)
    {
        var handle = new AssetHandle
        {
            UniqueID = $"uid#{index:D6}",
            SerializedFileName = "sample.assets",
            OriginalPath = "sample.assets",
            PathID = index + 1L,
            Type = type,
            Name = name,
            ByteSize = 64,
            RealObject = realObject
        };
        return new AssetItem(handle, index);
    }

    private static (ProjectIndex Index, List<AssetItem> Items) BuildSyntheticProjectIndex(int count)
    {
        var sourceFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sourceFile.unityVersion = "2022.3.10f1";
        sourceFile.fileName = "sample.assets";
        sourceFile.originalPath = "sample.assets";

        var projectIndex = new ProjectIndex();
        var items = new List<AssetItem>(count);
        for (var i = 0; i < count; i++)
        {
            var idx = projectIndex.AddRecord(
                serializedFileName: sourceFile.fileName,
                originalPath: sourceFile.originalPath,
                pathId: i + 1L,
                name: $"Asset_{i:D4}",
                type: ClassIDType.Texture2D,
                container: string.Empty,
                byteStart: i * 64L,
                byteSize: 64L,
                unityVersion: sourceFile.unityVersion,
                sourceFile: sourceFile,
                customUniqueId: $"uid#{i:D6}");
            items.Add(new AssetItem(projectIndex.MaterializeHandle(idx), idx));
        }

        _ = projectIndex.DrainPendingIndices();
        return (projectIndex, items);
    }

    private static List<AssetClassItem> BuildAssetClasses(int count)
    {
        var classes = new List<AssetClassItem>(count);
        for (var i = 0; i < count; i++)
        {
            classes.Add(CreateAssetClassItem(i, i + 1));
        }

        return classes;
    }

    private static AssetClassItem CreateAssetClassItem(int classId, int objectCount)
    {
        return new AssetClassItem
        {
            ClassID = classId,
            Name = $"Class_{classId:D4}",
            Namespace = "Sample",
            Assembly = "SampleAssembly",
            UnityVersion = "2022.3.10f1",
            SourceFile = "sample.assets",
            SourceKind = "SerializedFile",
            ObjectCount = objectCount
        };
    }

    private static AssetReferenceItem CreateReferenceItem(
        string uniqueId,
        AssetReferenceDirection direction,
        ClassIDType type = ClassIDType.GameObject)
    {
        return new AssetReferenceItem
        {
            AssetUniqueId = uniqueId,
            Name = uniqueId,
            AssetType = type,
            TypeName = AssetItem.GetCachedTypeString(type),
            Relation = "PPtr",
            PathId = Math.Abs(uniqueId.GetHashCode(StringComparison.Ordinal)) + 1L,
            SerializedFileName = "sample.assets",
            Direction = direction
        };
    }

    private static AssetReferenceBrowser CreateTestReferenceBrowser(int countPerDirection)
    {
        return AssetReferenceBrowser.FromLoadedAssets(emit =>
        {
            for (var i = 0; i < countPerDirection; i++)
            {
                emit(CreateReferenceItem($"in#{i:D4}", AssetReferenceDirection.ReferencedBy));
                emit(CreateReferenceItem($"out#{i:D4}", AssetReferenceDirection.References));
            }
        });
    }

    private static (GameObjectNode Root, List<GameObjectNode> ExpandableNodes) BuildExpandableChainTree(int internalNodeCount)
    {
        var nodes = new List<GameObjectNode>(internalNodeCount);
        var root = new GameObjectNode { Name = "Root" };
        nodes.Add(root);
        var current = root;
        for (var i = 1; i < internalNodeCount; i++)
        {
            var next = new GameObjectNode { Name = $"Branch_{i}" };
            current.AddChild(next);
            nodes.Add(next);
            current = next;
        }

        current.AddChild(new GameObjectNode { Name = "Leaf" });
        return (root, nodes);
    }

    private static int SumReportedDialogErrors(IReadOnlyList<string> messages)
    {
        var total = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            const string marker = " errors occurred.";
            var markerIdx = msg.IndexOf(marker, StringComparison.Ordinal);
            if (markerIdx > 0 && int.TryParse(msg.AsSpan(0, markerIdx), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            {
                total += count;
            }
            else
            {
                total += 1;
            }
        }

        return total;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "AssetStudio.Avalonia"))
                && Directory.Exists(Path.Combine(dir.FullName, "AssetStudio.Tests")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root from test base directory.");
    }

    private static string ExtractNamedListBoxBlock(string axaml, string controlName)
    {
        var marker = $"x:Name=\"{controlName}\"";
        var nameIdx = axaml.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(nameIdx >= 0, $"Control '{controlName}' not found in MainWindow.axaml.");

        var openIdx = axaml.LastIndexOf("<ListBox", nameIdx, StringComparison.Ordinal);
        Assert.True(openIdx >= 0, $"Opening <ListBox tag for '{controlName}' not found.");

        var depth = 0;
        var pos = openIdx;
        while (pos < axaml.Length)
        {
            var nextOpen = axaml.IndexOf("<ListBox", pos, StringComparison.Ordinal);
            var nextClose = axaml.IndexOf("</ListBox>", pos, StringComparison.Ordinal);
            Assert.True(nextClose >= 0, $"Closing </ListBox> tag for '{controlName}' not found.");

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                var afterTag = nextOpen + "<ListBox".Length;
                if (afterTag < axaml.Length && (char.IsWhiteSpace(axaml[afterTag]) || axaml[afterTag] == '>'))
                {
                    var tagEnd = axaml.IndexOf('>', nextOpen);
                    Assert.True(tagEnd >= 0, $"Malformed <ListBox tag near '{controlName}'.");
                    if (axaml[tagEnd - 1] != '/')
                    {
                        depth++;
                    }
                    pos = tagEnd + 1;
                    continue;
                }

                pos = afterTag;
                continue;
            }

            depth--;
            var closeEnd = nextClose + "</ListBox>".Length;
            if (depth == 0)
            {
                return axaml.Substring(openIdx, closeEnd - openIdx);
            }

            pos = closeEnd;
        }

        throw new InvalidOperationException($"Unbalanced <ListBox> tags around '{controlName}'.");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        return predicate();
    }

    private sealed class TrackingDisposableBitmap : IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class MergeableTestEdit : IUndoableEdit
    {
        public int Value { get; private set; }

        public MergeableTestEdit(int initialValue)
        {
            Value = initialValue;
        }

        public string Description => "Drag edit";

        public void Undo()
        {
        }

        public void Redo()
        {
        }

        public bool TryMerge(IUndoableEdit next)
        {
            if (next is MergeableTestEdit other)
            {
                Value = other.Value;
                return true;
            }

            return false;
        }
    }

    private sealed class ScopedTempDir : IDisposable
    {
        public string Root { get; }

        public ScopedTempDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
