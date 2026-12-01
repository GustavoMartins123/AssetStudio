using System;
using System.IO;
using System.Linq;
using System.Threading;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

internal static class DynamicFontMaterialPreview
{
    internal static Font FindOwner(Material material, Texture2D atlas,
        Func<AssetHandle, AssetStudio.Object?> resolve, CancellationToken token)
    {
        Font? owner = null;
        var arena = material.assetsFile.assetsManager.ProjectIndex.Arena;
        for (int i = 0, count = arena.Count; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (arena.GetType(i) != ClassIDType.Font || resolve(arena.MaterializeHandle(i)) is not Font font ||
                !References(font.m_DefaultMaterial, material) || !References(font.m_Texture, atlas))
                continue;
            if (owner != null)
                throw new InvalidDataException("Multiple fonts reference this material and atlas.");
            owner = font;
        }
        return owner ?? throw new InvalidDataException("No loaded font references this material and atlas.");
    }

    private static bool References<T>(PPtr<T>? pointer, T asset) where T : AssetStudio.Object =>
        pointer != null && !pointer.IsNull && pointer.m_PathID == asset.m_PathID &&
        pointer.TryGetAssetsFile(out var source) && source == asset.assetsFile;

    internal static ShaderPreviewTexture CreateSample(Font font)
    {
        if (font.m_CharacterRectCount != 0 || font.m_FontData is not { Length: > 0 } bytes)
            throw new InvalidDataException($"'{font.m_Name}' has no embedded dynamic font for this empty atlas.");
        using var data = SKData.CreateCopy(bytes);
        using var face = SKTypeface.FromData(data) ?? throw new InvalidDataException($"Cannot read embedded font '{font.m_Name}'.");
        var codepoints = "Aa09".Select(c => (int)c)
            .Concat(FontAssetPreviewRenderer.ProbeSupportedCodepoints(face, bytes, 8))
            .Where(c => face.GetGlyph(c) != 0).Distinct().Take(4);
        string sample = string.Concat(codepoints.Select(char.ConvertFromUtf32));
        const int size = 256;
        using var textFont = new SKFont(face, 64);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        textFont.MeasureText(sample, out var bounds, paint);
        if (bounds.IsEmpty)
            throw new InvalidDataException($"'{font.m_Name}' contains no drawable sample glyphs.");
        textFont.Size *= (size - 24) / Math.Max(bounds.Width, bounds.Height);
        textFont.MeasureText(sample, out bounds, paint);
        using var bitmap = new SKBitmap(size, size, SKColorType.Alpha8, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        // Unity UV (0, 0) is at the bottom left. Skia draws from the top left.
        canvas.Translate(0, size);
        canvas.Scale(1, -1);
        canvas.DrawText(sample, size / 2f - bounds.MidX, size / 2f - bounds.MidY, SKTextAlign.Left, textFont, paint);
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.A8Unorm, 1, false, bitmap.Bytes, 1, 1, 1, 0);
    }
}
