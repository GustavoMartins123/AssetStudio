#nullable enable
using System;
using Avalonia.Input;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal static string FormatKeyEventGesture(Key key, KeyModifiers modifiers)
    {
        var keyToken = KeyboardShortcutRegistry.NormalizeKeyToken(key.ToString());
        if (string.IsNullOrEmpty(keyToken))
        {
            return string.Empty;
        }

        var normalized = new NormalizedKeyGesture(
            Ctrl: modifiers.HasFlag(KeyModifiers.Control),
            Alt: modifiers.HasFlag(KeyModifiers.Alt),
            Shift: modifiers.HasFlag(KeyModifiers.Shift),
            Meta: modifiers.HasFlag(KeyModifiers.Meta),
            Key: keyToken);
        return normalized.Format();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Handled)
        {
            return;
        }

        var gesture = FormatKeyEventGesture(e.Key, e.KeyModifiers);
        var resolvedAction = ViewModel.KeyboardShortcuts.ResolvePrimaryActionForGesture(gesture);
        if (!string.IsNullOrEmpty(resolvedAction) && TryDispatchShortcutAction(resolvedAction))
        {
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && GLPreviewControl != null && GLPreviewControl.IsVisible)
        {
            bool handled = false;
            switch (e.Key)
            {
                case Key.W:
                    ViewModel.CycleWireframeModeCommand.Execute();
                    handled = true;
                    break;
                case Key.S:
                    if (GLPreviewControl.HasLoadedTextures)
                    {
                        MeshPreview.UseTextures = !MeshPreview.UseTextures;
                    }
                    else
                    {
                        ViewModel.ToggleShadeModeCommand.Execute();
                    }
                    handled = true;
                    break;
                case Key.N:
                    ViewModel.ToggleNormalModeCommand.Execute();
                    handled = true;
                    break;
                case Key.B:
                    if (MeshPreview.IsBoneControlsVisible)
                    {
                        ViewModel.ToggleShowSkeletonCommand.Execute();
                        handled = true;
                    }
                    break;
            }
            if (handled)
            {
                e.Handled = true;
                return;
            }
        }

        if (e.KeyModifiers == KeyModifiers.Control && (currentPreviewTexture != null || currentPreviewSprite != null || currentPreviewTextureArray != null))
        {
            bool handled = false;
            switch (e.Key)
            {
                case Key.R:
                    ViewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Red);
                    handled = true;
                    break;
                case Key.G:
                    ViewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Green);
                    handled = true;
                    break;
                case Key.B:
                    ViewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Blue);
                    handled = true;
                    break;
                case Key.A:
                    ViewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Alpha);
                    handled = true;
                    break;
            }

            if (handled)
            {
                e.Handled = true;
            }
        }
    }

    private bool TryDispatchShortcutAction(string actionId)
    {
        switch (actionId)
        {
            case KeyboardShortcutActions.OpenCommandPalette:
            case KeyboardShortcutActions.OpenCommandPaletteAlt:
                if (ViewModel.OpenCommandPaletteCommand.CanExecute())
                {
                    ViewModel.OpenCommandPaletteCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.GlobalSearch:
                if (ViewModel.OpenGlobalSearchDialogCommand.CanExecute())
                {
                    ViewModel.OpenGlobalSearchDialogCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.ToggleTaskCenter:
                if (ViewModel.ToggleTaskCenterCommand.CanExecute())
                {
                    ViewModel.ToggleTaskCenterCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.CancelActiveTask:
                if (ViewModel.CancelActiveTaskCommand.CanExecute())
                {
                    ViewModel.CancelActiveTaskCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.SwitchWorkspaceInspection:
                ViewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Inspection);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceEditing:
                ViewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Editing);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceComparison:
                ViewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Comparison);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceReconstruction:
                ViewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Reconstruction);
                return true;

            case KeyboardShortcutActions.ResetWorkspaceLayout:
                if (ViewModel.ResetWorkspaceLayoutCommand.CanExecute())
                {
                    ViewModel.ResetWorkspaceLayoutCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.FocusSearch:
                return FocusActiveSearchBox();

            case KeyboardShortcutActions.FocusNavigation:
                return FocusNavigationRegion();

            case KeyboardShortcutActions.FocusPreview:
                return FocusPreviewRegion();

            case KeyboardShortcutActions.CycleLandmarkForward:
                return CycleLandmarkFocus(reverse: false);

            case KeyboardShortcutActions.CycleLandmarkBackward:
                return CycleLandmarkFocus(reverse: true);

            case KeyboardShortcutActions.ToggleBookmark:
                if (ViewModel.ToggleSelectedAssetBookmarkCommand.CanExecute())
                {
                    ViewModel.ToggleSelectedAssetBookmarkCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.OpenStructuredInspector:
                if (ViewModel.OpenStructuredInspectorCommand.CanExecute())
                {
                    ViewModel.OpenStructuredInspectorCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.OpenStructuredEditWorkbench:
                if (ViewModel.OpenStructuredEditWorkbenchCommand.CanExecute())
                {
                    ViewModel.OpenStructuredEditWorkbenchCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.OpenModdingHub:
                if (ViewModel.OpenModdingHubCommand.CanExecute())
                {
                    ViewModel.OpenModdingHubCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.OpenProjectManager:
                if (ViewModel.OpenProjectManagerCommand.CanExecute())
                {
                    ViewModel.OpenProjectManagerCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.NavigateBack:
                if (ViewModel.NavigateBackCommand.CanExecute())
                {
                    ViewModel.NavigateBackCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.NavigateForward:
                if (ViewModel.NavigateForwardCommand.CanExecute())
                {
                    ViewModel.NavigateForwardCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.NewWorkspaceTab:
                if (ViewModel.OpenNewWorkspaceTabCommand.CanExecute())
                {
                    ViewModel.OpenNewWorkspaceTabCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.CloseActiveWorkspaceTab:
                if (ViewModel.CloseActiveWorkspaceTabCommand.CanExecute())
                {
                    ViewModel.CloseActiveWorkspaceTabCommand.Execute();
                    return true;
                }
                if (ViewModel.WorkspaceTabs.TabCount > 1 && ViewModel.WorkspaceTabs.ActiveTab?.IsPinned == true)
                {
                    StatusStripUpdate(ViewModel.Localization.GetString("WorkspaceTabs.TabPinnedCannotClose"));
                    return true;
                }
                return false;

            case KeyboardShortcutActions.NextWorkspaceTab:
                if (ViewModel.ActivateNextWorkspaceTabCommand.CanExecute())
                {
                    ViewModel.ActivateNextWorkspaceTabCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.PreviousWorkspaceTab:
                if (ViewModel.ActivatePreviousWorkspaceTabCommand.CanExecute())
                {
                    ViewModel.ActivatePreviousWorkspaceTabCommand.Execute();
                    return true;
                }
                return false;

            case KeyboardShortcutActions.ReopenClosedWorkspaceTab:
                if (ViewModel.ReopenLastClosedWorkspaceTabCommand.CanExecute())
                {
                    ViewModel.ReopenLastClosedWorkspaceTabCommand.Execute();
                    return true;
                }
                return false;

            default:
                return false;
        }
    }
}
