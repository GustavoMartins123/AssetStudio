#nullable enable
using Avalonia.Input;
using AssetStudio.Avalonia.Services.Workspace;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal static string FormatKeyEventGesture(Key key, KeyModifiers modifiers)
        => WorkspaceCoordinator.FormatKeyGesture(
            key.ToString(),
            ctrl: modifiers.HasFlag(KeyModifiers.Control),
            alt: modifiers.HasFlag(KeyModifiers.Alt),
            shift: modifiers.HasFlag(KeyModifiers.Shift),
            meta: modifiers.HasFlag(KeyModifiers.Meta));

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Handled)
        {
            return;
        }

        var gesture = FormatKeyEventGesture(e.Key, e.KeyModifiers);
        if (Workspace.TryHandleKeyGesture(gesture))
        {
            e.Handled = true;
            return;
        }

        if (Workspace.TryHandlePreviewContextShortcut(
            e.Key.ToString(),
            isControlOnly: e.KeyModifiers == KeyModifiers.Control,
            isGlPreviewVisible: GLPreviewControl != null && GLPreviewControl.IsVisible,
            glHasLoadedTextures: GLPreviewControl?.HasLoadedTextures == true,
            hasTexturePreview: currentPreviewTexture != null || currentPreviewSprite != null || currentPreviewTextureArray != null))
        {
            e.Handled = true;
        }
    }
}
