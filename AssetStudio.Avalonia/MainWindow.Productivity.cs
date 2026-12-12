#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private WorkspaceProductivityStore? _productivityStore;

    internal WorkspaceProductivityStore ProductivityStore =>
        _productivityStore ??= WorkspaceProductivityStore.Shared;

    internal string GetCurrentProductivityProjectKey()
    {
        var candidate = ViewModel.ProjectSession.ProjectFolderPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = projectContext?.Project?.ProjectRoot;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = GetCurrentCacheFolderPath();
        }

        if (string.IsNullOrWhiteSpace(candidate) && assetsManager.assetsFileList.Count > 0)
        {
            candidate = assetsManager.assetsFileList[0]?.originalPath;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "default-workspace";
        }

        var trimmed = candidate.Trim();
        try
        {
            var fullPath = Path.GetFullPath(trimmed);
            return WorkspaceProductivityStore.NormalizeProjectKey(fullPath);
        }
        catch
        {
            return WorkspaceProductivityStore.NormalizeProjectKey(trimmed);
        }
    }

    internal bool IsAssetBookmarked(string? uniqueId)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        return ProductivityStore.IsBookmarked(GetCurrentProductivityProjectKey(), uniqueId);
    }

    internal void ToggleSelectedAssetBookmarkCommandHandler()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var item = AssetListDataGrid?.SelectedItem as AssetItem ?? assetContextItem;
        if (item == null)
        {
            StatusStripUpdate("Select an asset in the Asset List to toggle bookmark.");
            return;
        }

        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            StatusStripUpdate("Selected asset does not have a stable UniqueID to bookmark.");
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var sourceFile = ResolveAssetSourceFileName(item);
        var added = ProductivityStore.ToggleBookmark(
            projectKey,
            uniqueId,
            item.Name,
            item.DisplayType,
            sourceFile,
            item.PathID,
            item.Container);

        StatusStripUpdate(added
            ? $"Bookmarked {item.DisplayType}: {item.Name}"
            : $"Removed bookmark: {item.Name}");
    }

    internal void RecordRecentAssetSelection(AssetItem? item)
    {
        if (item == null || IsWindowClosingOrClosed)
        {
            return;
        }

        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var sourceFile = ResolveAssetSourceFileName(item);
        ProductivityStore.RecordRecentAsset(
            projectKey,
            uniqueId,
            item.Name,
            item.DisplayType,
            sourceFile,
            item.PathID,
            item.Container);
    }

    internal SavedFilterQueryEntry SaveCurrentAssetListFilterQuery(string? name = null, bool globalScope = false)
    {
        var projectKey = globalScope ? string.Empty : GetCurrentProductivityProjectKey();
        var queryText = listSearch?.Text?.Trim() ?? ViewModel.AssetList.SearchText?.Trim() ?? string.Empty;

        var typeFilter = string.Empty;
        if (filterTypeAll != null && filterTypeAll.IsChecked != true)
        {
            var selectedTypeNames = GetFilterTypeItems()
                .Where(x => x.IsChecked == true && x.Tag is ClassIDType)
                .Select(x => ((ClassIDType)x.Tag!).ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (selectedTypeNames.Length > 0)
            {
                typeFilter = string.Join(", ", selectedTypeNames);
            }
        }

        var resolvedName = string.IsNullOrWhiteSpace(name)
            ? BuildDefaultSavedFilterName(queryText, typeFilter)
            : name.Trim();

        var saved = ProductivityStore.SaveFilterQuery(new SavedFilterQueryEntry
        {
            Name = resolvedName,
            ProjectKey = projectKey,
            QueryText = queryText,
            TypeFilter = typeFilter
        });

        StatusStripUpdate($"Saved filter query: {saved.Name}");
        return saved;
    }

    internal async Task OpenCommandPaletteCommandHandlerAsync(string initialQuery = "")
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var commands = BuildCommandPaletteCommands(projectKey);
        var modifiedTargets = SnapshotModifiedAssetTargets();
        var assetSource = BuildCommandPaletteAssetSource(modifiedTargets);

        var vm = new CommandPaletteViewModel(
            commands: commands,
            assets: null,
            store: ProductivityStore,
            projectKey: projectKey,
            bookmarks: null,
            recentAssets: null,
            savedFilters: null,
            assetSource: assetSource,
            initialQuery: initialQuery);

        var window = new CommandPaletteWindow(vm);
        CommandPaletteSelectionResult? selection;
        if (IsVisible)
        {
            selection = await window.ShowDialog<CommandPaletteSelectionResult?>(this);
        }
        else
        {
            window.Show();
            return;
        }

        selection ??= vm.Result;
        if (selection == null || selection.Kind == CommandPaletteResultKind.Cancelled || IsWindowClosingOrClosed)
        {
            return;
        }

        await DispatchCommandPaletteSelectionAsync(selection, projectKey);
    }

    internal void ApplySavedFilterQueryToAssetList(SavedFilterQueryEntry? query)
    {
        if (query == null || IsWindowClosingOrClosed)
        {
            return;
        }

        PrioritizeUserInteraction();
        listSearchDebounce?.Cancel();

        if (LeftTabControl != null && LeftTabControl.SelectedIndex != 1)
        {
            LeftTabControl.SelectedIndex = 1;
        }

        ViewModel.AssetList.ClearClassFilterOverride();

        var parsedTypes = ParseSavedTypeFilter(query.TypeFilter);
        ApplyTypeFilterSelectionToUi(parsedTypes);

        var searchText = query.QueryText?.Trim() ?? string.Empty;
        ViewModel.AssetList.SearchText = searchText;
        if (listSearch != null && !string.Equals(listSearch.Text ?? string.Empty, searchText, StringComparison.Ordinal))
        {
            listSearch.Text = searchText;
            // Cancel the 800ms debounce fired by setting listSearch.Text so our filter runs immediately.
            listSearchDebounce?.Cancel();
        }

        var spec = AssetAdvancedFilterEngine.FromSavedQuery(query);
        var parsedQuery = spec.GetParsed();
        var needsAdvancedEngine = query.FavoritesOnly
            || query.ModifiedOnly
            || query.UseRegex
            || query.MinByteSize.HasValue
            || query.MaxByteSize.HasValue
            || !string.IsNullOrWhiteSpace(query.ContainerFilter)
            || parsedQuery.HasStructuredTokens;

        if (!needsAdvancedEngine)
        {
            _ = FilterAssetListAsync(CancellationToken.None);
            StatusStripUpdate($"Applied saved filter: {query.Name}");
            return;
        }

        if (parsedQuery.HasError)
        {
            StatusStripUpdate($"Saved filter '{query.Name}' error: {parsedQuery.DiagnosticError}");
            return;
        }

        _ = ApplyAdvancedSavedFilterQueryAsync(query, spec);
    }

    internal async Task<bool> TryApplyAdvancedInlineAssetListFilterAsync(string? rawSearchText, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(rawSearchText))
        {
            return false;
        }

        var parsed = AssetAdvancedFilterEngine.Parse(rawSearchText);
        if (!parsed.HasStructuredTokens)
        {
            return false;
        }

        if (parsed.HasError)
        {
            StatusStripUpdate($"Filter syntax error: {parsed.DiagnosticError}");
            return true;
        }

        var activeTypeNames = string.Empty;
        if (filterTypeAll != null && filterTypeAll.IsChecked != true)
        {
            var checkedTypes = GetFilterTypeItems()
                .Where(x => x.IsChecked == true && x.Tag is ClassIDType)
                .Select(x => ((ClassIDType)x.Tag!).ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (checkedTypes.Length > 0)
            {
                activeTypeNames = string.Join(", ", checkedTypes);
            }
        }

        var inlineQuery = new SavedFilterQueryEntry
        {
            Name = rawSearchText.Trim(),
            QueryText = rawSearchText.Trim(),
            TypeFilter = activeTypeNames
        };
        var spec = AssetAdvancedFilterEngine.FromSavedQuery(inlineQuery);
        token.ThrowIfCancellationRequested();
        await ApplyAdvancedSavedFilterQueryAsync(inlineQuery, spec);
        return true;
    }

    private async Task DispatchCommandPaletteSelectionAsync(CommandPaletteSelectionResult selection, string projectKey)
    {
        switch (selection.Kind)
        {
            case CommandPaletteResultKind.ExecutedCommand when selection.Command?.ExecuteAsync != null:
                try
                {
                    await selection.Command.ExecuteAsync();
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Error, $"Command '{selection.Command.Title}' failed: {ex.Message}");
                    StatusStripUpdate($"Command failed: {selection.Command.Title}");
                }
                break;

            case CommandPaletteResultKind.NavigateToAsset when selection.Asset != null:
            {
                var asset = selection.Asset;
                var referenceItem = new AssetReferenceItem
                {
                    AssetUniqueId = asset.UniqueId,
                    Name = asset.Name,
                    AssetType = asset.AssetType,
                    TypeName = asset.TypeName,
                    Relation = "Quick Search",
                    PathId = asset.PathId,
                    SerializedFileName = asset.SourceFile,
                    Direction = AssetReferenceDirection.ReferencedBy
                };

                await NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true);

                if (!string.IsNullOrWhiteSpace(asset.UniqueId))
                {
                    ProductivityStore.RecordRecentAsset(
                        projectKey,
                        asset.UniqueId,
                        asset.Name,
                        asset.TypeName,
                        asset.SourceFile,
                        asset.PathId,
                        asset.Container);
                }
                break;
            }

            case CommandPaletteResultKind.ApplySavedFilter when selection.SavedFilter != null:
                ApplySavedFilterQueryToAssetList(selection.SavedFilter);
                break;
        }
    }

    private async Task ApplyAdvancedSavedFilterQueryAsync(SavedFilterQueryEntry query, AssetAdvancedFilterSpec spec)
    {
        try
        {
            var projectKey = GetCurrentProductivityProjectKey();
            var bookmarkedIds = ProductivityStore.GetBookmarkedUniqueIds(projectKey);
            var modifiedTargets = SnapshotModifiedAssetTargets();

            if (_isArenaAssetListMode)
            {
                var arena = assetsManager.ProjectIndex.Arena;
                var exportableIndices = SnapshotExportableArenaIndices();

                var matchedIndices = await Task.Run(() =>
                {
                    var matched = new List<int>(Math.Min(exportableIndices.Length, 1024));
                    for (var i = 0; i < exportableIndices.Length; i++)
                    {
                        var arenaIndex = exportableIndices[i];
                        var uniqueId = arena.GetUniqueId(arenaIndex);
                        var type = arena.GetType(arenaIndex);
                        var sourceFile = arena.GetSerializedFileName(arenaIndex);
                        var pathId = arena.GetPathId(arenaIndex);

                        var target = new AssetFilterTarget(
                            UniqueId: uniqueId,
                            Name: arena.GetName(arenaIndex),
                            TypeName: AssetItem.GetCachedTypeString(type),
                            SourceFile: sourceFile,
                            Container: arena.GetContainer(arenaIndex),
                            PathId: pathId,
                            ByteSize: arena.GetByteSize(arenaIndex),
                            IsBookmarked: bookmarkedIds.Contains(uniqueId),
                            IsModified: IsAssetModified(modifiedTargets, sourceFile, pathId));

                        if (AssetAdvancedFilterEngine.Matches(spec, target))
                        {
                            matched.Add(arenaIndex);
                        }
                    }

                    return matched.ToArray();
                });

                if (IsWindowClosingOrClosed)
                {
                    return;
                }

                isRefreshingFilterList = true;
                try
                {
                    var isStrictlyIncreasing = IsStrictlyIncreasingIndices(matchedIndices, matchedIndices.Length);
                    var isIdentity = IsIdentityArenaIndices(matchedIndices, matchedIndices.Length);
                    ApplyVisibleArenaIndices(matchedIndices, matchedIndices.Length, isStrictlyIncreasing, isIdentity);
                }
                finally
                {
                    isRefreshingFilterList = false;
                }

                StatusStripUpdate($"Applied saved filter '{query.Name}': {matchedIndices.Length:N0} matching asset(s).");
                return;
            }

            var eagerSnapshot = _eagerExportableAssets.ToList();
            var filteredEager = await Task.Run(() =>
            {
                var matched = new List<AssetItem>(Math.Min(eagerSnapshot.Count, 1024));
                for (var i = 0; i < eagerSnapshot.Count; i++)
                {
                    var item = eagerSnapshot[i];
                    var uniqueId = ResolveCanonicalAssetUniqueId(item);
                    var sourceFile = ResolveAssetSourceFileName(item);
                    var target = new AssetFilterTarget(
                        UniqueId: uniqueId,
                        Name: item.Name,
                        TypeName: item.TypeString,
                        SourceFile: sourceFile,
                        Container: item.Container,
                        PathId: item.PathID,
                        ByteSize: item.FullSize > 0 ? item.FullSize : item.Size,
                        IsBookmarked: bookmarkedIds.Contains(uniqueId),
                        IsModified: IsAssetModified(modifiedTargets, sourceFile, item.PathID));

                    if (AssetAdvancedFilterEngine.Matches(spec, target))
                    {
                        matched.Add(item);
                    }
                }

                return matched;
            });

            if (IsWindowClosingOrClosed)
            {
                return;
            }

            isRefreshingFilterList = true;
            try
            {
                ReplaceVisibleAssetsOwned(filteredEager);
            }
            finally
            {
                isRefreshingFilterList = false;
            }

            StatusStripUpdate($"Applied saved filter '{query.Name}': {filteredEager.Count:N0} matching asset(s).");
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Failed to apply saved filter '{query.Name}': {ex.Message}");
            StatusStripUpdate($"Failed to apply saved filter '{query.Name}'.");
        }
    }

    private void ApplyTypeFilterSelectionToUi(HashSet<ClassIDType> selectedTypes)
    {
        updatingFilterTypeMenu = true;
        try
        {
            if (selectedTypes.Count == 0)
            {
                if (filterTypeAll != null)
                {
                    filterTypeAll.IsChecked = true;
                }

                foreach (var menuItem in GetFilterTypeItems())
                {
                    menuItem.IsChecked = false;
                }

                ViewModel.AssetList.SelectAllClassTypes();
            }
            else
            {
                if (filterTypeAll != null)
                {
                    filterTypeAll.IsChecked = false;
                }

                foreach (var menuItem in GetFilterTypeItems())
                {
                    menuItem.IsChecked = menuItem.Tag is ClassIDType cid && selectedTypes.Contains(cid);
                }

                ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
            }
        }
        finally
        {
            updatingFilterTypeMenu = false;
        }
    }

    private ICommandPaletteAssetSource BuildCommandPaletteAssetSource(HashSet<(string FileKey, long PathId)> modifiedTargets)
    {
        if (_isArenaAssetListMode && assetsManager.ProjectIndex.Count > 0)
        {
            var exportableIndices = SnapshotExportableArenaIndices();
            return new ArenaCommandPaletteAssetSource(assetsManager.ProjectIndex.Arena, exportableIndices, modifiedTargets);
        }

        var eager = _eagerExportableAssets;
        if (eager.Count == 0 && assetsManager.ProjectIndex.Count > 0)
        {
            return new ArenaCommandPaletteAssetSource(assetsManager.ProjectIndex.Arena, exportableIndices: null, modifiedTargets);
        }

        var descriptors = new List<CommandPaletteAssetDescriptor>(eager.Count);
        for (var i = 0; i < eager.Count; i++)
        {
            var item = eager[i];
            var uniqueId = ResolveCanonicalAssetUniqueId(item);
            var sourceFile = ResolveAssetSourceFileName(item);
            descriptors.Add(new CommandPaletteAssetDescriptor
            {
                UniqueId = uniqueId,
                Name = item.Name,
                TypeName = item.TypeString,
                AssetType = item.Type,
                SourceFile = sourceFile,
                Container = item.Container,
                PathId = item.PathID,
                ByteSize = item.FullSize > 0 ? item.FullSize : item.Size,
                IsModified = IsAssetModified(modifiedTargets, sourceFile, item.PathID)
            });
        }

        return new ListCommandPaletteAssetSource(descriptors);
    }

    private IReadOnlyList<CommandPaletteCommandDescriptor> BuildCommandPaletteCommands(string projectKey)
    {
        return new List<CommandPaletteCommandDescriptor>
        {
            new()
            {
                Id = "search.global",
                Title = "Global Project Search",
                Category = "Search",
                Description = "Search across indexed assets, GUIDs, PathIDs, and TextAsset contents",
                ShortcutHint = "Ctrl+Shift+F",
                Keywords = "find query textasset guid pathid",
                ExecuteAsync = OpenGlobalSearchDialogCommandHandlerAsync
            },
            new()
            {
                Id = "search.usage-graph",
                Title = "Query Selected Asset Usage Graph",
                Category = "Analysis",
                Description = "Inspect semantic references and reverse usage for the selected asset",
                Keywords = "references dependencies shader material mesh",
                ExecuteAsync = QuerySelectedAssetGraphUsageCommandHandlerAsync
            },
            new()
            {
                Id = "tools.build-diff",
                Title = "Build Diff / Version Comparison",
                Category = "Analysis",
                Description = "Compare assets between two builds or snapshots",
                Keywords = "compare diff delta changes",
                ExecuteAsync = OpenBuildDiffDialogCommandHandlerAsync
            },
            new()
            {
                Id = "tools.external-middleware",
                Title = "External Middleware Browser",
                Category = "Tools",
                Description = "Inspect external audio banks, video media, and middleware packages",
                Keywords = "wwise fmod criware usm bnk awb media",
                ExecuteAsync = OpenExternalMiddlewareCommandHandlerAsync
            },
            new()
            {
                Id = "tools.modding-hub",
                Title = "Modding Hub & Restore Manager",
                Category = "Modding",
                Description = "Manage applied .asmod packages, backups, batch queue, and 1-click restore",
                ShortcutHint = "Ctrl+Shift+M",
                Keywords = "mod patch backup restore queue history",
                ExecuteAsync = OpenModdingHubCommandHandlerAsync
            },
            new()
            {
                Id = "tools.structured-edit-workbench",
                Title = "Structured Edit & Transaction Workbench",
                Category = "Modding",
                Description = "Stage TypeTree/Transform edits, repack bundles safely with WAL journals, and run round-trip verification",
                ShortcutHint = "Ctrl+Shift+E",
                Keywords = "transaction repack verify roundtrip edit field transform journal rollback",
                ExecuteAsync = OpenStructuredEditWorkbenchCommandHandlerAsync
            },
            new()
            {
                Id = "tools.structured-inspector",
                Title = "Structured Object & Component Inspector",
                Category = "Inspection",
                Description = "Inspect multi-component GameObjects/assets with field search, clickable PPtr links, copy paths, and JSON/CSV export",
                ShortcutHint = "Ctrl+Shift+I",
                Keywords = "inspector component monobehaviour pptr field path csv json",
                ExecuteAsync = OpenStructuredInspectorCommandHandlerAsync
            },
            new()
            {
                Id = "tools.export-sanitized-diagnostics",
                Title = "Export Sanitized Diagnostic Report",
                Category = "Diagnostics",
                Description = "Export shareable JSON or text error/diagnostic report with personal paths, machine names, and secrets redacted",
                Keywords = "bug report crash log sanitize redact diagnostic export",
                ExecuteAsync = ExportSanitizedDiagnosticReportCommandHandlerAsync
            },
            new()
            {
                Id = "tools.plugin-manager",
                Title = "Plugin Manager",
                Category = "Tools",
                Description = "Inspect and manage installed AssetStudio plugins and analyzers",
                Keywords = "extensions analyzer plugin",
                ExecuteAsync = OpenPluginManagerCommandHandlerAsync
            },
            new()
            {
                Id = "tools.animator-graph",
                Title = "Animator Graph Viewer",
                Category = "Analysis",
                Description = "Inspect AnimatorController states, layers, and clip overrides",
                Keywords = "animation state machine controller clip",
                ExecuteAsync = OpenAnimatorGraphDialogCommandHandlerAsync
            },
            new()
            {
                Id = "preview.scene3d",
                Title = "Open Full Scene 3D Preview",
                Category = "Preview",
                Description = "Render the selected scene or hierarchy in the interactive 3D viewport",
                Keywords = "viewport 3d mesh camera",
                ExecuteAsync = OpenFullScene3DPreviewCommandHandlerAsync
            },
            new()
            {
                Id = "preview.live2d",
                Title = "Open Live2D Interactive Preview",
                Category = "Preview",
                Description = "Preview detected Live2D moc3 models, motions, and expressions",
                Keywords = "moc3 cubism 2d animation",
                ExecuteAsync = OpenLive2DInteractivePreviewCommandHandlerAsync
            },
            new()
            {
                Id = "workspace.toggle-bookmark",
                Title = "Toggle Bookmark on Selected Asset",
                Category = "Workspace",
                Description = "Star or unstar the currently selected asset in the Asset List",
                ShortcutHint = "Ctrl+D",
                Keywords = "favorite star pin bookmark",
                ExecuteAsync = () =>
                {
                    ToggleSelectedAssetBookmarkCommandHandler();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "workspace.save-current-filter",
                Title = "Save Current Asset List Filter",
                Category = "Workspace",
                Description = "Save the active Asset List search text and type filter for quick reuse",
                Keywords = "preset filter query save",
                ExecuteAsync = () =>
                {
                    SaveCurrentAssetListFilterQuery();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "workspace.clear-filters",
                Title = "Clear Asset List Filters",
                Category = "Workspace",
                Description = "Reset Asset List search box and type filters to show all assets",
                Keywords = "reset search filter show all",
                ExecuteAsync = ClearAssetListFiltersForNavigationAsync
            },
            new()
            {
                Id = "workspace.clear-recent",
                Title = "Clear Recent Assets History",
                Category = "Workspace",
                Description = "Clear the recent assets list for the current project",
                Keywords = "history recent clean",
                ExecuteAsync = () =>
                {
                    var removed = ProductivityStore.ClearRecentAssets(projectKey);
                    StatusStripUpdate($"Cleared {removed} recent asset history entry(ies).");
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "navigation.back",
                Title = "Navigate Back",
                Category = "Navigation",
                Description = "Jump to the previous asset in navigation history",
                ShortcutHint = "Alt+Left",
                Keywords = "history previous back",
                CanExecute = () => ViewModel.NavigateBackCommand.CanExecute(),
                ExecuteAsync = NavigateBackCommandHandlerAsync
            },
            new()
            {
                Id = "navigation.forward",
                Title = "Navigate Forward",
                Category = "Navigation",
                Description = "Jump to the next asset in navigation history",
                ShortcutHint = "Alt+Right",
                Keywords = "history next forward",
                CanExecute = () => ViewModel.NavigateForwardCommand.CanExecute(),
                ExecuteAsync = NavigateForwardCommandHandlerAsync
            },
            new()
            {
                Id = "file.load-folder",
                Title = "Load Folder (Lazy Indexed)",
                Category = "File",
                Description = "Open a Unity game or asset folder using lazy indexing",
                Keywords = "open project directory folder",
                ExecuteAsync = LoadFolderCommandHandlerAsync
            },
            new()
            {
                Id = "file.load-file",
                Title = "Load File",
                Category = "File",
                Description = "Open one or more individual Unity asset or bundle files",
                Keywords = "open bundle assets file",
                ExecuteAsync = LoadFileCommandHandlerAsync
            },
            new()
            {
                Id = "file.project-manager",
                Title = "Open Project Manager",
                Category = "File",
                Description = "Return to the Project Manager hub",
                Keywords = "projects switch workspace",
                ExecuteAsync = ReturnToProjectManagerCommandHandlerAsync
            },
            new()
            {
                Id = "export.selected",
                Title = "Export Selected Assets",
                Category = "Export",
                Description = "Convert and export currently selected assets",
                Keywords = "extract save selected",
                ExecuteAsync = () => ExportAssets(GetSelectedAssets(), ExportMode.Convert)
            },
            new()
            {
                Id = "export.filtered",
                Title = "Export Filtered Assets",
                Category = "Export",
                Description = "Convert and export all assets matching the current Asset List filter",
                Keywords = "extract save filtered",
                ExecuteAsync = () => ExportFilteredAssetsAsync(ExportMode.Convert)
            },
            new()
            {
                Id = "options.export-options",
                Title = "Export Options",
                Category = "Options",
                Description = "Configure asset conversion and export settings",
                Keywords = "settings preferences fbx png wav",
                ExecuteAsync = ShowExportOptionsCommandHandlerAsync
            },
            new()
            {
                Id = "options.decryption",
                Title = "Decryption & Custom Header Settings",
                Category = "Options",
                Description = "Configure bundle decryption keys and profiles",
                Keywords = "xor key decrypt header profile",
                ExecuteAsync = OpenDecryptionSettingsCommandHandlerAsync
            },
            new()
            {
                Id = "options.clear-cache",
                Title = "Clear Project Cache",
                Category = "Options",
                Description = "Clear cached index, preview thumbnails, and geometry caches for this project",
                Keywords = "sqlite cache reset disk",
                ExecuteAsync = ClearCurrentProjectCacheCommandHandlerAsync
            }
        };
    }

    private static string ResolveCanonicalAssetUniqueId(AssetItem item)
    {
        if (item.Handle != null && !string.IsNullOrWhiteSpace(item.Handle.UniqueID))
        {
            return item.Handle.UniqueID;
        }

        if (item.SourceFile != null)
        {
            return AssetHandle.BuildUniqueID(item.SourceFile, item.PathID);
        }

        return item.UniqueID ?? string.Empty;
    }

    private static string ResolveAssetSourceFileName(AssetItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Handle?.SerializedFileName))
        {
            return item.Handle.SerializedFileName;
        }

        return item.SourceFile?.fileName ?? string.Empty;
    }

    private static HashSet<ClassIDType> ParseSavedTypeFilter(string? rawTypeFilter)
    {
        var result = new HashSet<ClassIDType>();
        if (string.IsNullOrWhiteSpace(rawTypeFilter))
        {
            return result;
        }

        var trimmed = rawTypeFilter.Trim();
        if (string.Equals(trimmed, "All Types", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return result;
        }

        var parts = trimmed.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (Enum.TryParse<ClassIDType>(part, ignoreCase: true, out var classId))
            {
                result.Add(classId);
            }
        }

        return result;
    }

    private static string BuildDefaultSavedFilterName(string queryText, string typeFilter)
    {
        if (!string.IsNullOrWhiteSpace(typeFilter) && !string.IsNullOrWhiteSpace(queryText))
        {
            return $"{typeFilter}: {queryText}";
        }

        if (!string.IsNullOrWhiteSpace(queryText))
        {
            return queryText;
        }

        if (!string.IsNullOrWhiteSpace(typeFilter))
        {
            return $"Type: {typeFilter}";
        }

        return $"Filter {DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
    }

    private static HashSet<(string FileKey, long PathId)> SnapshotModifiedAssetTargets()
    {
        var set = new HashSet<(string FileKey, long PathId)>();
        var queued = ModBatchQueueService.Default.GetSnapshot();
        for (var i = 0; i < queued.Count; i++)
        {
            var entry = queued[i];
            if (!string.IsNullOrWhiteSpace(entry.SerializedEntryName))
            {
                set.Add((AssetIndexArena.NormalizeSerializedFileName(entry.SerializedEntryName).ToLowerInvariant(), entry.PathId));
            }

            var leaf = Path.GetFileName(entry.SourceFilePath);
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                set.Add((AssetIndexArena.NormalizeSerializedFileName(leaf).ToLowerInvariant(), entry.PathId));
            }
        }

        return set;
    }

    private static bool IsAssetModified(HashSet<(string FileKey, long PathId)> modifiedTargets, string? sourceFile, long pathId)
    {
        if (modifiedTargets.Count == 0 || string.IsNullOrWhiteSpace(sourceFile))
        {
            return false;
        }

        var normalized = AssetIndexArena.NormalizeSerializedFileName(sourceFile).ToLowerInvariant();
        return modifiedTargets.Contains((normalized, pathId));
    }

    private sealed class ArenaCommandPaletteAssetSource : ICommandPaletteAssetSource
    {
        private readonly AssetIndexArena _arena;
        private readonly int[]? _exportableIndices;
        private readonly HashSet<(string FileKey, long PathId)> _modifiedTargets;

        public ArenaCommandPaletteAssetSource(
            AssetIndexArena arena,
            int[]? exportableIndices,
            HashSet<(string FileKey, long PathId)> modifiedTargets)
        {
            _arena = arena;
            _exportableIndices = exportableIndices is { Length: > 0 } ? exportableIndices : null;
            _modifiedTargets = modifiedTargets;
        }

        public int Count => _exportableIndices?.Length ?? _arena.Count;

        private int MapIndex(int index) => _exportableIndices != null ? _exportableIndices[index] : index;

        public string GetName(int index) => _arena.GetName(MapIndex(index));

        public string GetTypeName(int index) => AssetItem.GetCachedTypeString(_arena.GetType(MapIndex(index)));

        public string GetSourceFile(int index) => _arena.GetSerializedFileName(MapIndex(index));

        public string GetContainer(int index) => _arena.GetContainer(MapIndex(index));

        public long GetPathId(int index) => _arena.GetPathId(MapIndex(index));

        public long GetByteSize(int index) => _arena.GetByteSize(MapIndex(index));

        public string GetUniqueId(int index) => _arena.GetUniqueId(MapIndex(index));

        public bool GetIsModified(int index)
        {
            if (_modifiedTargets.Count == 0)
            {
                return false;
            }

            var arenaIndex = MapIndex(index);
            return IsAssetModified(_modifiedTargets, _arena.GetSerializedFileName(arenaIndex), _arena.GetPathId(arenaIndex));
        }

        public CommandPaletteAssetDescriptor Materialize(int index)
        {
            var arenaIndex = MapIndex(index);
            var type = _arena.GetType(arenaIndex);
            var sourceFile = _arena.GetSerializedFileName(arenaIndex);
            var pathId = _arena.GetPathId(arenaIndex);
            return new CommandPaletteAssetDescriptor
            {
                UniqueId = _arena.GetUniqueId(arenaIndex),
                Name = _arena.GetName(arenaIndex),
                TypeName = AssetItem.GetCachedTypeString(type),
                AssetType = type,
                SourceFile = sourceFile,
                Container = _arena.GetContainer(arenaIndex),
                PathId = pathId,
                ByteSize = _arena.GetByteSize(arenaIndex),
                IsModified = IsAssetModified(_modifiedTargets, sourceFile, pathId)
            };
        }
    }
}
