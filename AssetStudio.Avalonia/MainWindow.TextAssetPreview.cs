#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public sealed class TextAssetDialogueCardViewModel
{
    public required string Title { get; init; }
    public required string OffsetText { get; init; }
    public required string BodyText { get; init; }
    public required string FooterText { get; init; }
    public required IBrush CardBackground { get; init; }
    public required IBrush CardBorderBrush { get; init; }
    public required IBrush TitleForeground { get; init; }
    public required IBrush MetadataForeground { get; init; }
    public required IBrush BodyForeground { get; init; }
    public required IBrush FooterForeground { get; init; }
}

public partial class MainWindow
{
    private sealed record DialogueBrushPalette(IBrush ActiveBg, IBrush InactiveBg, IBrush InactiveFg, IBrush NoteBg, IBrush NoteBorder, IBrush DialogueBg, IBrush DialogueBorder, IBrush TitleFg, IBrush MetaFg, IBrush BodyFg, IBrush FooterFg);

    private static readonly FontFamily TextAssetMonoFontFamily = new("Consolas, Menlo, DejaVu Sans Mono, monospace");
    private static readonly DialogueBrushPalette DarkDialoguePalette = CreateDialoguePalette(TextAssetMediaPreviewHelper.GetDialogueThemeColors(isDark: true));
    private static readonly DialogueBrushPalette LightDialoguePalette = CreateDialoguePalette(TextAssetMediaPreviewHelper.GetDialogueThemeColors(isDark: false));

    private TextAssetPreviewResult? currentTextAssetPreview => _mediaPreview.CurrentTextAssetPreview;
    private TextAssetDisplayMode currentPreviewMode => _mediaPreview.CurrentTextAssetDisplayMode;
    private bool IsDarkTheme => ActualThemeVariant == global::Avalonia.Styling.ThemeVariant.Dark;
    private static IBrush ToBrush(RgbColor c) => new ImmutableSolidColorBrush(new global::Avalonia.Media.Color(255, c.R, c.G, c.B));
    private static DialogueBrushPalette CreateDialoguePalette(DialogueThemeColorSpec c) => new(ToBrush(c.ActiveBg), ToBrush(c.InactiveBg), ToBrush(c.InactiveFg), ToBrush(c.NoteBg), ToBrush(c.NoteBorder), ToBrush(c.DialogueBg), ToBrush(c.DialogueBorder), ToBrush(c.TitleFg), ToBrush(c.MetaFg), ToBrush(c.BodyFg), ToBrush(c.FooterFg));
    private static void ApplyModeButton(Button btn, bool active, DialogueBrushPalette p) { btn.Background = active ? p.ActiveBg : p.InactiveBg; btn.Foreground = active ? Brushes.White : p.InactiveFg; }
    private void ExecuteSetTextAssetDisplayMode(TextAssetDisplayMode mode) => SetTextAssetPreviewMode(mode);
    private void BuildTextAssetDialogueCards(TextAssetPreviewResult preview) => TextAssetDialogueCardsList.ItemsSource = BuildTextAssetDialogueCardViewModels(preview.DialogueCards, IsDarkTheme);
    internal static string BuildTextAssetCardTitle(TextAssetDialogueCard card, int number) => TextAssetMediaPreviewHelper.BuildTextAssetCardTitle(card, number);
    internal static string BuildTextAssetCardFooter(TextAssetDialogueCard card) => TextAssetMediaPreviewHelper.BuildTextAssetCardFooter(card);

    private void ShowTextAssetDialoguePreview(AssetItem assetItem, TextAssetPreviewResult preview, TextAssetDialogueCardViewModel[]? prebuiltCards = null)
    {
        _mediaPreview.CurrentTextAssetPreview = preview; HidePreviewSurfaces(clearInfo: true);
        TextAssetDetailsTextBox.FontFamily = TextAssetMonoFontFamily; TextAssetDetailsTextBox.FontSize = 13;
        if (prebuiltCards != null) TextAssetDialogueCardsList.ItemsSource = prebuiltCards; else BuildTextAssetDialogueCards(preview);
        PreviewSession.ShowDialogueCards(assetItem, preview, prebuiltCards ?? (TextAssetDialogueCardsList.ItemsSource as IReadOnlyList<TextAssetDialogueCardViewModel>), IsDarkTheme);
        SetTextAssetPreviewMode(TextAssetDisplayMode.Cards);
    }

    private void ClearTextAssetPreview() { _previewRequestCoordinator.CancelCurrent(); _mediaPreview.ClearTextAssetPreview(); PreviewSession.ClearDialogueCards(); TextAssetDialogueCardsList.ItemsSource = null; }

    private void SetTextAssetPreviewMode(TextAssetDisplayMode mode)
    {
        var preview = _mediaPreview.CurrentTextAssetPreview;
        if (preview == null) return;
        _mediaPreview.CurrentTextAssetDisplayMode = mode;
        PreviewSession.SetDialogueDisplayMode(mode, preview.PlainTextScript, preview.DetailsText);
        var p = IsDarkTheme ? DarkDialoguePalette : LightDialoguePalette;
        ApplyModeButton(TextAssetCardsViewButton, mode == TextAssetDisplayMode.Cards, p);
        ApplyModeButton(TextAssetDetailsViewButton, mode == TextAssetDisplayMode.Text, p);
        ApplyModeButton(TextAssetInfoViewButton, mode == TextAssetDisplayMode.Info, p);
    }

    internal static TextAssetDialogueCardViewModel[] BuildTextAssetDialogueCardViewModels(IReadOnlyList<TextAssetDialogueCard> cards, bool isDark, CancellationToken cancellationToken = default)
    {
        var data = TextAssetMediaPreviewHelper.BuildDialogueCardData(cards, cancellationToken);
        if (data.Length == 0) return Array.Empty<TextAssetDialogueCardViewModel>();
        var p = isDark ? DarkDialoguePalette : LightDialoguePalette;
        return Array.ConvertAll(data, d => new TextAssetDialogueCardViewModel
        {
            Title = d.Title, OffsetText = d.OffsetText, BodyText = d.BodyText, FooterText = d.FooterText,
            CardBackground = d.IsNote ? p.NoteBg : p.DialogueBg, CardBorderBrush = d.IsNote ? p.NoteBorder : p.DialogueBorder,
            TitleForeground = p.TitleFg, MetadataForeground = p.MetaFg, BodyForeground = p.BodyFg, FooterForeground = p.FooterFg
        });
    }

    private void PreviewTextAsset(AssetItem assetItem, TextAsset m_TextAsset, string fbxHeader)
    {
        var data = m_TextAsset.m_Script ?? Array.Empty<byte>();
        var detected = TextAssetMediaPreviewHelper.DetectEmbeddedMedia(assetItem, data);
        if (detected != null && TryPreviewTextAssetEmbeddedMedia(assetItem, m_TextAsset, data, detected, fbxHeader)) return;
        PreviewTextAssetStandardAsync(assetItem, data, fbxHeader);
    }

    private void PreviewTextAssetStandardAsync(AssetItem assetItem, byte[] data, string fbxHeader)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        bool isDark = IsDarkTheme;
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Text, assetItem, isLoading: true, loadingStatusText: $"Loading TextAsset preview: {assetItem.Name}...");
        TextPreviewBox.FontFamily = TextAssetMonoFontFamily; TextPreviewBox.FontSize = 13; TextPreviewBox.Text = "Loading TextAsset preview...";
        TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; ClearPreviewInfoOverlay(); StatusStripUpdate($"Loading TextAsset preview: {assetItem.Name}...");
        TextAssetMediaPreviewHelper.RunStandardTextAssetPreview(
            assetItem, data, fbxHeader, token, err => logger.Log(LoggerEvent.Error, err),
            (preview, status) => { var cards = BuildTextAssetDialogueCardViewModels(preview.DialogueCards, isDark, token); token.ThrowIfCancellationRequested(); DispatchIfCurrent(requestId, previewVersion, token, () => { ShowTextAssetDialoguePreview(assetItem, preview, IsDarkTheme == isDark ? cards : BuildTextAssetDialogueCardViewModels(preview.DialogueCards, IsDarkTheme)); StatusStripUpdate(status); }); },
            (text, status, mono) => PostPreviewTextFallback(requestId, previewVersion, token, assetItem, PreviewSurfaceKind.Text, text, status, mono));
    }
}
