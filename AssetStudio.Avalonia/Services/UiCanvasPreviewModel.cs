#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public sealed class UiPreviewCanvasSettings
{
    /// <summary>0 = ScreenSpaceOverlay, 1 = ScreenSpaceCamera, 2 = WorldSpace.</summary>
    public int RenderMode { get; init; }
    public int CameraFileId { get; init; }
    public long CameraPathId { get; init; }
    public float PlaneDistance { get; init; } = 100f;
    public int SortingLayerId { get; init; }
    public int SortingOrder { get; init; }
    public int TargetDisplay { get; init; }
    public bool PixelPerfect { get; init; }
    public bool OverrideSorting { get; init; }
    public int AdditionalShaderChannelsFlag { get; init; }
    public bool HasCanvasComponent { get; init; }

    public string RenderModeLabel => RenderMode switch
    {
        0 => "Screen Space - Overlay",
        1 => "Screen Space - Camera",
        2 => "World Space",
        _ => $"Mode {RenderMode}"
    };
}

public sealed class UiPreviewScalerSettings
{
    /// <summary>0 = ConstantPixelSize, 1 = ScaleWithScreenSize, 2 = ConstantPhysicalSize.</summary>
    public int ScaleMode { get; init; }
    public Vector2 ReferenceResolution { get; init; } = new(1920f, 1080f);
    public float ScaleFactor { get; init; } = 1f;

    /// <summary>0 = MatchWidthOrHeight, 1 = Expand, 2 = Shrink.</summary>
    public int ScreenMatchMode { get; init; }
    public float MatchWidthOrHeight { get; init; }
    public float ReferencePixelsPerUnit { get; init; } = 100f;

    /// <summary>0 = Centimeters, 1 = Millimeters, 2 = Inches, 3 = Points, 4 = Picas.</summary>
    public int PhysicalUnit { get; init; } = 3;
    public float FallbackScreenDpi { get; init; } = 96f;
    public float DefaultSpriteDpi { get; init; } = 96f;
    public float DynamicPixelsPerUnit { get; init; } = 1f;
    public float ScreenDpi { get; init; } = 96f;
    public bool HasCanvasScalerComponent { get; init; }
}

public sealed class UiPreviewRectData
{
    public Vector2 AnchorMin { get; init; } = new(0.5f, 0.5f);
    public Vector2 AnchorMax { get; init; } = new(0.5f, 0.5f);
    public Vector2 AnchoredPosition { get; init; } = Vector2.Zero;
    public Vector2 SizeDelta { get; init; } = new(100f, 100f);
    public Vector2 Pivot { get; init; } = new(0.5f, 0.5f);
    public Vector3 LocalPosition { get; init; } = Vector3.Zero;
    public Quaternion LocalRotation { get; init; } = new(0f, 0f, 0f, 1f);
    public float LocalRotationZDegrees { get; init; }
    public Vector3 LocalScale { get; init; } = Vector3.One;
    public bool IsRectTransform { get; init; } = true;
}

public sealed class UiPreviewCanvasGroupData
{
    public float Alpha { get; init; } = 1f;
    public bool Interactable { get; init; } = true;
    public bool BlocksRaycasts { get; init; } = true;
    public bool IgnoreParentGroups { get; init; }
}

public sealed class UiPreviewCanvasOverrideData
{
    public bool OverrideSorting { get; init; }
    public int SortingOrder { get; init; }
}

public sealed class UiPreviewMaskData
{
    public bool IsRectMask2D { get; init; }
    public bool ShowMaskGraphic { get; init; } = true;

    /// <summary>Padding in pixels: X = left, Y = bottom, Z = right, W = top.</summary>
    public Vector4 Padding { get; init; } = Vector4.Zero;

    /// <summary>RectMask2D edge softness in pixels: X = horizontal, Y = vertical.</summary>
    public Vector2 Softness { get; init; } = Vector2.Zero;
}

public sealed class UiPreviewGraphicEffectData
{
    public bool IsOutline { get; init; }
    public Color EffectColor { get; init; } = new(0f, 0f, 0f, 0.5f);

    /// <summary>Unity Y-up offset in canvas units (X = right, Y = up).</summary>
    public Vector2 EffectDistance { get; init; } = new(1f, -1f);
    public bool UseGraphicAlpha { get; init; } = true;
}

public enum UiPreviewLayoutGroupKind
{
    None = 0,
    Horizontal = 1,
    Vertical = 2,
    Grid = 3
}

public sealed class UiPreviewLayoutGroupData
{
    public UiPreviewLayoutGroupKind Kind { get; init; }
    public float PaddingLeft { get; init; }
    public float PaddingRight { get; init; }
    public float PaddingTop { get; init; }
    public float PaddingBottom { get; init; }
    public float SpacingX { get; init; }
    public float SpacingY { get; init; }

    /// <summary>Unity TextAnchor 0..8 (UpperLeft .. LowerRight).</summary>
    public int ChildAlignment { get; init; }
    public bool ChildControlWidth { get; init; }
    public bool ChildControlHeight { get; init; }
    public bool ChildForceExpandWidth { get; init; } = true;
    public bool ChildForceExpandHeight { get; init; } = true;
    public bool ReverseArrangement { get; init; }
    public Vector2 GridCellSize { get; init; } = new(100f, 100f);

    /// <summary>0 = UpperLeft, 1 = UpperRight, 2 = LowerLeft, 3 = LowerRight.</summary>
    public int GridStartCorner { get; init; }

    /// <summary>0 = Horizontal, 1 = Vertical.</summary>
    public int GridStartAxis { get; init; }

    /// <summary>0 = Flexible, 1 = FixedColumnCount, 2 = FixedRowCount.</summary>
    public int GridConstraint { get; init; }
    public int GridConstraintCount { get; init; } = 2;
}

public sealed class UiPreviewLayoutElementData
{
    public bool IgnoreLayout { get; init; }
    public float MinWidth { get; init; } = -1f;
    public float MinHeight { get; init; } = -1f;
    public float PreferredWidth { get; init; } = -1f;
    public float PreferredHeight { get; init; } = -1f;
    public float FlexibleWidth { get; init; } = -1f;
    public float FlexibleHeight { get; init; } = -1f;
}

public sealed class UiPreviewImageData
{
    public Color Color { get; init; } = new(1f, 1f, 1f, 1f);
    public string? ResourceKey { get; init; }
    public string SpriteName { get; init; } = string.Empty;

    /// <summary>Sprite 9-slice border in pixels: X = left, Y = bottom, Z = right, W = top.</summary>
    public Vector4 SpriteBorder { get; init; } = Vector4.Zero;
    public float SpritePixelsPerUnit { get; init; } = 100f;
    public float PixelsPerUnitMultiplier { get; init; } = 1f;

    /// <summary>0 = Simple, 1 = Sliced, 2 = Tiled, 3 = Filled.</summary>
    public int ImageType { get; init; }
    public bool FillCenter { get; init; } = true;
    public bool PreserveAspect { get; init; }

    /// <summary>0 = Horizontal, 1 = Vertical, 2 = Radial90, 3 = Radial180, 4 = Radial360.</summary>
    public int FillMethod { get; init; }
    public float FillAmount { get; init; } = 1f;
    public int FillOrigin { get; init; }
    public bool FillClockwise { get; init; } = true;

    public string ImageTypeLabel => ImageType switch
    {
        0 => "Simple",
        1 => "Sliced",
        2 => "Tiled",
        3 => "Filled",
        _ => $"Type {ImageType}"
    };
}

public sealed class UiPreviewRawImageData
{
    public Color Color { get; init; } = new(1f, 1f, 1f, 1f);
    public string? ResourceKey { get; init; }
    public string TextureName { get; init; } = string.Empty;

    /// <summary>Unity UV rect: X = x, Y = y, Z = width, W = height.</summary>
    public Vector4 UvRect { get; init; } = new(0f, 0f, 1f, 1f);
}

public sealed class UiPreviewTextData
{
    public string Text { get; init; } = string.Empty;
    public Color Color { get; init; } = new(0.19607843f, 0.19607843f, 0.19607843f, 1f);
    public int FontSize { get; init; } = 14;

    /// <summary>0 = Normal, 1 = Bold, 2 = Italic, 3 = BoldItalic.</summary>
    public int FontStyle { get; init; }

    /// <summary>Unity TextAnchor 0..8 (UpperLeft .. LowerRight).</summary>
    public int Alignment { get; init; }
    public bool RichText { get; init; } = true;
    public float LineSpacing { get; init; } = 1f;
    public bool BestFit { get; init; }
    public int MinSize { get; init; } = 10;
    public int MaxSize { get; init; } = 40;

    /// <summary>0 = Wrap, 1 = Overflow.</summary>
    public int HorizontalOverflow { get; init; }

    /// <summary>0 = Truncate, 1 = Overflow.</summary>
    public int VerticalOverflow { get; init; }
    public string? FontResourceKey { get; init; }
    public string? BitmapFontResourceKey { get; init; }
    public string FontName { get; init; } = string.Empty;
}

public readonly record struct UiPreviewGlyphPairAdjustment(
    uint FirstGlyphIndex,
    uint SecondGlyphIndex,
    float FirstXPlacement,
    float FirstYPlacement,
    float FirstXAdvance,
    float FirstYAdvance,
    float SecondXPlacement,
    float SecondYPlacement,
    float SecondXAdvance,
    float SecondYAdvance);

public readonly record struct UiPreviewTmpSdfMaterialParams(
    float FaceDilate,
    float OutlineWidth,
    float OutlineSoftness,
    Color OutlineColor,
    Color UnderlayColor,
    float UnderlayOffsetX,
    float UnderlayOffsetY,
    float UnderlayDilate,
    float UnderlaySoftness,
    float GradientScale,
    float TextureWidth,
    float TextureHeight,
    bool HasOutline,
    bool HasUnderlay,
    float WeightNormal,
    float WeightBold,
    float ScaleRatioA,
    float ScaleRatioB,
    float ScaleRatioC)
{
    public static UiPreviewTmpSdfMaterialParams Default => new(
        FaceDilate: 0f,
        OutlineWidth: 0f,
        OutlineSoftness: 0f,
        OutlineColor: new Color(0f, 0f, 0f, 1f),
        UnderlayColor: new Color(0f, 0f, 0f, 0f),
        UnderlayOffsetX: 0f,
        UnderlayOffsetY: 0f,
        UnderlayDilate: 0f,
        UnderlaySoftness: 0f,
        GradientScale: 5f,
        TextureWidth: 512f,
        TextureHeight: 512f,
        HasOutline: false,
        HasUnderlay: false,
        WeightNormal: 0f,
        WeightBold: 0.75f,
        ScaleRatioA: 1f,
        ScaleRatioB: 1f,
        ScaleRatioC: 1f);
}

public readonly record struct UiPreviewTmpSpriteGlyph(
    int Index,
    string Name,
    uint Unicode,
    float AtlasX,
    float AtlasY,
    float AtlasWidth,
    float AtlasHeight,
    float Width,
    float Height,
    float BearingX,
    float BearingY,
    float Advance,
    float Scale);

public sealed class UiPreviewTmpSpriteAssetEntry : IDisposable
{
    public string ResourceKey { get; init; } = string.Empty;
    public string AssetName { get; init; } = string.Empty;
    public SKBitmap? SpriteSheetBitmap { get; init; }
    public Dictionary<int, UiPreviewTmpSpriteGlyph> GlyphsByIndex { get; init; } = new();
    public Dictionary<string, UiPreviewTmpSpriteGlyph> GlyphsByName { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGetGlyph(string? name, int index, out UiPreviewTmpSpriteGlyph glyph)
    {
        if (!string.IsNullOrEmpty(name) && GlyphsByName.TryGetValue(name, out glyph))
        {
            return true;
        }

        if (GlyphsByIndex.TryGetValue(index, out glyph))
        {
            return true;
        }

        glyph = default;
        return false;
    }

    public void Dispose()
    {
        SpriteSheetBitmap?.Dispose();
    }
}

public sealed class UiPreviewBitmapFontEntry : IDisposable
{
    public string ResourceKey { get; init; } = string.Empty;
    public string AssetName { get; init; } = string.Empty;
    public float FontSize { get; init; } = 14f;
    public float LineSpacing { get; init; } = 16f;
    public float Ascent { get; init; }
    public SKBitmap? AtlasBitmap { get; init; }
    public Dictionary<uint, FontCharacterRect> CharactersByUnicode { get; init; } = new();
    public Dictionary<ulong, float> KerningByPair { get; init; } = new();

    public float GetKerning(uint firstUnicode, uint secondUnicode)
    {
        ulong key = ((ulong)firstUnicode << 32) | secondUnicode;
        return KerningByPair.TryGetValue(key, out float val) ? val : 0f;
    }

    public void Dispose()
    {
        AtlasBitmap?.Dispose();
    }
}

public sealed class UiPreviewTmpSubMeshData
{
    public string MaterialName { get; init; } = string.Empty;
    public string? FontResourceKey { get; init; }
    public string? SpriteAssetResourceKey { get; init; }
    public UiPreviewTmpSdfMaterialParams SdfMaterial { get; init; } = UiPreviewTmpSdfMaterialParams.Default;
    public bool IsFallbackMaterial { get; init; }
    public bool IsSpriteSubMesh { get; init; }
}

public sealed class UiPreviewTmpTextData
{
    public string Text { get; init; } = string.Empty;
    public Color Color { get; init; } = new(1f, 1f, 1f, 1f);
    public bool EnableVertexGradient { get; init; }
    public Color TopLeft { get; init; } = new(1f, 1f, 1f, 1f);
    public Color TopRight { get; init; } = new(1f, 1f, 1f, 1f);
    public Color BottomLeft { get; init; } = new(1f, 1f, 1f, 1f);
    public Color BottomRight { get; init; } = new(1f, 1f, 1f, 1f);
    public float FontSize { get; init; } = 36f;
    public bool EnableAutoSizing { get; init; }
    public float FontSizeMin { get; init; } = 18f;
    public float FontSizeMax { get; init; } = 72f;

    /// <summary>Bitmask: 1=Bold, 2=Italic, 4=Underline, 8=LowerCase, 16=UpperCase, 32=SmallCaps, 64=Strikethrough.</summary>
    public int FontStyle { get; init; }

    /// <summary>Bitmask: 1=Left, 2=Center, 4=Right, 8=Justified, 16=Flush, 32=Geometry.</summary>
    public int HorizontalAlignment { get; init; } = 1;

    /// <summary>Bitmask: 256=Top, 512=Middle, 1024=Bottom, 2048=Baseline, 4096=Midline, 8192=Capline.</summary>
    public int VerticalAlignment { get; init; } = 256;

    /// <summary>Legacy combined TMP text alignment bitmask (Horizontal | Vertical).</summary>
    public int TextAlignment { get; init; } = 257;
    public bool WordWrapping { get; init; } = true;
    public bool RichText { get; init; } = true;
    public float LineSpacing { get; init; }
    public float CharacterSpacing { get; init; }

    /// <summary>Margin in pixels: X = left, Y = top, Z = right, W = bottom.</summary>
    public Vector4 Margin { get; init; } = Vector4.Zero;

    /// <summary>0=Overflow, 1=Ellipsis, 2=Masking, 3=Truncate, 4=ScrollRect, 5=Page, 6=Linked.</summary>
    public int OverflowMode { get; init; }
    public Color OutlineColor { get; init; } = new(0f, 0f, 0f, 0f);
    public float OutlineWidth { get; init; }
    public Color ShadowColor { get; init; } = new(0f, 0f, 0f, 0f);

    /// <summary>Drop shadow / underlay offset in canvas pixels (X = right, Y = down).</summary>
    public Vector2 ShadowOffset { get; init; } = Vector2.Zero;
    public UiPreviewTmpSdfMaterialParams SdfMaterial { get; init; } = UiPreviewTmpSdfMaterialParams.Default;
    public bool EnableKerning { get; init; } = true;
    public string? TmpFontResourceKey { get; init; }
    public string? SpriteAssetResourceKey { get; init; }
    public string FontName { get; init; } = string.Empty;
    public IReadOnlyList<UiPreviewTmpSubMeshData> SubMeshes { get; init; } = Array.Empty<UiPreviewTmpSubMeshData>();
}

public sealed class UiPreviewNode
{
    public long GameObjectPathId { get; init; }
    public long RectTransformPathId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string HierarchyPath { get; init; } = string.Empty;
    public bool IsActiveSelf { get; init; } = true;
    public bool IsActiveInHierarchy { get; init; } = true;
    public int Depth { get; init; }
    public UiPreviewRectData Rect { get; set; } = new();
    public UiPreviewCanvasGroupData? CanvasGroup { get; set; }
    public UiPreviewCanvasOverrideData? NestedCanvas { get; set; }
    public UiPreviewMaskData? Mask { get; set; }
    public UiPreviewLayoutGroupData? LayoutGroup { get; set; }
    public UiPreviewLayoutElementData? LayoutElement { get; set; }
    public UiPreviewImageData? Image { get; set; }
    public UiPreviewRawImageData? RawImage { get; set; }
    public UiPreviewTextData? LegacyText { get; set; }
    public UiPreviewTmpTextData? TmpText { get; set; }
    public UiPreviewTmpSubMeshData? TmpSubMesh { get; set; }
    public bool IsTmpSubMesh { get; set; }
    public UiPreviewGraphicEffectData? OutlineEffect { get; set; }
    public UiPreviewGraphicEffectData? ShadowEffect { get; set; }
    public List<UiPreviewNode> Children { get; init; } = new();

    public bool HasVisualComponent => Image != null || RawImage != null || LegacyText != null || TmpText != null;

    public string ComponentSummary
    {
        get
        {
            var sb = new StringBuilder();
            void AppendTag(string tag)
            {
                if (sb.Length > 0) sb.Append(" • ");
                sb.Append(tag);
            }

            if (NestedCanvas != null)
            {
                AppendTag(NestedCanvas.OverrideSorting ? $"Canvas ({NestedCanvas.SortingOrder})" : "Canvas");
            }
            if (Image != null)
            {
                AppendTag(Image.ImageType != 0 ? $"Image ({Image.ImageTypeLabel})" : "Image");
            }
            if (RawImage != null)
            {
                AppendTag("RawImage");
            }
            if (TmpText != null)
            {
                AppendTag("TMP_Text");
            }
            if (LegacyText != null)
            {
                AppendTag("Text");
            }
            if (Mask != null)
            {
                AppendTag(Mask.IsRectMask2D ? "RectMask2D" : "Mask");
            }
            if (LayoutGroup != null && LayoutGroup.Kind != UiPreviewLayoutGroupKind.None)
            {
                AppendTag(LayoutGroup.Kind switch
                {
                    UiPreviewLayoutGroupKind.Horizontal => "HLayout",
                    UiPreviewLayoutGroupKind.Vertical => "VLayout",
                    UiPreviewLayoutGroupKind.Grid => "Grid",
                    _ => "Layout"
                });
            }
            if (CanvasGroup != null)
            {
                AppendTag("CanvasGroup");
            }

            return sb.ToString();
        }
    }
}

public readonly record struct UiPreviewTmpGlyphMetric(
    uint Unicode,
    uint GlyphIndex,
    float AtlasX,
    float AtlasY,
    float AtlasWidth,
    float AtlasHeight,
    float Width,
    float Height,
    float HorizontalBearingX,
    float HorizontalBearingY,
    float HorizontalAdvance,
    float Scale,
    int AtlasIndex);

public sealed class UiPreviewTmpFontCacheEntry : IDisposable
{
    public string ResourceKey { get; init; } = string.Empty;
    public string AssetName { get; init; } = string.Empty;
    public string FamilyName { get; init; } = string.Empty;
    public string StyleName { get; init; } = string.Empty;
    public float PointSize { get; init; } = 36f;
    public float LineHeight { get; init; }
    public float AscentLine { get; init; }
    public float DescentLine { get; init; }
    public int AtlasWidth { get; init; }
    public int AtlasHeight { get; init; }
    public int AtlasPadding { get; init; }
    public bool IsSdf { get; init; } = true;
    public SKBitmap? RawAtlasBitmap { get; init; }
    public SKBitmap? AlphaAtlasBitmap { get; init; }
    public IReadOnlyList<SKBitmap?> RawAtlasPages { get; init; } = Array.Empty<SKBitmap?>();
    public IReadOnlyList<SKBitmap?> AlphaAtlasPages { get; init; } = Array.Empty<SKBitmap?>();
    public IReadOnlyList<SKBitmap?> SdfDistanceAtlasPages { get; init; } = Array.Empty<SKBitmap?>();
    public IReadOnlyList<string> FallbackFontResourceKeys { get; init; } = Array.Empty<string>();
    public Dictionary<uint, UiPreviewTmpGlyphMetric> GlyphsByUnicode { get; init; } = new();
    public Dictionary<ulong, UiPreviewGlyphPairAdjustment> GlyphPairAdjustmentsByGlyphIndex { get; init; } = new();
    public Dictionary<ulong, float> LegacyKerningByUnicode { get; init; } = new();
    public UiPreviewTmpSdfMaterialParams DefaultMaterialParams { get; init; } = UiPreviewTmpSdfMaterialParams.Default;
    public SKTypeface? FallbackTypeface { get; init; }

    public int AtlasPageCount => Math.Max(
        Math.Max(SdfDistanceAtlasPages.Count, AlphaAtlasPages.Count),
        AlphaAtlasBitmap != null || RawAtlasBitmap != null ? 1 : 0);

    public bool HasRenderableAtlas
    {
        get
        {
            if (GlyphsByUnicode.Count == 0 || PointSize <= 0f)
            {
                return false;
            }

            if (AlphaAtlasBitmap != null)
            {
                return true;
            }

            for (int i = 0; i < SdfDistanceAtlasPages.Count; i++)
            {
                if (SdfDistanceAtlasPages[i] != null)
                {
                    return true;
                }
            }

            for (int i = 0; i < AlphaAtlasPages.Count; i++)
            {
                if (AlphaAtlasPages[i] != null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public SKBitmap? GetSdfAtlasPage(int atlasIndex)
    {
        if (atlasIndex >= 0 && atlasIndex < SdfDistanceAtlasPages.Count && SdfDistanceAtlasPages[atlasIndex] != null)
        {
            return SdfDistanceAtlasPages[atlasIndex];
        }

        return null;
    }

    public SKBitmap? GetAlphaAtlasPage(int atlasIndex)
    {
        if (atlasIndex >= 0 && atlasIndex < AlphaAtlasPages.Count && AlphaAtlasPages[atlasIndex] != null)
        {
            return AlphaAtlasPages[atlasIndex];
        }

        if (atlasIndex == 0)
        {
            return AlphaAtlasBitmap;
        }

        return null;
    }

    public bool TryGetPairAdjustment(uint firstGlyphIndex, uint secondGlyphIndex, uint firstUnicode, uint secondUnicode, out UiPreviewGlyphPairAdjustment adjustment)
    {
        if (GlyphPairAdjustmentsByGlyphIndex.Count > 0)
        {
            ulong gKey = ((ulong)firstGlyphIndex << 32) | secondGlyphIndex;
            if (GlyphPairAdjustmentsByGlyphIndex.TryGetValue(gKey, out adjustment))
            {
                return true;
            }
        }

        if (LegacyKerningByUnicode.Count > 0)
        {
            ulong uKey = ((ulong)firstUnicode << 32) | secondUnicode;
            if (LegacyKerningByUnicode.TryGetValue(uKey, out float xOff))
            {
                adjustment = new UiPreviewGlyphPairAdjustment(firstGlyphIndex, secondGlyphIndex, 0f, 0f, xOff, 0f, 0f, 0f, 0f, 0f);
                return true;
            }
        }

        adjustment = default;
        return false;
    }

    public void Dispose()
    {
        var disposed = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance);
        void DisposeOnce(SKBitmap? bmp)
        {
            if (bmp != null && disposed.Add(bmp))
            {
                bmp.Dispose();
            }
        }

        DisposeOnce(RawAtlasBitmap);
        DisposeOnce(AlphaAtlasBitmap);
        for (int i = 0; i < RawAtlasPages.Count; i++)
        {
            DisposeOnce(RawAtlasPages[i]);
        }
        for (int i = 0; i < AlphaAtlasPages.Count; i++)
        {
            DisposeOnce(AlphaAtlasPages[i]);
        }
        for (int i = 0; i < SdfDistanceAtlasPages.Count; i++)
        {
            DisposeOnce(SdfDistanceAtlasPages[i]);
        }

        FallbackTypeface?.Dispose();
    }
}

public sealed class UiPreviewResourceBank : IDisposable
{
    private readonly Dictionary<string, SKBitmap> _bitmaps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SKTypeface> _typefaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiPreviewTmpFontCacheEntry> _tmpFonts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiPreviewTmpSpriteAssetEntry> _tmpSpriteAssets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiPreviewBitmapFontEntry> _bitmapFonts = new(StringComparer.Ordinal);
    private readonly object _imageCacheSync = new();
    private readonly Dictionary<SKBitmap, SKImage> _cachedImages = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    public int BitmapCount => _bitmaps.Count;
    public int TypefaceCount => _typefaces.Count;
    public int TmpFontCount => _tmpFonts.Count;
    public int TmpSpriteAssetCount => _tmpSpriteAssets.Count;
    public int BitmapFontCount => _bitmapFonts.Count;
    public int TotalFontCount => _typefaces.Count + _tmpFonts.Count + _bitmapFonts.Count;

    public int CachedImageCount
    {
        get
        {
            lock (_imageCacheSync)
            {
                return _cachedImages.Count;
            }
        }
    }

    public bool ContainsBitmap(string key) => _bitmaps.ContainsKey(key);
    public bool ContainsTypeface(string key) => _typefaces.ContainsKey(key);
    public bool ContainsTmpFont(string key) => _tmpFonts.ContainsKey(key);

    public SKImage GetOrCreateImage(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        lock (_imageCacheSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_cachedImages.TryGetValue(bitmap, out var img))
            {
                img = SKImage.FromBitmap(bitmap);
                _cachedImages[bitmap] = img;
            }
            return img;
        }
    }

    private void EvictCachedImage(SKBitmap? bitmap)
    {
        if (bitmap == null)
        {
            return;
        }

        SKImage? toDispose = null;
        lock (_imageCacheSync)
        {
            if (_cachedImages.Remove(bitmap, out var existing))
            {
                toDispose = existing;
            }
        }
        toDispose?.Dispose();
    }

    public void AddBitmap(string key, SKBitmap bitmap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bitmaps.TryGetValue(key, out var existing) && !ReferenceEquals(existing, bitmap))
        {
            EvictCachedImage(existing);
            existing.Dispose();
        }
        _bitmaps[key] = bitmap;
    }

    public bool TryGetBitmap(string? key, out SKBitmap? bitmap)
    {
        if (string.IsNullOrEmpty(key) || _disposed)
        {
            bitmap = null;
            return false;
        }
        return _bitmaps.TryGetValue(key, out bitmap);
    }

    public void AddTypeface(string key, SKTypeface typeface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_typefaces.TryGetValue(key, out var existing) && !ReferenceEquals(existing, typeface))
        {
            existing.Dispose();
        }
        _typefaces[key] = typeface;
    }

    public bool TryGetTypeface(string? key, out SKTypeface? typeface)
    {
        if (string.IsNullOrEmpty(key) || _disposed)
        {
            typeface = null;
            return false;
        }
        return _typefaces.TryGetValue(key, out typeface);
    }

    public void AddTmpFont(string key, UiPreviewTmpFontCacheEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tmpFonts.TryGetValue(key, out var existing) && !ReferenceEquals(existing, entry))
        {
            EvictTmpFontImages(existing);
            existing.Dispose();
        }
        _tmpFonts[key] = entry;
    }

    private void EvictTmpFontImages(UiPreviewTmpFontCacheEntry entry)
    {
        EvictCachedImage(entry.AlphaAtlasBitmap);
        EvictCachedImage(entry.RawAtlasBitmap);
        for (int i = 0; i < entry.AlphaAtlasPages.Count; i++) EvictCachedImage(entry.AlphaAtlasPages[i]);
        for (int i = 0; i < entry.RawAtlasPages.Count; i++) EvictCachedImage(entry.RawAtlasPages[i]);
        for (int i = 0; i < entry.SdfDistanceAtlasPages.Count; i++) EvictCachedImage(entry.SdfDistanceAtlasPages[i]);
    }

    public bool TryGetTmpFont(string? key, out UiPreviewTmpFontCacheEntry? entry)
    {
        if (string.IsNullOrEmpty(key) || _disposed)
        {
            entry = null;
            return false;
        }
        return _tmpFonts.TryGetValue(key, out entry);
    }

    public bool ContainsTmpSpriteAsset(string key) => _tmpSpriteAssets.ContainsKey(key);

    public void AddTmpSpriteAsset(string key, UiPreviewTmpSpriteAssetEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tmpSpriteAssets.TryGetValue(key, out var existing) && !ReferenceEquals(existing, entry))
        {
            EvictCachedImage(existing.SpriteSheetBitmap);
            existing.Dispose();
        }
        _tmpSpriteAssets[key] = entry;
    }

    public bool TryGetTmpSpriteAsset(string? key, out UiPreviewTmpSpriteAssetEntry? entry)
    {
        if (string.IsNullOrEmpty(key) || _disposed)
        {
            entry = null;
            return false;
        }
        return _tmpSpriteAssets.TryGetValue(key, out entry);
    }

    public bool ContainsBitmapFont(string key) => _bitmapFonts.ContainsKey(key);

    public void AddBitmapFont(string key, UiPreviewBitmapFontEntry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bitmapFonts.TryGetValue(key, out var existing) && !ReferenceEquals(existing, entry))
        {
            EvictCachedImage(existing.AtlasBitmap);
            existing.Dispose();
        }
        _bitmapFonts[key] = entry;
    }

    public bool TryGetBitmapFont(string? key, out UiPreviewBitmapFontEntry? entry)
    {
        if (string.IsNullOrEmpty(key) || _disposed)
        {
            entry = null;
            return false;
        }
        return _bitmapFonts.TryGetValue(key, out entry);
    }

    public void Dispose()
    {
        List<SKImage>? imagesToDispose = null;
        lock (_imageCacheSync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_cachedImages.Count > 0)
            {
                imagesToDispose = new List<SKImage>(_cachedImages.Values);
                _cachedImages.Clear();
            }
        }

        if (imagesToDispose != null)
        {
            for (int i = 0; i < imagesToDispose.Count; i++)
            {
                imagesToDispose[i].Dispose();
            }
        }

        foreach (var bmp in _bitmaps.Values)
        {
            bmp.Dispose();
        }
        _bitmaps.Clear();

        foreach (var tf in _typefaces.Values)
        {
            tf.Dispose();
        }
        _typefaces.Clear();

        foreach (var tmp in _tmpFonts.Values)
        {
            tmp.Dispose();
        }
        _tmpFonts.Clear();

        foreach (var spriteAsset in _tmpSpriteAssets.Values)
        {
            spriteAsset.Dispose();
        }
        _tmpSpriteAssets.Clear();

        foreach (var bitmapFont in _bitmapFonts.Values)
        {
            bitmapFont.Dispose();
        }
        _bitmapFonts.Clear();
    }
}

public sealed class UiPreviewDocument : IDisposable
{
    public string Title { get; init; } = string.Empty;
    public string SourceFileName { get; init; } = string.Empty;
    public string DiagnosticNotice { get; init; } = string.Empty;
    public UiPreviewCanvasSettings Canvas { get; init; } = new();
    public UiPreviewScalerSettings Scaler { get; init; } = new();
    public IReadOnlyList<UiPreviewNode> Roots { get; init; } = Array.Empty<UiPreviewNode>();
    public IReadOnlyDictionary<long, UiPreviewNode> NodesByPathId { get; init; } = new Dictionary<long, UiPreviewNode>();
    public long InitialSelectedPathId { get; init; }
    public UiPreviewResourceBank Resources { get; init; } = new();

    public int TotalNodeCount { get; init; }
    public int ImageCount { get; init; }
    public int TextCount { get; init; }
    public int TmpTextCount { get; init; }
    public int ResolvedSpriteCount { get; init; }
    public int ResolvedFontCount { get; init; }

    /// <summary>
    /// Creates an in-memory <see cref="UiPreviewDocument"/> from synthetic nodes (useful for unit tests
    /// and programmatic previews without binary Unity files).
    /// </summary>
    public static UiPreviewDocument CreateSynthetic(
        string title,
        IReadOnlyList<UiPreviewNode> roots,
        UiPreviewCanvasSettings? canvas = null,
        UiPreviewScalerSettings? scaler = null,
        UiPreviewResourceBank? resources = null,
        long initialSelectedPathId = 0,
        string sourceFileName = "Synthetic",
        string diagnosticNotice = "")
    {
        ArgumentNullException.ThrowIfNull(roots);
        var bank = resources ?? new UiPreviewResourceBank();
        var map = new Dictionary<long, UiPreviewNode>();
        int total = 0;
        int images = 0;
        int texts = 0;
        int tmps = 0;

        void Walk(UiPreviewNode node)
        {
            total++;
            if (node.GameObjectPathId != 0 && !map.ContainsKey(node.GameObjectPathId))
            {
                map[node.GameObjectPathId] = node;
            }
            if (node.Image != null || node.RawImage != null) images++;
            if (node.LegacyText != null) texts++;
            if (node.TmpText != null) tmps++;

            for (int i = 0; i < node.Children.Count; i++)
            {
                Walk(node.Children[i]);
            }
        }

        for (int i = 0; i < roots.Count; i++)
        {
            Walk(roots[i]);
        }

        return new UiPreviewDocument
        {
            Title = title,
            SourceFileName = sourceFileName,
            DiagnosticNotice = diagnosticNotice,
            Canvas = canvas ?? new UiPreviewCanvasSettings { HasCanvasComponent = true },
            Scaler = scaler ?? new UiPreviewScalerSettings { HasCanvasScalerComponent = true },
            Roots = roots,
            NodesByPathId = map,
            InitialSelectedPathId = initialSelectedPathId != 0
                ? initialSelectedPathId
                : (roots.Count > 0 ? roots[0].GameObjectPathId : 0),
            Resources = bank,
            TotalNodeCount = total,
            ImageCount = images,
            TextCount = texts,
            TmpTextCount = tmps,
            ResolvedSpriteCount = bank.BitmapCount,
            ResolvedFontCount = bank.TotalFontCount
        };
    }

    public void Dispose()
    {
        Resources.Dispose();
    }
}

public sealed class UiPreviewComputedRect
{
    public required UiPreviewNode Node { get; init; }

    /// <summary>Node local rect around its pivot in canvas logical pixels (Y-down for Skia).</summary>
    public SKRect LocalRect { get; init; }

    /// <summary>Transforms node local space (origin at pivot, Y-down) to canvas logical pixel space.</summary>
    public SKMatrix WorldMatrix { get; init; }

    /// <summary>Axis-aligned bounding box of the transformed node in canvas logical pixel space.</summary>
    public SKRect WorldBounds { get; init; }

    /// <summary>Parent world matrix (used to draw oriented anchor gizmos accurately).</summary>
    public SKMatrix ParentWorldMatrix { get; init; }

    /// <summary>Anchor rect in parent local Y-down Skia space.</summary>
    public SKRect? AnchorLocalInParent { get; init; }

    /// <summary>Effective mask clip rect in canvas space (null if unclipped).</summary>
    public SKRect? ClipCanvasBounds { get; init; }

    public float EffectiveAlpha { get; init; } = 1f;
    public int EffectiveSortingOrder { get; init; }
    public int DrawOrder { get; set; }
    public bool IsVisible { get; init; } = true;
}
