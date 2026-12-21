#nullable enable
using Avalonia;
using Avalonia.Styling;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void InitializeTheme() => ApplyTheme(ViewModel.Options.SelectedTheme);

    private void OnThemeOptionChanged(AppThemePreference theme)
        => ApplicationLifecycleCoordinator.ApplyThemePreference(
            theme,
            appSettings,
            SaveAppSettings,
            ApplyTheme,
            () =>
            {
                if (currentTextAssetPreview != null && PreviewSession.HasDialoguePreview)
                {
                    BuildTextAssetDialogueCards(currentTextAssetPreview);
                    SetTextAssetPreviewMode(currentPreviewMode);
                }
            });

    private static void ApplyTheme(AppThemePreference theme)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = theme switch
            {
                AppThemePreference.Dark => ThemeVariant.Dark,
                AppThemePreference.Light => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
        }
    }
}
