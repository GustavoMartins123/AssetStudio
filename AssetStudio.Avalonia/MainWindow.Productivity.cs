#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private WorkspaceProductivityStore? _productivityStore;

    internal WorkspaceProductivityStore ProductivityStore =>
        _productivityStore ??= CompositionRoot?.ProductivityStore ?? WorkspaceProductivityStore.Shared;

    internal string GetCurrentProductivityProjectKey() => Workspace.GetCurrentProductivityProjectKey();
    internal bool IsAssetBookmarked(string? uniqueId) => Workspace.IsAssetBookmarked(uniqueId);
    internal void ToggleSelectedAssetBookmarkCommandHandler() => Workspace.ToggleSelectedAssetBookmark();
    internal void RecordRecentAssetSelection(AssetItem? item) => Workspace.RecordRecentAssetSelection(item);
    internal SavedFilterQueryEntry SaveCurrentAssetListFilterQuery(string? name = null, bool globalScope = false) => Workspace.SaveCurrentAssetListFilterQuery(name, globalScope);
    internal Task OpenCommandPaletteCommandHandlerAsync(string initialQuery = "") => ShowCommandPaletteDialogAsync(initialQuery, includeWorkspaceCommands: false);
    internal void ApplySavedFilterQueryToAssetList(SavedFilterQueryEntry? query) => Workspace.ApplySavedFilterQueryToAssetList(query);
    internal Task<bool> TryApplyAdvancedInlineAssetListFilterAsync(string? rawSearchText, CancellationToken token) => Workspace.TryApplyAdvancedInlineAssetListFilterAsync(rawSearchText, token);

    private static string ResolveCanonicalAssetUniqueId(AssetItem item) => WorkspaceCoordinator.ResolveCanonicalAssetUniqueId(item);
    private static string ResolveAssetSourceFileName(AssetItem item) => WorkspaceCoordinator.ResolveAssetSourceFileName(item);

    private void ApplyTypeFilterSelectionToUi(IReadOnlySet<ClassIDType> selectedTypes)
    {
        updatingFilterTypeMenu = true;
        try
        {
            if (selectedTypes.Count == 0)
            {
                if (filterTypeAll != null) filterTypeAll.IsChecked = true;
                foreach (var menuItem in GetFilterTypeItems()) menuItem.IsChecked = false;
                ViewModel.AssetList.SelectAllClassTypes();
            }
            else
            {
                if (filterTypeAll != null) filterTypeAll.IsChecked = false;
                foreach (var menuItem in GetFilterTypeItems())
                    menuItem.IsChecked = menuItem.Tag is ClassIDType cid && selectedTypes.Contains(cid);
                ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
            }
        }
        finally
        {
            updatingFilterTypeMenu = false;
        }
    }
}
