#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public enum UiBackdropMode
{
    Dark = 0,
    Checker = 1,
    Light = 2,
    Slate = 3
}

public sealed class UiRenderOptions
{
    public int ScreenWidth { get; init; } = 1920;
    public int ScreenHeight { get; init; } = 1080;
    public float Zoom { get; init; } = 1f;
    public float PanX { get; init; }
    public float PanY { get; init; }
    public bool ShowBounds { get; init; }
    public bool ShowAnchors { get; init; } = true;
    public bool ShowInactive { get; init; }
    public UiBackdropMode Backdrop { get; init; } = UiBackdropMode.Dark;
    public long SelectedPathId { get; init; }
    public bool DrawCanvasFrame { get; init; } = true;
    public bool DrawResolutionBadge { get; init; } = true;
}

public sealed class UiLayoutResult
{
    public float CanvasWidth { get; init; }
    public float CanvasHeight { get; init; }
    public float ScaleFactor { get; init; } = 1f;
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }
    public IReadOnlyList<UiPreviewComputedRect> ComputedRects { get; init; } = Array.Empty<UiPreviewComputedRect>();
    public IReadOnlyDictionary<long, UiPreviewComputedRect> ByPathId { get; init; } = new Dictionary<long, UiPreviewComputedRect>();
    internal IReadOnlyDictionary<UiPreviewComputedRect, IReadOnlyList<UiMaskClipEntry>> MaskClipsByRect { get; init; }
        = new Dictionary<UiPreviewComputedRect, IReadOnlyList<UiMaskClipEntry>>();
}

internal readonly record struct UiMaskClipEntry(SKMatrix WorldMatrix, SKRect LocalClipRect);

public sealed class UiRenderLayoutCache
{
    public required UiLayoutResult Layout { get; init; }
    public SKMatrix CanvasToViewportMatrix { get; init; } = SKMatrix.Identity;
    public SKMatrix ViewportToCanvasMatrix { get; init; } = SKMatrix.Identity;
    public SKRect CanvasViewportRect { get; init; }
    public int ViewportWidth { get; init; }
    public int ViewportHeight { get; init; }
}

/// <summary>
/// Pure-C# Unity UI layout engine (CanvasScaler, RectTransform, Horizontal/Vertical/Grid LayoutGroups,
/// CanvasGroup alpha inheritance, Mask/RectMask2D clipping) and SkiaSharp 3.x frame renderer with hit-testing.
/// </summary>
public static class UiCanvasPreviewRenderer
{
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly ConcurrentDictionary<string, SKTypeface?> SystemTypefaceCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, SKColor> NamedRichTextColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["aqua"] = new SKColor(0x00, 0xFF, 0xFF, 0xFF),
        ["black"] = new SKColor(0x00, 0x00, 0x00, 0xFF),
        ["blue"] = new SKColor(0x00, 0x00, 0xFF, 0xFF),
        ["brown"] = new SKColor(0xA5, 0x2A, 0x2A, 0xFF),
        ["cyan"] = new SKColor(0x00, 0xFF, 0xFF, 0xFF),
        ["darkblue"] = new SKColor(0x00, 0x00, 0xA0, 0xFF),
        ["fuchsia"] = new SKColor(0xFF, 0x00, 0xFF, 0xFF),
        ["gray"] = new SKColor(0x80, 0x80, 0x80, 0xFF),
        ["green"] = new SKColor(0x00, 0x80, 0x00, 0xFF),
        ["grey"] = new SKColor(0x80, 0x80, 0x80, 0xFF),
        ["lightblue"] = new SKColor(0xAD, 0xD8, 0xE6, 0xFF),
        ["lime"] = new SKColor(0x00, 0xFF, 0x00, 0xFF),
        ["magenta"] = new SKColor(0xFF, 0x00, 0xFF, 0xFF),
        ["maroon"] = new SKColor(0x80, 0x00, 0x00, 0xFF),
        ["navy"] = new SKColor(0x00, 0x00, 0x80, 0xFF),
        ["olive"] = new SKColor(0x80, 0x80, 0x00, 0xFF),
        ["orange"] = new SKColor(0xFF, 0xA5, 0x00, 0xFF),
        ["purple"] = new SKColor(0x80, 0x00, 0x80, 0xFF),
        ["red"] = new SKColor(0xFF, 0x00, 0x00, 0xFF),
        ["silver"] = new SKColor(0xC0, 0xC0, 0xC0, 0xFF),
        ["teal"] = new SKColor(0x00, 0x80, 0x80, 0xFF),
        ["white"] = new SKColor(0xFF, 0xFF, 0xFF, 0xFF),
        ["yellow"] = new SKColor(0xFF, 0xFF, 0x00, 0xFF)
    };

    private static readonly HashSet<string> KnownStrippedTmpTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "alpha", "align", "allcaps", "br", "cspace", "font", "font-weight", "gradient",
        "indent", "line-height", "line-indent", "link", "lowercase", "margin", "mark",
        "material", "mspace", "nobr", "page", "pos", "rotate", "smallcaps", "space",
        "sprite", "strikethrough", "style", "sub", "sup", "uppercase", "voffset", "width"
    };

    public static (float CanvasWidth, float CanvasHeight, float ScaleFactor) ComputeCanvasMetrics(
        UiPreviewScalerSettings? scaler,
        int screenWidth,
        int screenHeight)
    {
        float safeW = Math.Max(1, screenWidth);
        float safeH = Math.Max(1, screenHeight);
        var s = scaler ?? new UiPreviewScalerSettings();

        float scale = 1f;
        switch (s.ScaleMode)
        {
            case 0: // ConstantPixelSize
                scale = s.ScaleFactor > 0.0001f && float.IsFinite(s.ScaleFactor) ? s.ScaleFactor : 1f;
                break;

            case 1: // ScaleWithScreenSize
            {
                float refW = s.ReferenceResolution.X > 0.001f && float.IsFinite(s.ReferenceResolution.X) ? s.ReferenceResolution.X : 1920f;
                float refH = s.ReferenceResolution.Y > 0.001f && float.IsFinite(s.ReferenceResolution.Y) ? s.ReferenceResolution.Y : 1080f;
                switch (s.ScreenMatchMode)
                {
                    case 1: // Expand
                        scale = MathF.Min(safeW / refW, safeH / refH);
                        break;
                    case 2: // Shrink
                        scale = MathF.Max(safeW / refW, safeH / refH);
                        break;
                    default: // 0 = MatchWidthOrHeight
                    {
                        float match = Math.Clamp(s.MatchWidthOrHeight, 0f, 1f);
                        float logW = MathF.Log2(safeW / refW);
                        float logH = MathF.Log2(safeH / refH);
                        scale = MathF.Pow(2f, logW * (1f - match) + logH * match);
                        break;
                    }
                }
                break;
            }

            case 2: // ConstantPhysicalSize (assumes 96 DPI fallback -> scale 1)
                scale = 1f;
                break;
        }

        if (!float.IsFinite(scale) || scale <= 0.0001f)
        {
            scale = 1f;
        }
        scale = Math.Clamp(scale, 0.01f, 100f);

        return (safeW / scale, safeH / scale, scale);
    }

    public static UiLayoutResult ComputeLayout(
        UiPreviewDocument doc,
        int screenWidth,
        int screenHeight,
        bool showInactive = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int safeScreenW = Math.Max(1, screenWidth);
        int safeScreenH = Math.Max(1, screenHeight);

        var (canvasW, canvasH, scaleFactor) = ComputeCanvasMetrics(doc.Scaler, safeScreenW, safeScreenH);

        var rawItems = new List<(UiPreviewComputedRect Computed, int TreeOrder, IReadOnlyList<UiMaskClipEntry> Masks)>();
        var byPathId = new Dictionary<long, UiPreviewComputedRect>();
        var maskStack = new List<UiMaskClipEntry>();
        int treeCounter = 0;

        var virtualRootMatrix = SKMatrix.CreateTranslation(canvasW * 0.5f, canvasH * 0.5f);
        var virtualRootPivot = new Vector2(0.5f, 0.5f);

        for (int i = 0; i < doc.Roots.Count; i++)
        {
            var root = doc.Roots[i];
            bool isFullScreenCanvasRoot = doc.Canvas.HasCanvasComponent && doc.Canvas.RenderMode != 2;

            ComputeNodeRecursive(
                node: root,
                parentW: canvasW,
                parentH: canvasH,
                parentPivot: virtualRootPivot,
                parentWorldMatrix: virtualRootMatrix,
                parentAlpha: 1f,
                parentSortingOrder: doc.Canvas.SortingOrder,
                parentClipBounds: null,
                forceFillParentAsCanvasRoot: isFullScreenCanvasRoot,
                layoutOverride: null,
                showInactive: showInactive,
                maskStack: maskStack,
                rawItems: rawItems,
                byPathId: byPathId,
                treeCounter: ref treeCounter);
        }

        // Stable painter's order: sort by EffectiveSortingOrder ascending, preserving pre-order TreeOrder on ties.
        rawItems.Sort(static (a, b) =>
        {
            int cmp = a.Computed.EffectiveSortingOrder.CompareTo(b.Computed.EffectiveSortingOrder);
            return cmp != 0 ? cmp : a.TreeOrder.CompareTo(b.TreeOrder);
        });

        var computedList = new List<UiPreviewComputedRect>(rawItems.Count);
        var maskClipsMap = new Dictionary<UiPreviewComputedRect, IReadOnlyList<UiMaskClipEntry>>(rawItems.Count);
        for (int i = 0; i < rawItems.Count; i++)
        {
            var item = rawItems[i];
            item.Computed.DrawOrder = i;
            computedList.Add(item.Computed);
            if (item.Masks.Count > 0)
            {
                maskClipsMap[item.Computed] = item.Masks;
            }
        }

        return new UiLayoutResult
        {
            CanvasWidth = canvasW,
            CanvasHeight = canvasH,
            ScaleFactor = scaleFactor,
            ScreenWidth = safeScreenW,
            ScreenHeight = safeScreenH,
            ComputedRects = computedList,
            ByPathId = byPathId,
            MaskClipsByRect = maskClipsMap
        };
    }

    public static SKBitmap RenderFrame(
        UiPreviewDocument doc,
        UiRenderOptions options,
        int viewportWidth,
        int viewportHeight,
        out UiRenderLayoutCache layoutCache)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        int vpW = Math.Clamp(viewportWidth, 16, 8192);
        int vpH = Math.Clamp(viewportHeight, 16, 8192);

        var layout = ComputeLayout(doc, options.ScreenWidth, options.ScreenHeight, options.ShowInactive);

        // Compute Canvas -> Viewport matrix (fit with comfortable padding when DrawCanvasFrame is true, or 1:1 exact fit when exporting).
        float marginFraction = options.DrawCanvasFrame ? 0.90f : 1.0f;
        float safeZoom = Math.Clamp(options.Zoom, 0.05f, 16f);
        float fitScale = MathF.Min(
            (vpW * marginFraction) / MathF.Max(1f, layout.CanvasWidth),
            (vpH * marginFraction) / MathF.Max(1f, layout.CanvasHeight));
        float totalScale = fitScale * safeZoom;

        float canvasCenterScreenX = vpW * 0.5f + options.PanX;
        float canvasCenterScreenY = vpH * 0.5f + options.PanY;
        float originX = canvasCenterScreenX - layout.CanvasWidth * 0.5f * totalScale;
        float originY = canvasCenterScreenY - layout.CanvasHeight * 0.5f * totalScale;

        var canvasToViewport = SKMatrix.Concat(
            SKMatrix.CreateTranslation(originX, originY),
            SKMatrix.CreateScale(totalScale, totalScale));

        if (!canvasToViewport.TryInvert(out var viewportToCanvas))
        {
            viewportToCanvas = SKMatrix.Identity;
        }

        var canvasRectInCanvasSpace = new SKRect(0f, 0f, layout.CanvasWidth, layout.CanvasHeight);
        var canvasViewportRect = canvasToViewport.MapRect(canvasRectInCanvasSpace);

        layoutCache = new UiRenderLayoutCache
        {
            Layout = layout,
            CanvasToViewportMatrix = canvasToViewport,
            ViewportToCanvasMatrix = viewportToCanvas,
            CanvasViewportRect = canvasViewportRect,
            ViewportWidth = vpW,
            ViewportHeight = vpH
        };

        var imageInfo = new SKImageInfo(vpW, vpH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(imageInfo);
        var imageCache = new Dictionary<SKBitmap, SKImage>();

        try
        {
            using var canvas = new SKCanvas(bitmap);

            // 1. Backdrop
            DrawBackdrop(canvas, vpW, vpH, options.Backdrop);

            // 2. Canvas frame drop shadow & backdrop plate
            if (options.DrawCanvasFrame)
            {
                DrawCanvasFrameUnderlay(canvas, canvasViewportRect, options.Backdrop);
            }

            // 3. Render UI elements in sorted painter's order (clipped optionally to canvas frame or free)
            float refPpu = doc.Scaler.ReferencePixelsPerUnit > 0f ? doc.Scaler.ReferencePixelsPerUnit : 100f;
            for (int i = 0; i < layout.ComputedRects.Count; i++)
            {
                var computed = layout.ComputedRects[i];
                if (!computed.IsVisible || computed.EffectiveAlpha <= 0.001f)
                {
                    continue;
                }

                var node = computed.Node;
                if (!node.HasVisualComponent)
                {
                    continue;
                }

                // Honor Mask.ShowMaskGraphic == false (suppresses mask graphic on the mask node itself while keeping children clipped)
                bool suppressMaskGraphic = node.Mask != null && !node.Mask.IsRectMask2D && !node.Mask.ShowMaskGraphic;

                canvas.Save();
                try
                {
                    // Apply ancestor Mask / RectMask2D clips in exact oriented mask space
                    if (layout.MaskClipsByRect.TryGetValue(computed, out var clips))
                    {
                        for (int c = 0; c < clips.Count; c++)
                        {
                            var clip = clips[c];
                            canvas.SetMatrix(SKMatrix.Concat(canvasToViewport, clip.WorldMatrix));
                            canvas.ClipRect(clip.LocalClipRect, SKClipOperation.Intersect, antialias: true);
                        }
                    }

                    // Set matrix to node's local Skia space (origin at pivot, Y-down)
                    canvas.SetMatrix(SKMatrix.Concat(canvasToViewport, computed.WorldMatrix));

                    if (!suppressMaskGraphic)
                    {
                        if (node.Image != null)
                        {
                            DrawImageNode(canvas, computed.LocalRect, node.Image, computed.EffectiveAlpha, refPpu, doc.Resources, imageCache);
                        }
                        if (node.RawImage != null)
                        {
                            DrawRawImageNode(canvas, computed.LocalRect, node.RawImage, computed.EffectiveAlpha, doc.Resources, imageCache);
                        }
                    }

                    if (node.LegacyText != null)
                    {
                        DrawLegacyTextNode(canvas, computed.LocalRect, node.LegacyText, computed.EffectiveAlpha, doc.Resources);
                    }

                    if (node.TmpText != null)
                    {
                        DrawTmpTextNode(canvas, computed.LocalRect, node.TmpText, computed.EffectiveAlpha, doc.Resources, imageCache);
                    }
                }
                finally
                {
                    canvas.Restore();
                }
            }

            // 4. Canvas outer hairline border & resolution badge
            if (options.DrawCanvasFrame)
            {
                DrawCanvasFrameBorder(canvas, canvasViewportRect);
            }

            if (options.DrawResolutionBadge && options.DrawCanvasFrame)
            {
                DrawResolutionBadge(canvas, canvasViewportRect, layout, vpW, vpH);
            }

            // 5. Bounds wireframe overlay
            if (options.ShowBounds)
            {
                DrawBoundsOverlay(canvas, layout, canvasToViewport, options.SelectedPathId);
            }

            // 6. Selected element highlight + anchor gizmos
            if (options.SelectedPathId != 0 && layout.ByPathId.TryGetValue(options.SelectedPathId, out var selectedRect))
            {
                DrawSelectionOverlay(canvas, selectedRect, canvasToViewport, options.ShowAnchors);
            }

            canvas.Flush();
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            foreach (var img in imageCache.Values)
            {
                img.Dispose();
            }
        }
    }

    public static UiPreviewNode? HitTest(UiRenderLayoutCache? cache, float viewportX, float viewportY)
    {
        if (cache == null || cache.Layout.ComputedRects.Count == 0)
        {
            return null;
        }

        var canvasPt = cache.ViewportToCanvasMatrix.MapPoint(viewportX, viewportY);
        var rects = cache.Layout.ComputedRects;

        UiPreviewNode? nonVisualFallback = null;

        // Iterate front-to-back (reverse draw order)
        for (int i = rects.Count - 1; i >= 0; i--)
        {
            var computed = rects[i];
            if (!computed.IsVisible)
            {
                continue;
            }

            if (computed.LocalRect.Width <= 0.01f || computed.LocalRect.Height <= 0.01f)
            {
                continue;
            }

            // Reject points outside any ancestor mask clip
            if (cache.Layout.MaskClipsByRect.TryGetValue(computed, out var clips))
            {
                bool clippedOut = false;
                for (int c = 0; c < clips.Count; c++)
                {
                    if (clips[c].WorldMatrix.TryInvert(out var invMask))
                    {
                        var maskPt = invMask.MapPoint(canvasPt);
                        if (!clips[c].LocalClipRect.Contains(maskPt))
                        {
                            clippedOut = true;
                            break;
                        }
                    }
                }
                if (clippedOut)
                {
                    continue;
                }
            }

            if (!computed.WorldMatrix.TryInvert(out var invWorld))
            {
                continue;
            }

            var localPt = invWorld.MapPoint(canvasPt);
            if (!computed.LocalRect.Contains(localPt))
            {
                continue;
            }

            // Prefer frontmost visual element; remember frontmost interactive container as fallback.
            if (computed.Node.HasVisualComponent)
            {
                return computed.Node;
            }

            nonVisualFallback ??= computed.Node;
        }

        return nonVisualFallback;
    }

    // -------------------------------------------------------------------------
    // Recursive Layout & LayoutGroup Engine
    // -------------------------------------------------------------------------

    private readonly record struct ChildLayoutOverride(float Width, float Height, float PivotLocalXSkia, float PivotLocalYSkia);

    private static void ComputeNodeRecursive(
        UiPreviewNode node,
        float parentW,
        float parentH,
        Vector2 parentPivot,
        SKMatrix parentWorldMatrix,
        float parentAlpha,
        int parentSortingOrder,
        SKRect? parentClipBounds,
        bool forceFillParentAsCanvasRoot,
        ChildLayoutOverride? layoutOverride,
        bool showInactive,
        List<UiMaskClipEntry> maskStack,
        List<(UiPreviewComputedRect Computed, int TreeOrder, IReadOnlyList<UiMaskClipEntry> Masks)> rawItems,
        Dictionary<long, UiPreviewComputedRect> byPathId,
        ref int treeCounter)
    {
        bool isVisible = node.IsActiveInHierarchy || showInactive;
        if (!isVisible)
        {
            return;
        }

        var rt = node.Rect;
        float px = float.IsFinite(rt.Pivot.X) ? rt.Pivot.X : 0.5f;
        float py = float.IsFinite(rt.Pivot.Y) ? rt.Pivot.Y : 0.5f;

        float width;
        float height;
        float pivotXSkia;
        float pivotYSkia;
        SKRect? anchorLocalInParent = null;

        if (forceFillParentAsCanvasRoot)
        {
            px = 0.5f;
            py = 0.5f;
            width = parentW;
            height = parentH;
            pivotXSkia = 0f;
            pivotYSkia = 0f;
        }
        else if (layoutOverride.HasValue)
        {
            width = layoutOverride.Value.Width;
            height = layoutOverride.Value.Height;
            pivotXSkia = layoutOverride.Value.PivotLocalXSkia;
            pivotYSkia = layoutOverride.Value.PivotLocalYSkia;

            float aMinX = (rt.AnchorMin.X - parentPivot.X) * parentW;
            float aMaxX = (rt.AnchorMax.X - parentPivot.X) * parentW;
            float aMinY = (rt.AnchorMin.Y - parentPivot.Y) * parentH;
            float aMaxY = (rt.AnchorMax.Y - parentPivot.Y) * parentH;
            anchorLocalInParent = new SKRect(aMinX, -aMaxY, aMaxX, -aMinY);
        }
        else
        {
            // Exact Unity RectTransform math in parent local Y-up space (origin at parent pivot)
            float anchorMinX = (rt.AnchorMin.X - parentPivot.X) * parentW;
            float anchorMaxX = (rt.AnchorMax.X - parentPivot.X) * parentW;
            float anchorMinY = (rt.AnchorMin.Y - parentPivot.Y) * parentH;
            float anchorMaxY = (rt.AnchorMax.Y - parentPivot.Y) * parentH;

            width = (anchorMaxX - anchorMinX) + rt.SizeDelta.X;
            height = (anchorMaxY - anchorMinY) + rt.SizeDelta.Y;

            float pivotPosXUp = anchorMinX + (anchorMaxX - anchorMinX) * px + rt.AnchoredPosition.X;
            float pivotPosYUp = anchorMinY + (anchorMaxY - anchorMinY) * py + rt.AnchoredPosition.Y;

            pivotXSkia = pivotPosXUp;
            pivotYSkia = -pivotPosYUp;

            anchorLocalInParent = new SKRect(anchorMinX, -anchorMaxY, anchorMaxX, -anchorMinY);
        }

        if (!float.IsFinite(width)) width = 0f;
        if (!float.IsFinite(height)) height = 0f;

        // Child local rect around its pivot in Y-down Skia coordinates:
        // Unity Y-up: x in [-px*w .. (1-px)*w], y_up in [-py*h .. (1-py)*h]
        // Skia Y-down: y_down = -y_up -> top = -(1-py)*h, bottom = +py*h
        float localLeft = -px * width;
        float localRight = (1f - px) * width;
        float localTop = -(1f - py) * height;
        float localBottom = py * height;
        var localRect = SKRect.Create(
            MathF.Min(localLeft, localRight),
            MathF.Min(localTop, localBottom),
            MathF.Abs(width),
            MathF.Abs(height));

        float sx = float.IsFinite(rt.LocalScale.X) ? rt.LocalScale.X : 1f;
        float sy = float.IsFinite(rt.LocalScale.Y) ? rt.LocalScale.Y : 1f;
        float rotDeg = float.IsFinite(rt.LocalRotationZDegrees) ? rt.LocalRotationZDegrees : 0f;

        SKMatrix worldMatrix;
        if (forceFillParentAsCanvasRoot)
        {
            worldMatrix = parentWorldMatrix;
        }
        else
        {
            var scaleMat = (MathF.Abs(sx - 1f) > 0.0001f || MathF.Abs(sy - 1f) > 0.0001f)
                ? SKMatrix.CreateScale(sx, sy)
                : SKMatrix.Identity;
            var rotMat = MathF.Abs(rotDeg) > 0.0001f
                ? SKMatrix.CreateRotationDegrees(-rotDeg)
                : SKMatrix.Identity;
            var transMat = SKMatrix.CreateTranslation(pivotXSkia, pivotYSkia);
            var localToParent = SKMatrix.Concat(transMat, SKMatrix.Concat(rotMat, scaleMat));
            worldMatrix = SKMatrix.Concat(parentWorldMatrix, localToParent);
        }

        var worldBounds = ComputeTransformedBounds(worldMatrix, localRect);

        // Effective CanvasGroup alpha inheritance
        float effectiveAlpha = parentAlpha;
        if (node.CanvasGroup != null)
        {
            float cgAlpha = Math.Clamp(node.CanvasGroup.Alpha, 0f, 1f);
            effectiveAlpha = node.CanvasGroup.IgnoreParentGroups ? cgAlpha : parentAlpha * cgAlpha;
        }

        // Dim inactive elements slightly when ShowInactive is enabled so they're visibly distinguishable
        if (!node.IsActiveInHierarchy)
        {
            effectiveAlpha *= 0.45f;
        }

        // Effective SortingOrder (nested Canvas OverrideSorting)
        int effectiveSortingOrder = node.NestedCanvas is { OverrideSorting: true }
            ? node.NestedCanvas.SortingOrder
            : parentSortingOrder;

        var computed = new UiPreviewComputedRect
        {
            Node = node,
            LocalRect = localRect,
            WorldMatrix = worldMatrix,
            WorldBounds = worldBounds,
            ParentWorldMatrix = parentWorldMatrix,
            AnchorLocalInParent = anchorLocalInParent,
            ClipCanvasBounds = parentClipBounds,
            EffectiveAlpha = effectiveAlpha,
            EffectiveSortingOrder = effectiveSortingOrder,
            IsVisible = isVisible
        };

        IReadOnlyList<UiMaskClipEntry> capturedMasks = maskStack.Count > 0
            ? maskStack.ToArray()
            : Array.Empty<UiMaskClipEntry>();

        rawItems.Add((computed, treeCounter++, capturedMasks));
        if (node.GameObjectPathId != 0 && !byPathId.ContainsKey(node.GameObjectPathId))
        {
            byPathId[node.GameObjectPathId] = computed;
        }

        if (node.Children.Count == 0)
        {
            return;
        }

        // Push Mask / RectMask2D clip for children (skip degenerate 0x0 runtime-sized ScrollRect viewports so child content stays inspectable)
        bool pushedMask = false;
        SKRect? childClipBounds = parentClipBounds;
        if (node.Mask != null)
        {
            var pad = node.Mask.Padding; // X=left, Y=bottom, Z=right, W=top
            var maskLocalClip = new SKRect(
                localRect.Left + pad.X,
                localRect.Top + pad.W,
                localRect.Right - pad.Z,
                localRect.Bottom - pad.Y);
            if (maskLocalClip.Right < maskLocalClip.Left) maskLocalClip.Right = maskLocalClip.Left;
            if (maskLocalClip.Bottom < maskLocalClip.Top) maskLocalClip.Bottom = maskLocalClip.Top;

            if (maskLocalClip.Width > 0.5f && maskLocalClip.Height > 0.5f)
            {
                maskStack.Add(new UiMaskClipEntry(worldMatrix, maskLocalClip));
                pushedMask = true;

                var maskWorldAabb = ComputeTransformedBounds(worldMatrix, maskLocalClip);
                childClipBounds = parentClipBounds.HasValue
                    ? SKRect.Intersect(parentClipBounds.Value, maskWorldAabb)
                    : maskWorldAabb;
            }
        }

        try
        {
            // Compute LayoutGroup overrides if this node drives its children's layout
            Dictionary<UiPreviewNode, ChildLayoutOverride>? childOverrides = null;
            if (node.LayoutGroup != null && node.LayoutGroup.Kind != UiPreviewLayoutGroupKind.None)
            {
                childOverrides = ComputeLayoutGroupChildOverrides(node, localRect, MathF.Abs(width), MathF.Abs(height), showInactive);
            }

            var selfPivot = new Vector2(px, py);
            for (int i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                ChildLayoutOverride? ov = null;
                if (childOverrides != null && childOverrides.TryGetValue(child, out var foundOv))
                {
                    ov = foundOv;
                }

                ComputeNodeRecursive(
                    node: child,
                    parentW: MathF.Abs(width),
                    parentH: MathF.Abs(height),
                    parentPivot: selfPivot,
                    parentWorldMatrix: worldMatrix,
                    parentAlpha: effectiveAlpha,
                    parentSortingOrder: effectiveSortingOrder,
                    parentClipBounds: childClipBounds,
                    forceFillParentAsCanvasRoot: false,
                    layoutOverride: ov,
                    showInactive: showInactive,
                    maskStack: maskStack,
                    rawItems: rawItems,
                    byPathId: byPathId,
                    treeCounter: ref treeCounter);
            }
        }
        finally
        {
            if (pushedMask)
            {
                maskStack.RemoveAt(maskStack.Count - 1);
            }
        }
    }

    private static Dictionary<UiPreviewNode, ChildLayoutOverride>? ComputeLayoutGroupChildOverrides(
        UiPreviewNode parent,
        SKRect parentLocalRect,
        float parentW,
        float parentH,
        bool showInactive)
    {
        var lg = parent.LayoutGroup;
        if (lg == null || lg.Kind == UiPreviewLayoutGroupKind.None)
        {
            return null;
        }

        var managed = new List<UiPreviewNode>();
        for (int i = 0; i < parent.Children.Count; i++)
        {
            var c = parent.Children[i];
            if (!c.IsActiveInHierarchy && !showInactive) continue;
            if (c.LayoutElement is { IgnoreLayout: true }) continue;
            managed.Add(c);
        }

        if (managed.Count == 0)
        {
            return null;
        }

        float innerLeft = parentLocalRect.Left + lg.PaddingLeft;
        float innerTop = parentLocalRect.Top + lg.PaddingTop;
        float innerW = MathF.Max(0f, parentW - lg.PaddingLeft - lg.PaddingRight);
        float innerH = MathF.Max(0f, parentH - lg.PaddingTop - lg.PaddingBottom);

        int alignCol = lg.ChildAlignment % 3; // 0=Left, 1=Center, 2=Right
        int alignRow = lg.ChildAlignment / 3; // 0=Top, 1=Middle, 2=Bottom

        var result = new Dictionary<UiPreviewNode, ChildLayoutOverride>(managed.Count);

        if (lg.Kind == UiPreviewLayoutGroupKind.Horizontal || lg.Kind == UiPreviewLayoutGroupKind.Vertical)
        {
            bool isHoriz = lg.Kind == UiPreviewLayoutGroupKind.Horizontal;
            var ordered = lg.ReverseArrangement ? Enumerable.Reverse(managed).ToList() : managed;
            int count = ordered.Count;

            var widths = new float[count];
            var heights = new float[count];
            var flexW = new float[count];
            var flexH = new float[count];

            for (int i = 0; i < count; i++)
            {
                var c = ordered[i];
                var le = c.LayoutElement;

                float naturalW = MathF.Abs((c.Rect.AnchorMax.X - c.Rect.AnchorMin.X) * parentW + c.Rect.SizeDelta.X);
                float naturalH = MathF.Abs((c.Rect.AnchorMax.Y - c.Rect.AnchorMin.Y) * parentH + c.Rect.SizeDelta.Y);

                float w = naturalW;
                if (lg.ChildControlWidth)
                {
                    if (le != null && le.PreferredWidth >= 0f) w = le.PreferredWidth;
                    else if (le != null && le.MinWidth >= 0f) w = le.MinWidth;
                    else if (w <= 0.01f) w = 100f;
                }

                float h = naturalH;
                if (lg.ChildControlHeight)
                {
                    if (le != null && le.PreferredHeight >= 0f) h = le.PreferredHeight;
                    else if (le != null && le.MinHeight >= 0f) h = le.MinHeight;
                    else if (h <= 0.01f) h = 40f;
                }

                widths[i] = MathF.Max(0f, w);
                heights[i] = MathF.Max(0f, h);
                flexW[i] = (le != null && le.FlexibleWidth >= 0f) ? le.FlexibleWidth : (lg.ChildForceExpandWidth ? 1f : 0f);
                flexH[i] = (le != null && le.FlexibleHeight >= 0f) ? le.FlexibleHeight : (lg.ChildForceExpandHeight ? 1f : 0f);
            }

            if (isHoriz)
            {
                float totalSpacing = lg.SpacingX * Math.Max(0, count - 1);
                float sumW = 0f;
                float sumFlex = 0f;
                for (int i = 0; i < count; i++)
                {
                    sumW += widths[i];
                    sumFlex += flexW[i];
                }

                if (lg.ChildControlWidth && sumFlex > 0f)
                {
                    float remaining = innerW - totalSpacing - sumW;
                    if (remaining > 0f)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            widths[i] += remaining * (flexW[i] / sumFlex);
                        }
                        sumW = innerW - totalSpacing;
                    }
                    else if (sumW > innerW - totalSpacing && innerW > totalSpacing && sumW > 0.001f)
                    {
                        float shrink = (innerW - totalSpacing) / sumW;
                        for (int i = 0; i < count; i++) widths[i] *= shrink;
                        sumW = innerW - totalSpacing;
                    }
                }

                if (lg.ChildControlHeight && lg.ChildForceExpandHeight)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (flexH[i] > 0f) heights[i] = MathF.Max(heights[i], innerH);
                    }
                }

                float totalContentW = sumW + totalSpacing;
                float startX = alignCol switch
                {
                    1 => innerLeft + (innerW - totalContentW) * 0.5f,
                    2 => innerLeft + (innerW - totalContentW),
                    _ => innerLeft
                };

                float curX = startX;
                for (int i = 0; i < count; i++)
                {
                    var c = ordered[i];
                    float cw = widths[i];
                    float ch = heights[i];
                    float cy = alignRow switch
                    {
                        1 => innerTop + (innerH - ch) * 0.5f,
                        2 => innerTop + (innerH - ch),
                        _ => innerTop
                    };

                    float cpx = float.IsFinite(c.Rect.Pivot.X) ? c.Rect.Pivot.X : 0.5f;
                    float cpy = float.IsFinite(c.Rect.Pivot.Y) ? c.Rect.Pivot.Y : 0.5f;
                    result[c] = new ChildLayoutOverride(cw, ch, curX + cpx * cw, cy + (1f - cpy) * ch);
                    curX += cw + lg.SpacingX;
                }
            }
            else // Vertical
            {
                float totalSpacing = lg.SpacingY * Math.Max(0, count - 1);
                float sumH = 0f;
                float sumFlex = 0f;
                for (int i = 0; i < count; i++)
                {
                    sumH += heights[i];
                    sumFlex += flexH[i];
                }

                if (lg.ChildControlHeight && sumFlex > 0f)
                {
                    float remaining = innerH - totalSpacing - sumH;
                    if (remaining > 0f)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            heights[i] += remaining * (flexH[i] / sumFlex);
                        }
                        sumH = innerH - totalSpacing;
                    }
                    else if (sumH > innerH - totalSpacing && innerH > totalSpacing && sumH > 0.001f)
                    {
                        float shrink = (innerH - totalSpacing) / sumH;
                        for (int i = 0; i < count; i++) heights[i] *= shrink;
                        sumH = innerH - totalSpacing;
                    }
                }

                if (lg.ChildControlWidth && lg.ChildForceExpandWidth)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (flexW[i] > 0f) widths[i] = MathF.Max(widths[i], innerW);
                    }
                }

                float totalContentH = sumH + totalSpacing;
                float startY = alignRow switch
                {
                    1 => innerTop + (innerH - totalContentH) * 0.5f,
                    2 => innerTop + (innerH - totalContentH),
                    _ => innerTop
                };

                float curY = startY;
                for (int i = 0; i < count; i++)
                {
                    var c = ordered[i];
                    float cw = widths[i];
                    float ch = heights[i];
                    float cx = alignCol switch
                    {
                        1 => innerLeft + (innerW - cw) * 0.5f,
                        2 => innerLeft + (innerW - cw),
                        _ => innerLeft
                    };

                    float cpx = float.IsFinite(c.Rect.Pivot.X) ? c.Rect.Pivot.X : 0.5f;
                    float cpy = float.IsFinite(c.Rect.Pivot.Y) ? c.Rect.Pivot.Y : 0.5f;
                    result[c] = new ChildLayoutOverride(cw, ch, cx + cpx * cw, curY + (1f - cpy) * ch);
                    curY += ch + lg.SpacingY;
                }
            }
        }
        else if (lg.Kind == UiPreviewLayoutGroupKind.Grid)
        {
            float cellW = MathF.Max(1f, lg.GridCellSize.X);
            float cellH = MathF.Max(1f, lg.GridCellSize.Y);
            int n = managed.Count;

            int cols;
            int rows;
            if (lg.GridConstraint == 1) // FixedColumnCount
            {
                cols = Math.Max(1, lg.GridConstraintCount);
                rows = (n + cols - 1) / cols;
            }
            else if (lg.GridConstraint == 2) // FixedRowCount
            {
                rows = Math.Max(1, lg.GridConstraintCount);
                cols = (n + rows - 1) / rows;
            }
            else if (lg.GridStartAxis == 0) // Flexible + Horizontal
            {
                cols = Math.Max(1, (int)MathF.Floor((innerW + lg.SpacingX + 0.001f) / MathF.Max(1f, cellW + lg.SpacingX)));
                cols = Math.Min(cols, n);
                rows = (n + cols - 1) / cols;
            }
            else // Flexible + Vertical
            {
                rows = Math.Max(1, (int)MathF.Floor((innerH + lg.SpacingY + 0.001f) / MathF.Max(1f, cellH + lg.SpacingY)));
                rows = Math.Min(rows, n);
                cols = (n + rows - 1) / rows;
            }

            float gridW = cols * cellW + Math.Max(0, cols - 1) * lg.SpacingX;
            float gridH = rows * cellH + Math.Max(0, rows - 1) * lg.SpacingY;

            float originX = alignCol switch
            {
                1 => innerLeft + (innerW - gridW) * 0.5f,
                2 => innerLeft + (innerW - gridW),
                _ => innerLeft
            };
            float originY = alignRow switch
            {
                1 => innerTop + (innerH - gridH) * 0.5f,
                2 => innerTop + (innerH - gridH),
                _ => innerTop
            };

            bool rightToLeft = lg.GridStartCorner is 1 or 3;
            bool bottomToTop = lg.GridStartCorner is 2 or 3;

            for (int i = 0; i < n; i++)
            {
                int col = lg.GridStartAxis == 0 ? (i % cols) : (i / rows);
                int row = lg.GridStartAxis == 0 ? (i / cols) : (i % rows);
                if (rightToLeft) col = (cols - 1) - col;
                if (bottomToTop) row = (rows - 1) - row;

                float cx = originX + col * (cellW + lg.SpacingX);
                float cy = originY + row * (cellH + lg.SpacingY);

                var c = managed[i];
                float cpx = float.IsFinite(c.Rect.Pivot.X) ? c.Rect.Pivot.X : 0.5f;
                float cpy = float.IsFinite(c.Rect.Pivot.Y) ? c.Rect.Pivot.Y : 0.5f;
                result[c] = new ChildLayoutOverride(cellW, cellH, cx + cpx * cellW, cy + (1f - cpy) * cellH);
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Backdrop & Canvas Frame Rendering
    // -------------------------------------------------------------------------

    private static void DrawBackdrop(SKCanvas canvas, int width, int height, UiBackdropMode mode)
    {
        switch (mode)
        {
            case UiBackdropMode.Light:
                canvas.Clear(new SKColor(0xE6, 0xE9, 0xEF, 0xFF));
                break;

            case UiBackdropMode.Slate:
                canvas.Clear(new SKColor(0x26, 0x2B, 0x35, 0xFF));
                break;

            case UiBackdropMode.Checker:
            {
                var light = new SKColor(0x32, 0x37, 0x42, 0xFF);
                var dark = new SKColor(0x24, 0x28, 0x31, 0xFF);
                canvas.Clear(dark);
                using var paint = new SKPaint { Color = light, Style = SKPaintStyle.Fill, IsAntialias = false };
                const int cell = 16;
                for (int y = 0; y < height; y += cell)
                {
                    int rowOffset = ((y / cell) & 1) * cell;
                    for (int x = rowOffset; x < width; x += cell * 2)
                    {
                        canvas.DrawRect(x, y, cell, cell, paint);
                    }
                }
                break;
            }

            case UiBackdropMode.Dark:
            default:
                canvas.Clear(new SKColor(0x18, 0x1B, 0x22, 0xFF));
                break;
        }
    }

    private static void DrawCanvasFrameUnderlay(SKCanvas canvas, SKRect canvasViewportRect, UiBackdropMode backdrop)
    {
        // Soft layered drop shadow behind the Canvas surface
        for (int s = 3; s >= 1; s--)
        {
            float inflate = s * 3.5f;
            var shadowRect = new SKRect(
                canvasViewportRect.Left - inflate * 0.5f,
                canvasViewportRect.Top + s * 1.5f,
                canvasViewportRect.Right + inflate * 0.5f,
                canvasViewportRect.Bottom + inflate);
            using var shadowPaint = new SKPaint
            {
                Color = new SKColor(0, 0, 0, (byte)(28 - s * 5)),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawRoundRect(shadowRect, 4f, 4f, shadowPaint);
        }

        // Subtle inner canvas backdrop so transparent overlays remain readable
        var plateColor = backdrop switch
        {
            UiBackdropMode.Light => new SKColor(0xF5, 0xF7, 0xFA, 0xFF),
            UiBackdropMode.Checker => new SKColor(0x1E, 0x22, 0x2B, 0xD8),
            UiBackdropMode.Slate => new SKColor(0x1D, 0x21, 0x2A, 0xFF),
            _ => new SKColor(0x12, 0x15, 0x1B, 0xFF)
        };
        using var platePaint = new SKPaint { Color = plateColor, Style = SKPaintStyle.Fill, IsAntialias = false };
        canvas.DrawRect(canvasViewportRect, platePaint);
    }

    private static void DrawCanvasFrameBorder(SKCanvas canvas, SKRect canvasViewportRect)
    {
        using var borderPaint = new SKPaint
        {
            Color = new SKColor(0x5A, 0x67, 0x7D, 0xC8),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = false
        };
        canvas.DrawRect(canvasViewportRect, borderPaint);
    }

    private static void DrawResolutionBadge(SKCanvas canvas, SKRect canvasViewportRect, UiLayoutResult layout, int vpW, int vpH)
    {
        string label = string.Create(
            CultureInfo.InvariantCulture,
            $"{layout.ScreenWidth}×{layout.ScreenHeight} • Logical {layout.CanvasWidth:0}×{layout.CanvasHeight:0} • Scale {layout.ScaleFactor:0.##}x");

        var typeface = ResolveSystemTypeface(null, bold: false, italic: false);
        using var font = new SKFont(typeface, 11.5f) { Edging = SKFontEdging.Antialias, Subpixel = true };
        using var textPaint = new SKPaint { Color = new SKColor(0xD8, 0xE0, 0xEE, 0xFF), IsAntialias = true };
        float textW = font.MeasureText(label, textPaint);

        float padX = 8f;
        float badgeW = textW + padX * 2f;
        float badgeH = 20f;
        float x = Math.Clamp(canvasViewportRect.Left, 8f, Math.Max(8f, vpW - badgeW - 8f));
        float y = canvasViewportRect.Top - badgeH - 6f;
        if (y < 6f) y = Math.Min(vpH - badgeH - 6f, canvasViewportRect.Top + 6f);

        var badgeRect = SKRect.Create(x, y, badgeW, badgeH);
        using var bgPaint = new SKPaint { Color = new SKColor(0x12, 0x15, 0x1C, 0xCC), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var rimPaint = new SKPaint { Color = new SKColor(0x46, 0x52, 0x66, 0xB0), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        canvas.DrawRoundRect(badgeRect, 4f, 4f, bgPaint);
        canvas.DrawRoundRect(badgeRect, 4f, 4f, rimPaint);

        float baselineY = badgeRect.Top + (badgeH - font.Metrics.Ascent - font.Metrics.Descent) * 0.5f;
        canvas.DrawText(label, badgeRect.Left + padX, baselineY, SKTextAlign.Left, font, textPaint);
    }

    // -------------------------------------------------------------------------
    // Image & RawImage Rendering
    // -------------------------------------------------------------------------

    private static void DrawImageNode(
        SKCanvas canvas,
        SKRect dstRect,
        UiPreviewImageData image,
        float effectiveAlpha,
        float referencePpu,
        UiPreviewResourceBank resources,
        Dictionary<SKBitmap, SKImage> imageCache)
    {
        if (dstRect.Width <= 0.01f || dstRect.Height <= 0.01f)
        {
            return;
        }

        var tint = ToSkColor(image.Color, effectiveAlpha);
        if (tint.Alpha == 0)
        {
            return;
        }

        if (!resources.TryGetBitmap(image.ResourceKey, out var bmp) || bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
        {
            // Solid-color fallback (very common for Unity UI panels/backgrounds with Sprite == null)
            using var solidPaint = new SKPaint { Color = tint, Style = SKPaintStyle.Fill, IsAntialias = true };
            if (image.ImageType == 3) // Filled solid rect
            {
                DrawWithFillClip(canvas, dstRect, image, () => canvas.DrawRect(dstRect, solidPaint));
            }
            else
            {
                canvas.DrawRect(dstRect, solidPaint);
            }
            return;
        }

        var skImg = GetOrCreateImage(bmp, imageCache);
        using var colorFilter = SKColorFilter.CreateBlendMode(tint, SKBlendMode.Modulate);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ColorFilter = colorFilter
        };

        float ppuMult = (referencePpu > 0f && image.SpritePixelsPerUnit > 0f)
            ? (referencePpu / image.SpritePixelsPerUnit)
            : 1f;

        switch (image.ImageType)
        {
            case 1: // Sliced (9-slice)
                DrawSlicedImage(canvas, skImg, bmp.Width, bmp.Height, dstRect, image.SpriteBorder, ppuMult, image.FillCenter, paint);
                break;

            case 2: // Tiled
                DrawTiledImage(canvas, skImg, dstRect, ppuMult, paint);
                break;

            case 3: // Filled
            {
                var fitDst = image.PreserveAspect ? FitPreserveAspect(dstRect, bmp.Width, bmp.Height) : dstRect;
                var fullSrc = new SKRect(0f, 0f, bmp.Width, bmp.Height);
                DrawWithFillClip(canvas, fitDst, image, () => canvas.DrawImage(skImg, fullSrc, fitDst, LinearSampling, paint));
                break;
            }

            case 0: // Simple
            default:
            {
                var fitDst = image.PreserveAspect ? FitPreserveAspect(dstRect, bmp.Width, bmp.Height) : dstRect;
                var fullSrc = new SKRect(0f, 0f, bmp.Width, bmp.Height);
                canvas.DrawImage(skImg, fullSrc, fitDst, LinearSampling, paint);
                break;
            }
        }
    }

    private static void DrawSlicedImage(
        SKCanvas canvas,
        SKImage skImg,
        int bmpW,
        int bmpH,
        SKRect dst,
        Vector4 border,
        float ppuMult,
        bool fillCenter,
        SKPaint paint)
    {
        // Unity Sprite.m_Border: X = left, Y = bottom, Z = right, W = top
        float sL = Math.Clamp(border.X, 0f, bmpW);
        float sB = Math.Clamp(border.Y, 0f, bmpH);
        float sR = Math.Clamp(border.Z, 0f, bmpW - sL);
        float sT = Math.Clamp(border.W, 0f, bmpH - sB);

        if (sL <= 0.001f && sR <= 0.001f && sT <= 0.001f && sB <= 0.001f)
        {
            canvas.DrawImage(skImg, new SKRect(0f, 0f, bmpW, bmpH), dst, LinearSampling, paint);
            return;
        }

        float dL = sL * ppuMult;
        float dR = sR * ppuMult;
        float dT = sT * ppuMult;
        float dB = sB * ppuMult;

        if (dL + dR > dst.Width && (dL + dR) > 0.001f)
        {
            float k = dst.Width / (dL + dR);
            dL *= k;
            dR *= k;
        }
        if (dT + dB > dst.Height && (dT + dB) > 0.001f)
        {
            float k = dst.Height / (dT + dB);
            dT *= k;
            dB *= k;
        }

        ReadOnlySpan<float> srcX = stackalloc float[] { 0f, sL, bmpW - sR, bmpW };
        ReadOnlySpan<float> srcY = stackalloc float[] { 0f, sT, bmpH - sB, bmpH };
        ReadOnlySpan<float> dstX = stackalloc float[] { dst.Left, dst.Left + dL, dst.Right - dR, dst.Right };
        ReadOnlySpan<float> dstY = stackalloc float[] { dst.Top, dst.Top + dT, dst.Bottom - dB, dst.Bottom };

        for (int row = 0; row < 3; row++)
        {
            float sy0 = srcY[row];
            float sy1 = srcY[row + 1];
            float dy0 = dstY[row];
            float dy1 = dstY[row + 1];
            if (sy1 - sy0 <= 0.001f || dy1 - dy0 <= 0.001f) continue;

            for (int col = 0; col < 3; col++)
            {
                if (row == 1 && col == 1 && !fillCenter) continue;

                float sx0 = srcX[col];
                float sx1 = srcX[col + 1];
                float dx0 = dstX[col];
                float dx1 = dstX[col + 1];
                if (sx1 - sx0 <= 0.001f || dx1 - dx0 <= 0.001f) continue;

                canvas.DrawImage(skImg, new SKRect(sx0, sy0, sx1, sy1), new SKRect(dx0, dy0, dx1, dy1), LinearSampling, paint);
            }
        }
    }

    private static void DrawTiledImage(SKCanvas canvas, SKImage skImg, SKRect dst, float ppuMult, SKPaint paint)
    {
        float safeScale = Math.Clamp(ppuMult, 0.01f, 64f);
        var localMatrix = SKMatrix.Concat(
            SKMatrix.CreateTranslation(dst.Left, dst.Top),
            SKMatrix.CreateScale(safeScale, safeScale));

        using var shader = skImg.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, LinearSampling, localMatrix);
        using var tiledPaint = new SKPaint
        {
            IsAntialias = true,
            Shader = shader,
            ColorFilter = paint.ColorFilter
        };
        canvas.DrawRect(dst, tiledPaint);
    }

    private static void DrawWithFillClip(SKCanvas canvas, SKRect dst, UiPreviewImageData image, Action drawAction)
    {
        float amount = Math.Clamp(image.FillAmount, 0f, 1f);
        if (amount <= 0.0001f)
        {
            return;
        }
        if (amount >= 0.9999f)
        {
            drawAction();
            return;
        }

        canvas.Save();
        try
        {
            switch (image.FillMethod)
            {
                case 0: // Horizontal (0=Left, 1=Right)
                {
                    float w = dst.Width * amount;
                    var clip = image.FillOrigin == 1
                        ? new SKRect(dst.Right - w, dst.Top, dst.Right, dst.Bottom)
                        : new SKRect(dst.Left, dst.Top, dst.Left + w, dst.Bottom);
                    canvas.ClipRect(clip, SKClipOperation.Intersect, antialias: true);
                    break;
                }

                case 1: // Vertical (0=Bottom, 1=Top)
                {
                    float h = dst.Height * amount;
                    var clip = image.FillOrigin == 1
                        ? new SKRect(dst.Left, dst.Top, dst.Right, dst.Top + h)
                        : new SKRect(dst.Left, dst.Bottom - h, dst.Right, dst.Bottom);
                    canvas.ClipRect(clip, SKClipOperation.Intersect, antialias: true);
                    break;
                }

                case 2: // Radial90 (0=BL, 1=TL, 2=TR, 3=BR)
                {
                    float radius = MathF.Sqrt(dst.Width * dst.Width + dst.Height * dst.Height) * 1.15f;
                    var (pivot, cwStart, ccwStart) = image.FillOrigin switch
                    {
                        1 => (new SKPoint(dst.Left, dst.Top), 0f, 90f),
                        2 => (new SKPoint(dst.Right, dst.Top), 90f, 180f),
                        3 => (new SKPoint(dst.Right, dst.Bottom), 180f, 270f),
                        _ => (new SKPoint(dst.Left, dst.Bottom), -90f, 0f)
                    };
                    float startDeg = image.FillClockwise ? cwStart : ccwStart;
                    float sweepDeg = (image.FillClockwise ? 90f : -90f) * amount;
                    ClipRadialWedge(canvas, dst, pivot, radius, startDeg, sweepDeg);
                    break;
                }

                case 3: // Radial180 (0=Bottom, 1=Left, 2=Top, 3=Right)
                {
                    float radius = MathF.Sqrt(dst.Width * dst.Width + dst.Height * dst.Height) * 1.15f;
                    var (pivot, cwStart, ccwStart) = image.FillOrigin switch
                    {
                        1 => (new SKPoint(dst.Left, dst.MidY), -90f, 90f),
                        2 => (new SKPoint(dst.MidX, dst.Top), 0f, 180f),
                        3 => (new SKPoint(dst.Right, dst.MidY), 90f, 270f),
                        _ => (new SKPoint(dst.MidX, dst.Bottom), -180f, 0f)
                    };
                    float startDeg = image.FillClockwise ? cwStart : ccwStart;
                    float sweepDeg = (image.FillClockwise ? 180f : -180f) * amount;
                    ClipRadialWedge(canvas, dst, pivot, radius, startDeg, sweepDeg);
                    break;
                }

                case 4: // Radial360 (0=Bottom, 1=Right, 2=Top, 3=Left)
                default:
                {
                    float radius = MathF.Sqrt(dst.Width * dst.Width + dst.Height * dst.Height) * 0.75f;
                    var pivot = new SKPoint(dst.MidX, dst.MidY);
                    float startDeg = image.FillOrigin switch
                    {
                        1 => 0f,
                        2 => -90f,
                        3 => 180f,
                        _ => 90f
                    };
                    float sweepDeg = (image.FillClockwise ? 360f : -360f) * amount;
                    ClipRadialWedge(canvas, dst, pivot, radius, startDeg, sweepDeg);
                    break;
                }
            }

            drawAction();
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static void ClipRadialWedge(SKCanvas canvas, SKRect dst, SKPoint pivot, float radius, float startDeg, float sweepDeg)
    {
        canvas.ClipRect(dst, SKClipOperation.Intersect, antialias: true);
        if (MathF.Abs(sweepDeg) >= 359.99f)
        {
            return;
        }

        using var path = new SKPath();
        var oval = new SKRect(pivot.X - radius, pivot.Y - radius, pivot.X + radius, pivot.Y + radius);
        path.MoveTo(pivot);
        path.ArcTo(oval, startDeg, sweepDeg, forceMoveTo: false);
        path.Close();
        canvas.ClipPath(path, SKClipOperation.Intersect, antialias: true);
    }

    private static void DrawRawImageNode(
        SKCanvas canvas,
        SKRect dstRect,
        UiPreviewRawImageData rawImage,
        float effectiveAlpha,
        UiPreviewResourceBank resources,
        Dictionary<SKBitmap, SKImage> imageCache)
    {
        if (dstRect.Width <= 0.01f || dstRect.Height <= 0.01f)
        {
            return;
        }

        var tint = ToSkColor(rawImage.Color, effectiveAlpha);
        if (tint.Alpha == 0)
        {
            return;
        }

        if (!resources.TryGetBitmap(rawImage.ResourceKey, out var bmp) || bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
        {
            using var solidPaint = new SKPaint { Color = tint, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRect(dstRect, solidPaint);
            return;
        }

        var skImg = GetOrCreateImage(bmp, imageCache);
        using var colorFilter = SKColorFilter.CreateBlendMode(tint, SKBlendMode.Modulate);

        var uv = rawImage.UvRect; // X=x, Y=y, Z=w, W=h (Unity bottom-left origin)
        float uvW = MathF.Abs(uv.Z) > 0.0001f ? uv.Z : 1f;
        float uvH = MathF.Abs(uv.W) > 0.0001f ? uv.W : 1f;

        bool simpleSubRect = uv.X >= -0.001f && uv.Y >= -0.001f &&
                             uv.X + uvW <= 1.001f && uv.Y + uvH <= 1.001f &&
                             uvW > 0f && uvH > 0f;

        if (simpleSubRect)
        {
            float sx0 = Math.Clamp(uv.X, 0f, 1f) * bmp.Width;
            float sx1 = Math.Clamp(uv.X + uvW, 0f, 1f) * bmp.Width;
            float sy0 = Math.Clamp(1f - (uv.Y + uvH), 0f, 1f) * bmp.Height;
            float sy1 = Math.Clamp(1f - uv.Y, 0f, 1f) * bmp.Height;

            using var paint = new SKPaint { IsAntialias = true, ColorFilter = colorFilter };
            canvas.DrawImage(skImg, new SKRect(sx0, sy0, sx1, sy1), dstRect, LinearSampling, paint);
        }
        else
        {
            // Wrapped / tiled UV rect via Repeat shader
            float scaleX = dstRect.Width / (uvW * bmp.Width);
            float scaleY = dstRect.Height / (uvH * bmp.Height);
            float offsetX = dstRect.Left - uv.X * bmp.Width * scaleX;
            float offsetY = dstRect.Top - (1f - (uv.Y + uvH)) * bmp.Height * scaleY;

            var localMat = SKMatrix.Concat(
                SKMatrix.CreateTranslation(offsetX, offsetY),
                SKMatrix.CreateScale(scaleX, scaleY));

            using var shader = skImg.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, LinearSampling, localMat);
            using var paint = new SKPaint { IsAntialias = true, Shader = shader, ColorFilter = colorFilter };
            canvas.DrawRect(dstRect, paint);
        }
    }

    private static SKRect FitPreserveAspect(SKRect bounds, float srcW, float srcH)
    {
        if (srcW <= 0f || srcH <= 0f || bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return bounds;
        }

        float spriteAspect = srcW / srcH;
        float rectAspect = bounds.Width / bounds.Height;
        if (rectAspect > spriteAspect)
        {
            float w = bounds.Height * spriteAspect;
            float dx = (bounds.Width - w) * 0.5f;
            return new SKRect(bounds.Left + dx, bounds.Top, bounds.Left + dx + w, bounds.Bottom);
        }
        else
        {
            float h = bounds.Width / spriteAspect;
            float dy = (bounds.Height - h) * 0.5f;
            return new SKRect(bounds.Left, bounds.Top + dy, bounds.Right, bounds.Top + dy + h);
        }
    }

    // -------------------------------------------------------------------------
    // Legacy Text & TextMeshProUGUI Rendering (Rich Text + SDF Atlas + Fallback)
    // -------------------------------------------------------------------------

    private readonly record struct RichSpan(
        string Text,
        SKColor? ColorOverride,
        float? AbsSize,
        float SizeMultiplier,
        bool Bold,
        bool Italic,
        bool Underline,
        bool Strikethrough,
        bool IsLineBreak);

    private readonly record struct LaidOutSegment(
        string Text,
        SKColor? ColorOverride,
        float FontSize,
        bool Bold,
        bool Italic,
        bool Underline,
        bool Strikethrough,
        float Width,
        bool UseTmpAtlas);

    private sealed class LaidOutLine
    {
        public List<LaidOutSegment> Segments { get; } = new();
        public float Width { get; set; }
        public float Height { get; set; }
        public float Ascent { get; set; }
    }

    private static void DrawLegacyTextNode(
        SKCanvas canvas,
        SKRect localRect,
        UiPreviewTextData textData,
        float effectiveAlpha,
        UiPreviewResourceBank resources)
    {
        if (string.IsNullOrEmpty(textData.Text) || effectiveAlpha <= 0.001f)
        {
            return;
        }

        bool baseBold = textData.FontStyle is 1 or 3;
        bool baseItalic = textData.FontStyle is 2 or 3;
        int hAlign = textData.Alignment % 3; // 0=Left, 1=Center, 2=Right
        int vAlign = textData.Alignment / 3; // 0=Top, 1=Middle, 2=Bottom
        bool wrap = textData.HorizontalOverflow == 0;
        bool clipOverflow = textData.VerticalOverflow == 0;

        resources.TryGetTypeface(textData.FontResourceKey, out var embeddedTypeface);
        var spans = ParseRichText(textData.Text, textData.RichText, baseBold, baseItalic, baseUnderline: false, baseStrike: false);

        float chosenSize = MathF.Max(1f, textData.FontSize);
        if (textData.BestFit && localRect.Width > 1f && localRect.Height > 1f)
        {
            chosenSize = SolveAutoFontSize(
                spans,
                minSize: MathF.Max(1f, textData.MinSize),
                maxSize: MathF.Max(textData.MinSize, textData.MaxSize),
                contentW: localRect.Width,
                contentH: localRect.Height,
                wrap: wrap,
                lineSpacingMult: MathF.Max(0.2f, textData.LineSpacing),
                extraLineSpacingPx: 0f,
                charSpacingPx: 0f,
                embeddedTypeface: embeddedTypeface,
                preferredFamily: textData.FontName,
                tmpFont: null);
        }

        var lines = LayoutRichTextLines(
            spans,
            baseFontSize: chosenSize,
            maxWidth: wrap ? localRect.Width : float.PositiveInfinity,
            lineSpacingMult: MathF.Max(0.2f, textData.LineSpacing),
            extraLineSpacingPx: 0f,
            charSpacingPx: 0f,
            embeddedTypeface: embeddedTypeface,
            preferredFamily: textData.FontName,
            tmpFont: null);

        if (lines.Count == 0)
        {
            return;
        }

        var baseColor = ToSkColor(textData.Color, effectiveAlpha);
        if (clipOverflow)
        {
            canvas.Save();
            canvas.ClipRect(localRect, SKClipOperation.Intersect, antialias: true);
        }

        try
        {
            DrawLaidOutLines(
                canvas,
                contentRect: localRect,
                lines: lines,
                baseColor: baseColor,
                effectiveAlpha: effectiveAlpha,
                hAlign: hAlign,
                vAlign: vAlign,
                charSpacingPx: 0f,
                embeddedTypeface: embeddedTypeface,
                preferredFamily: textData.FontName,
                tmpFont: null,
                tmpGradient: null,
                imageCache: null);
        }
        finally
        {
            if (clipOverflow)
            {
                canvas.Restore();
            }
        }
    }

    private static void DrawTmpTextNode(
        SKCanvas canvas,
        SKRect localRect,
        UiPreviewTmpTextData tmpData,
        float effectiveAlpha,
        UiPreviewResourceBank resources,
        Dictionary<SKBitmap, SKImage> imageCache)
    {
        if (string.IsNullOrEmpty(tmpData.Text) || effectiveAlpha <= 0.001f)
        {
            return;
        }

        var m = tmpData.Margin; // X=left, Y=top, Z=right, W=bottom
        var contentRect = new SKRect(
            localRect.Left + m.X,
            localRect.Top + m.Y,
            localRect.Right - m.Z,
            localRect.Bottom - m.W);
        if (contentRect.Right < contentRect.Left) contentRect.Right = contentRect.Left;
        if (contentRect.Bottom < contentRect.Top) contentRect.Bottom = contentRect.Top;

        bool baseBold = (tmpData.FontStyle & 1) != 0;
        bool baseItalic = (tmpData.FontStyle & 2) != 0;
        bool baseUnderline = (tmpData.FontStyle & 4) != 0;
        bool forceLower = (tmpData.FontStyle & 8) != 0;
        bool forceUpper = (tmpData.FontStyle & (16 | 32)) != 0;
        bool baseStrike = (tmpData.FontStyle & 64) != 0;

        string text = tmpData.Text;
        if (forceUpper) text = TransformNonTagText(text, toUpper: true, tmpData.RichText);
        else if (forceLower) text = TransformNonTagText(text, toUpper: false, tmpData.RichText);

        // Decode horizontal & vertical alignment from separate fields or legacy combined m_textAlignment
        int hBits = tmpData.HorizontalAlignment != 0 ? tmpData.HorizontalAlignment : (tmpData.TextAlignment & 0xFF);
        int vBits = tmpData.VerticalAlignment != 0 ? tmpData.VerticalAlignment : (tmpData.TextAlignment & 0xFF00);

        int hAlign = (hBits & (2 | 32)) != 0 ? 1 : ((hBits & 4) != 0 ? 2 : 0); // 0=Left, 1=Center, 2=Right
        int vAlign = (vBits & (512 | 2048 | 4096)) != 0 ? 1 : ((vBits & 1024) != 0 ? 2 : 0); // 0=Top, 1=Middle, 2=Bottom

        resources.TryGetTmpFont(tmpData.TmpFontResourceKey, out var tmpFont);
        SKTypeface? fallbackEmbedded = tmpFont?.FallbackTypeface;
        string preferredFamily = !string.IsNullOrWhiteSpace(tmpFont?.FamilyName) ? tmpFont!.FamilyName : tmpData.FontName;

        var spans = ParseRichText(text, tmpData.RichText, baseBold, baseItalic, baseUnderline, baseStrike);

        float chosenSize = MathF.Max(1f, tmpData.FontSize);
        if (tmpData.EnableAutoSizing && contentRect.Width > 1f && contentRect.Height > 1f)
        {
            chosenSize = SolveAutoFontSize(
                spans,
                minSize: MathF.Max(1f, tmpData.FontSizeMin),
                maxSize: MathF.Max(tmpData.FontSizeMin, tmpData.FontSizeMax),
                contentW: contentRect.Width,
                contentH: contentRect.Height,
                wrap: tmpData.WordWrapping,
                lineSpacingMult: 1f,
                extraLineSpacingPx: tmpData.LineSpacing * 0.01f * chosenSize,
                charSpacingPx: tmpData.CharacterSpacing * 0.01f * chosenSize,
                embeddedTypeface: fallbackEmbedded,
                preferredFamily: preferredFamily,
                tmpFont: tmpFont);
        }

        float extraLinePx = tmpData.LineSpacing * 0.01f * chosenSize;
        float charSpacingPx = tmpData.CharacterSpacing * 0.01f * chosenSize;

        var lines = LayoutRichTextLines(
            spans,
            baseFontSize: chosenSize,
            maxWidth: tmpData.WordWrapping ? contentRect.Width : float.PositiveInfinity,
            lineSpacingMult: 1f,
            extraLineSpacingPx: extraLinePx,
            charSpacingPx: charSpacingPx,
            embeddedTypeface: fallbackEmbedded,
            preferredFamily: preferredFamily,
            tmpFont: tmpFont);

        if (lines.Count == 0)
        {
            return;
        }

        var baseColor = ToSkColor(tmpData.Color, effectiveAlpha);
        TmpVertexGradient? gradient = tmpData.EnableVertexGradient
            ? new TmpVertexGradient(
                MultiplyColor(tmpData.TopLeft, tmpData.Color, effectiveAlpha),
                MultiplyColor(tmpData.TopRight, tmpData.Color, effectiveAlpha),
                MultiplyColor(tmpData.BottomLeft, tmpData.Color, effectiveAlpha),
                MultiplyColor(tmpData.BottomRight, tmpData.Color, effectiveAlpha))
            : null;

        DrawLaidOutLines(
            canvas,
            contentRect: contentRect,
            lines: lines,
            baseColor: baseColor,
            effectiveAlpha: effectiveAlpha,
            hAlign: hAlign,
            vAlign: vAlign,
            charSpacingPx: charSpacingPx,
            embeddedTypeface: fallbackEmbedded,
            preferredFamily: preferredFamily,
            tmpFont: tmpFont,
            tmpGradient: gradient,
            imageCache: imageCache);
    }

    private readonly record struct TmpVertexGradient(SKColor TopLeft, SKColor TopRight, SKColor BottomLeft, SKColor BottomRight);

    private static float SolveAutoFontSize(
        List<RichSpan> spans,
        float minSize,
        float maxSize,
        float contentW,
        float contentH,
        bool wrap,
        float lineSpacingMult,
        float extraLineSpacingPx,
        float charSpacingPx,
        SKTypeface? embeddedTypeface,
        string? preferredFamily,
        UiPreviewTmpFontCacheEntry? tmpFont)
    {
        float lo = minSize;
        float hi = MathF.Max(minSize, maxSize);
        float best = lo;

        for (int iter = 0; iter < 7; iter++)
        {
            float mid = (lo + hi) * 0.5f;
            var lines = LayoutRichTextLines(
                spans,
                baseFontSize: mid,
                maxWidth: wrap ? contentW : float.PositiveInfinity,
                lineSpacingMult: lineSpacingMult,
                extraLineSpacingPx: extraLineSpacingPx,
                charSpacingPx: charSpacingPx,
                embeddedTypeface: embeddedTypeface,
                preferredFamily: preferredFamily,
                tmpFont: tmpFont);

            float totalH = 0f;
            float maxLineW = 0f;
            for (int i = 0; i < lines.Count; i++)
            {
                totalH += lines[i].Height;
                if (lines[i].Width > maxLineW) maxLineW = lines[i].Width;
            }

            bool fits = totalH <= contentH + 0.5f && maxLineW <= contentW + 0.5f;
            if (fits)
            {
                best = mid;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return best;
    }

    private static List<LaidOutLine> LayoutRichTextLines(
        List<RichSpan> spans,
        float baseFontSize,
        float maxWidth,
        float lineSpacingMult,
        float extraLineSpacingPx,
        float charSpacingPx,
        SKTypeface? embeddedTypeface,
        string? preferredFamily,
        UiPreviewTmpFontCacheEntry? tmpFont)
    {
        var lines = new List<LaidOutLine>();
        var currentLine = new LaidOutLine();
        bool hasWrapLimit = float.IsFinite(maxWidth) && maxWidth > 1f;

        void FinalizeLine(float fallbackFontSize)
        {
            if (currentLine.Height <= 0.01f)
            {
                currentLine.Height = MathF.Max(1f, fallbackFontSize * 1.2f * lineSpacingMult + extraLineSpacingPx);
                currentLine.Ascent = fallbackFontSize * 0.85f;
            }
            lines.Add(currentLine);
            currentLine = new LaidOutLine();
        }

        void UpdateLineMetrics(float segSize, bool useTmpAtlas, SKTypeface tf)
        {
            float ascent;
            float lineH;
            if (useTmpAtlas && tmpFont != null && tmpFont.PointSize > 0f)
            {
                float s = segSize / tmpFont.PointSize;
                ascent = (tmpFont.AscentLine > 0f ? tmpFont.AscentLine : tmpFont.PointSize * 0.85f) * s;
                lineH = (tmpFont.LineHeight > 0f ? tmpFont.LineHeight : tmpFont.PointSize * 1.2f) * s;
            }
            else
            {
                using var f = new SKFont(tf, segSize) { Edging = SKFontEdging.Antialias, Subpixel = true };
                var metrics = f.Metrics;
                ascent = -metrics.Ascent > 0f ? -metrics.Ascent : segSize * 0.82f;
                lineH = f.Spacing > 0f ? f.Spacing : (ascent + MathF.Max(0f, metrics.Descent) + MathF.Max(0f, metrics.Leading));
                if (lineH <= 0.01f) lineH = segSize * 1.2f;
            }

            float finalH = MathF.Max(segSize * 0.6f, lineH * lineSpacingMult + extraLineSpacingPx);
            if (finalH > currentLine.Height) currentLine.Height = finalH;
            if (ascent > currentLine.Ascent) currentLine.Ascent = ascent;
        }

        for (int sIdx = 0; sIdx < spans.Count; sIdx++)
        {
            var span = spans[sIdx];
            if (span.IsLineBreak)
            {
                FinalizeLine(baseFontSize);
                continue;
            }

            if (string.IsNullOrEmpty(span.Text))
            {
                continue;
            }

            float spanSize = MathF.Max(1f, span.AbsSize ?? (baseFontSize * span.SizeMultiplier));
            bool canUseTmpAtlas = tmpFont is { HasRenderableAtlas: true } && CanRenderAllWithTmpAtlas(tmpFont, span.Text);
            var tf = ResolveTextTypeface(embeddedTypeface, preferredFamily, span.Bold, span.Italic);

            if (!hasWrapLimit)
            {
                float w = MeasureRunWidth(span.Text, spanSize, charSpacingPx, canUseTmpAtlas, tmpFont, tf);
                UpdateLineMetrics(spanSize, canUseTmpAtlas, tf);
                currentLine.Segments.Add(new LaidOutSegment(
                    span.Text, span.ColorOverride, spanSize, span.Bold, span.Italic, span.Underline, span.Strikethrough, w, canUseTmpAtlas));
                currentLine.Width += w;
                continue;
            }

            // Tokenize into words + trailing spaces (and split CJK characters individually for clean wrapping)
            var tokens = TokenizeForWrapping(span.Text);
            for (int t = 0; t < tokens.Count; t++)
            {
                string tok = tokens[t];
                float tokW = MeasureRunWidth(tok, spanSize, charSpacingPx, canUseTmpAtlas, tmpFont, tf);

                if (currentLine.Segments.Count > 0 && currentLine.Width + tokW > maxWidth + 0.5f)
                {
                    if (string.IsNullOrWhiteSpace(tok))
                    {
                        continue; // swallow trailing space at wrap boundary
                    }
                    FinalizeLine(spanSize);
                }

                // If a single word is wider than maxWidth, break it by characters so it fits cleanly
                if (tokW > maxWidth + 0.5f && tok.Length > 1 && currentLine.Segments.Count == 0)
                {
                    int pos = 0;
                    while (pos < tok.Length)
                    {
                        int len = 1;
                        float chunkW = MeasureRunWidth(tok.Substring(pos, 1), spanSize, charSpacingPx, canUseTmpAtlas, tmpFont, tf);
                        while (pos + len < tok.Length)
                        {
                            string candidate = tok.Substring(pos, len + 1);
                            float cw = MeasureRunWidth(candidate, spanSize, charSpacingPx, canUseTmpAtlas, tmpFont, tf);
                            if (cw > maxWidth + 0.5f) break;
                            chunkW = cw;
                            len++;
                        }

                        string piece = tok.Substring(pos, len);
                        UpdateLineMetrics(spanSize, canUseTmpAtlas, tf);
                        currentLine.Segments.Add(new LaidOutSegment(
                            piece, span.ColorOverride, spanSize, span.Bold, span.Italic, span.Underline, span.Strikethrough, chunkW, canUseTmpAtlas));
                        currentLine.Width += chunkW;
                        pos += len;

                        if (pos < tok.Length)
                        {
                            FinalizeLine(spanSize);
                        }
                    }
                }
                else
                {
                    UpdateLineMetrics(spanSize, canUseTmpAtlas, tf);
                    currentLine.Segments.Add(new LaidOutSegment(
                        tok, span.ColorOverride, spanSize, span.Bold, span.Italic, span.Underline, span.Strikethrough, tokW, canUseTmpAtlas));
                    currentLine.Width += tokW;
                }
            }
        }

        if (currentLine.Segments.Count > 0 || lines.Count == 0)
        {
            FinalizeLine(baseFontSize);
        }

        return lines;
    }

    private static void DrawLaidOutLines(
        SKCanvas canvas,
        SKRect contentRect,
        List<LaidOutLine> lines,
        SKColor baseColor,
        float effectiveAlpha,
        int hAlign,
        int vAlign,
        float charSpacingPx,
        SKTypeface? embeddedTypeface,
        string? preferredFamily,
        UiPreviewTmpFontCacheEntry? tmpFont,
        TmpVertexGradient? tmpGradient,
        Dictionary<SKBitmap, SKImage>? imageCache)
    {
        float totalHeight = 0f;
        for (int i = 0; i < lines.Count; i++)
        {
            totalHeight += lines[i].Height;
        }

        float curY = vAlign switch
        {
            1 => contentRect.Top + (contentRect.Height - totalHeight) * 0.5f,
            2 => contentRect.Bottom - totalHeight,
            _ => contentRect.Top
        };

        SKShader? gradientShader = null;
        if (tmpGradient.HasValue)
        {
            var g = tmpGradient.Value;
            var topAvg = LerpColor(g.TopLeft, g.TopRight, 0.5f);
            var botAvg = LerpColor(g.BottomLeft, g.BottomRight, 0.5f);
            gradientShader = SKShader.CreateLinearGradient(
                new SKPoint(contentRect.MidX, contentRect.Top),
                new SKPoint(contentRect.MidX, MathF.Max(contentRect.Top + 1f, contentRect.Bottom)),
                new[] { topAvg, botAvg },
                SKShaderTileMode.Clamp);
        }

        try
        {
            for (int l = 0; l < lines.Count; l++)
            {
                var line = lines[l];
                float penX = hAlign switch
                {
                    1 => contentRect.Left + (contentRect.Width - line.Width) * 0.5f,
                    2 => contentRect.Right - line.Width,
                    _ => contentRect.Left
                };
                float baselineY = curY + line.Ascent;

                for (int s = 0; s < line.Segments.Count; s++)
                {
                    var seg = line.Segments[s];
                    SKColor segColor = seg.ColorOverride.HasValue
                        ? ScaleAlpha(seg.ColorOverride.Value, effectiveAlpha)
                        : baseColor;
                    bool useGradient = tmpGradient.HasValue && !seg.ColorOverride.HasValue;

                    if (seg.UseTmpAtlas && tmpFont?.AlphaAtlasBitmap != null && imageCache != null)
                    {
                        DrawTmpAtlasRun(
                            canvas,
                            tmpFont,
                            seg.Text,
                            penX,
                            baselineY,
                            seg.FontSize,
                            charSpacingPx,
                            segColor,
                            useGradient ? tmpGradient : null,
                            contentRect,
                            imageCache);
                    }
                    else
                    {
                        var tf = ResolveTextTypeface(embeddedTypeface, preferredFamily, seg.Bold, seg.Italic);
                        using var font = new SKFont(tf, seg.FontSize)
                        {
                            Edging = SKFontEdging.Antialias,
                            Subpixel = true
                        };
                        using var paint = new SKPaint
                        {
                            IsAntialias = true,
                            Color = segColor,
                            Shader = useGradient ? gradientShader : null
                        };

                        if (MathF.Abs(charSpacingPx) < 0.05f)
                        {
                            canvas.DrawText(seg.Text, penX, baselineY, SKTextAlign.Left, font, paint);
                        }
                        else
                        {
                            float cx = penX;
                            for (int ci = 0; ci < seg.Text.Length; ci++)
                            {
                                string ch = seg.Text.Substring(ci, 1);
                                canvas.DrawText(ch, cx, baselineY, SKTextAlign.Left, font, paint);
                                cx += font.MeasureText(ch, paint) + charSpacingPx;
                            }
                        }
                    }

                    if (seg.Underline || seg.Strikethrough)
                    {
                        using var decoPaint = new SKPaint
                        {
                            Color = segColor,
                            StrokeWidth = MathF.Max(1f, seg.FontSize * 0.06f),
                            IsAntialias = true
                        };
                        if (seg.Underline)
                        {
                            float uy = baselineY + seg.FontSize * 0.14f;
                            canvas.DrawLine(penX, uy, penX + seg.Width, uy, decoPaint);
                        }
                        if (seg.Strikethrough)
                        {
                            float sy = baselineY - seg.FontSize * 0.30f;
                            canvas.DrawLine(penX, sy, penX + seg.Width, sy, decoPaint);
                        }
                    }

                    penX += seg.Width;
                }

                curY += line.Height;
            }
        }
        finally
        {
            gradientShader?.Dispose();
        }
    }

    private static void DrawTmpAtlasRun(
        SKCanvas canvas,
        UiPreviewTmpFontCacheEntry tmpFont,
        string text,
        float startX,
        float baselineY,
        float fontSize,
        float charSpacingPx,
        SKColor color,
        TmpVertexGradient? gradient,
        SKRect contentRect,
        Dictionary<SKBitmap, SKImage> imageCache)
    {
        var atlasBmp = tmpFont.AlphaAtlasBitmap;
        if (atlasBmp == null || tmpFont.PointSize <= 0f)
        {
            return;
        }

        var atlasImg = GetOrCreateImage(atlasBmp, imageCache);
        float baseScale = fontSize / tmpFont.PointSize;
        int atlasW = atlasBmp.Width;
        int atlasH = atlasBmp.Height;
        float bleed = MathF.Min(tmpFont.AtlasPadding, 1.5f);

        SKColorFilter? solidFilter = gradient.HasValue ? null : SKColorFilter.CreateBlendMode(color, SKBlendMode.Modulate);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ColorFilter = solidFilter
        };

        try
        {
            float penX = startX;
            for (int i = 0; i < text.Length; i++)
            {
                uint codePoint = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    codePoint = (uint)char.ConvertToUtf32(text[i], text[i + 1]);
                    i++;
                }

                if (!tmpFont.GlyphsByUnicode.TryGetValue(codePoint, out var g))
                {
                    penX += fontSize * 0.30f + charSpacingPx;
                    continue;
                }

                float s = baseScale * (g.Scale > 0f ? g.Scale : 1f);
                if (g.AtlasWidth > 0.01f && g.AtlasHeight > 0.01f && g.Width > 0.01f && g.Height > 0.01f)
                {
                    // Convert Unity bottom-left atlas coords to Skia top-down coords
                    float rawSrcL = g.AtlasX;
                    float rawSrcR = g.AtlasX + g.AtlasWidth;
                    float rawSrcT = atlasH - g.AtlasY - g.AtlasHeight;
                    float rawSrcB = atlasH - g.AtlasY;

                    float srcL = MathF.Max(0f, rawSrcL - bleed);
                    float srcR = MathF.Min(atlasW, rawSrcR + bleed);
                    float srcT = MathF.Max(0f, rawSrcT - bleed);
                    float srcB = MathF.Min(atlasH, rawSrcB + bleed);

                    float padL = rawSrcL - srcL;
                    float padR = srcR - rawSrcR;
                    float padT = rawSrcT - srcT;
                    float padB = srcB - rawSrcB;

                    float dstL = penX + (g.HorizontalBearingX - padL) * s;
                    float dstT = baselineY - (g.HorizontalBearingY + padT) * s;
                    float dstW = (g.Width + padL + padR) * s;
                    float dstH = (g.Height + padT + padB) * s;

                    var srcRect = new SKRect(srcL, srcT, srcR, srcB);
                    var dstRect = SKRect.Create(dstL, dstT, dstW, dstH);

                    if (gradient.HasValue)
                    {
                        float u = contentRect.Width > 0.01f ? Math.Clamp((dstRect.MidX - contentRect.Left) / contentRect.Width, 0f, 1f) : 0.5f;
                        float v = contentRect.Height > 0.01f ? Math.Clamp((dstRect.MidY - contentRect.Top) / contentRect.Height, 0f, 1f) : 0.5f;
                        var gCol = SampleVertexGradient(gradient.Value, u, v);
                        using var glyphFilter = SKColorFilter.CreateBlendMode(gCol, SKBlendMode.Modulate);
                        paint.ColorFilter = glyphFilter;
                        canvas.DrawImage(atlasImg, srcRect, dstRect, LinearSampling, paint);
                        paint.ColorFilter = null;
                    }
                    else
                    {
                        canvas.DrawImage(atlasImg, srcRect, dstRect, LinearSampling, paint);
                    }
                }

                penX += g.HorizontalAdvance * s + charSpacingPx;
            }
        }
        finally
        {
            solidFilter?.Dispose();
        }
    }

    private static bool CanRenderAllWithTmpAtlas(UiPreviewTmpFontCacheEntry tmpFont, string text)
    {
        if (!tmpFont.HasRenderableAtlas)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n' || ch == '\t') continue;

            uint cp = ch;
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = (uint)char.ConvertToUtf32(ch, text[i + 1]);
                i++;
            }

            if (cp == ' ')
            {
                continue; // space is handled cleanly even if absent from glyph table
            }

            if (!tmpFont.GlyphsByUnicode.TryGetValue(cp, out var glyph) || glyph.AtlasIndex != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static float MeasureRunWidth(
        string text,
        float fontSize,
        float charSpacingPx,
        bool useTmpAtlas,
        UiPreviewTmpFontCacheEntry? tmpFont,
        SKTypeface typeface)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        if (useTmpAtlas && tmpFont != null && tmpFont.PointSize > 0f)
        {
            float baseScale = fontSize / tmpFont.PointSize;
            float width = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                uint cp = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    cp = (uint)char.ConvertToUtf32(text[i], text[i + 1]);
                    i++;
                }

                if (tmpFont.GlyphsByUnicode.TryGetValue(cp, out var g))
                {
                    float s = baseScale * (g.Scale > 0f ? g.Scale : 1f);
                    width += g.HorizontalAdvance * s + charSpacingPx;
                }
                else
                {
                    width += fontSize * 0.30f + charSpacingPx;
                }
            }
            return width;
        }

        using var font = new SKFont(typeface, fontSize) { Edging = SKFontEdging.Antialias, Subpixel = true };
        float measured = font.MeasureText(text, null);
        if (MathF.Abs(charSpacingPx) > 0.05f)
        {
            measured += charSpacingPx * Math.Max(0, text.Length - 1);
        }
        return measured;
    }

    private static List<string> TokenizeForWrapping(string text)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (IsCjkChar(c))
            {
                tokens.Add(text.Substring(i, 1));
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                int start = i;
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                tokens.Add(text.Substring(start, i - start));
                continue;
            }

            int wordStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsCjkChar(text[i])) i++;
            // Attach a single trailing space to keep punctuation/word grouping clean
            if (i < text.Length && text[i] == ' ')
            {
                i++;
            }
            tokens.Add(text.Substring(wordStart, i - wordStart));
        }
        return tokens;
    }

    private static bool IsCjkChar(char c)
    {
        return (c >= 0x4E00 && c <= 0x9FFF)
            || (c >= 0x3040 && c <= 0x30FF)
            || (c >= 0xAC00 && c <= 0xD7AF)
            || (c >= 0x3400 && c <= 0x4DBF)
            || (c >= 0xFF00 && c <= 0xFFEF);
    }

    // -------------------------------------------------------------------------
    // Rich Text Parser (uGUI & TextMeshPro tags)
    // -------------------------------------------------------------------------

    private static List<RichSpan> ParseRichText(
        string text,
        bool richText,
        bool baseBold,
        bool baseItalic,
        bool baseUnderline,
        bool baseStrike)
    {
        var result = new List<RichSpan>();
        if (string.IsNullOrEmpty(text))
        {
            return result;
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        var colorStack = new Stack<SKColor>();
        var absSizeStack = new Stack<float?>();
        var multSizeStack = new Stack<float>();
        int boldDepth = baseBold ? 1 : 0;
        int italicDepth = baseItalic ? 1 : 0;
        int underlineDepth = baseUnderline ? 1 : 0;
        int strikeDepth = baseStrike ? 1 : 0;
        bool noParse = false;

        var buf = new StringBuilder();

        void FlushBuffer()
        {
            if (buf.Length == 0) return;
            result.Add(new RichSpan(
                Text: buf.ToString(),
                ColorOverride: colorStack.Count > 0 ? colorStack.Peek() : null,
                AbsSize: absSizeStack.Count > 0 ? absSizeStack.Peek() : null,
                SizeMultiplier: multSizeStack.Count > 0 ? multSizeStack.Peek() : 1f,
                Bold: boldDepth > 0,
                Italic: italicDepth > 0,
                Underline: underlineDepth > 0,
                Strikethrough: strikeDepth > 0,
                IsLineBreak: false));
            buf.Clear();
        }

        int i = 0;
        while (i < normalized.Length)
        {
            char ch = normalized[i];
            if (ch == '\n')
            {
                FlushBuffer();
                result.Add(new RichSpan(string.Empty, null, null, 1f, false, false, false, false, IsLineBreak: true));
                i++;
                continue;
            }

            if (richText && ch == '<')
            {
                int closeIdx = normalized.IndexOf('>', i + 1);
                if (closeIdx > i + 1 && closeIdx - i <= 64)
                {
                    string tagBody = normalized.Substring(i + 1, closeIdx - i - 1).Trim();

                    if (noParse)
                    {
                        if (tagBody.Equals("/noparse", StringComparison.OrdinalIgnoreCase))
                        {
                            noParse = false;
                            i = closeIdx + 1;
                            continue;
                        }
                        buf.Append(ch);
                        i++;
                        continue;
                    }

                    // Snapshot current style before TryHandleRichTag mutates stacks so pending text keeps its style!
                    SKColor? prevColor = colorStack.Count > 0 ? colorStack.Peek() : null;
                    float? prevAbsSize = absSizeStack.Count > 0 ? absSizeStack.Peek() : null;
                    float prevMultSize = multSizeStack.Count > 0 ? multSizeStack.Peek() : 1f;
                    bool prevBold = boldDepth > 0;
                    bool prevItalic = italicDepth > 0;
                    bool prevUnderline = underlineDepth > 0;
                    bool prevStrike = strikeDepth > 0;

                    if (TryHandleRichTag(
                        tagBody,
                        colorStack,
                        absSizeStack,
                        multSizeStack,
                        ref boldDepth,
                        ref italicDepth,
                        ref underlineDepth,
                        ref strikeDepth,
                        ref noParse,
                        out bool emitLineBreak))
                    {
                        if (buf.Length > 0)
                        {
                            result.Add(new RichSpan(
                                Text: buf.ToString(),
                                ColorOverride: prevColor,
                                AbsSize: prevAbsSize,
                                SizeMultiplier: prevMultSize,
                                Bold: prevBold,
                                Italic: prevItalic,
                                Underline: prevUnderline,
                                Strikethrough: prevStrike,
                                IsLineBreak: false));
                            buf.Clear();
                        }
                        if (emitLineBreak)
                        {
                            result.Add(new RichSpan(string.Empty, null, null, 1f, false, false, false, false, IsLineBreak: true));
                        }
                        i = closeIdx + 1;
                        continue;
                    }
                }
            }

            buf.Append(ch);
            i++;
        }

        FlushBuffer();
        return result;
    }

    private static bool TryHandleRichTag(
        string tagBody,
        Stack<SKColor> colorStack,
        Stack<float?> absSizeStack,
        Stack<float> multSizeStack,
        ref int boldDepth,
        ref int italicDepth,
        ref int underlineDepth,
        ref int strikeDepth,
        ref bool noParse,
        out bool emitLineBreak)
    {
        emitLineBreak = false;
        if (string.IsNullOrWhiteSpace(tagBody))
        {
            return false;
        }

        // Shorthand TMP hex color tag: <#RRGGBB> or <#RRGGBBAA>
        if (tagBody[0] == '#')
        {
            if (TryParseRichColor(tagBody, out var shorthandColor))
            {
                colorStack.Push(shorthandColor);
                return true;
            }
            return false;
        }

        bool isClosing = tagBody[0] == '/';
        string clean = isClosing ? tagBody.Substring(1).Trim() : tagBody;
        if (clean.EndsWith('/')) clean = clean.TrimEnd('/').Trim();

        int eqIdx = clean.IndexOf('=');
        string tagName = eqIdx >= 0 ? clean.Substring(0, eqIdx).Trim() : clean;
        string tagArg = eqIdx >= 0 ? clean.Substring(eqIdx + 1).Trim().Trim('"', '\'') : string.Empty;

        if (tagName.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            emitLineBreak = true;
            return true;
        }

        if (tagName.Equals("noparse", StringComparison.OrdinalIgnoreCase))
        {
            noParse = !isClosing;
            return true;
        }

        if (tagName.Equals("b", StringComparison.OrdinalIgnoreCase))
        {
            boldDepth = isClosing ? Math.Max(0, boldDepth - 1) : boldDepth + 1;
            return true;
        }

        if (tagName.Equals("i", StringComparison.OrdinalIgnoreCase))
        {
            italicDepth = isClosing ? Math.Max(0, italicDepth - 1) : italicDepth + 1;
            return true;
        }

        if (tagName.Equals("u", StringComparison.OrdinalIgnoreCase))
        {
            underlineDepth = isClosing ? Math.Max(0, underlineDepth - 1) : underlineDepth + 1;
            return true;
        }

        if (tagName.Equals("s", StringComparison.OrdinalIgnoreCase))
        {
            strikeDepth = isClosing ? Math.Max(0, strikeDepth - 1) : strikeDepth + 1;
            return true;
        }

        if (tagName.Equals("color", StringComparison.OrdinalIgnoreCase))
        {
            if (isClosing)
            {
                if (colorStack.Count > 0) colorStack.Pop();
                return true;
            }
            if (TryParseRichColor(tagArg, out var parsedColor))
            {
                colorStack.Push(parsedColor);
                return true;
            }
            return false;
        }

        if (tagName.Equals("size", StringComparison.OrdinalIgnoreCase))
        {
            if (isClosing)
            {
                if (absSizeStack.Count > 0) absSizeStack.Pop();
                if (multSizeStack.Count > 0) multSizeStack.Pop();
                return true;
            }
            if (!string.IsNullOrEmpty(tagArg))
            {
                if (tagArg.EndsWith('%') &&
                    float.TryParse(tagArg.AsSpan(0, tagArg.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float pct) &&
                    pct > 0f)
                {
                    absSizeStack.Push(null);
                    multSizeStack.Push(Math.Clamp(pct / 100f, 0.1f, 8f));
                    return true;
                }
                string numericPart = tagArg.EndsWith("px", StringComparison.OrdinalIgnoreCase)
                    ? tagArg.Substring(0, tagArg.Length - 2)
                    : tagArg;
                if (float.TryParse(numericPart, NumberStyles.Float, CultureInfo.InvariantCulture, out float px) && px > 0f)
                {
                    absSizeStack.Push(Math.Clamp(px, 1f, 512f));
                    multSizeStack.Push(1f);
                    return true;
                }
            }
            return false;
        }

        // Strip known TMP-specific layout/style tags cleanly without leaking literal "<sprite=0>" text
        if (KnownStrippedTmpTags.Contains(tagName))
        {
            return true;
        }

        return false;
    }

    private static bool TryParseRichColor(string arg, out SKColor color)
    {
        color = SKColors.White;
        if (string.IsNullOrWhiteSpace(arg))
        {
            return false;
        }

        if (NamedRichTextColors.TryGetValue(arg, out var named))
        {
            color = named;
            return true;
        }

        if (arg[0] == '#')
        {
            string hex = arg.Substring(1);
            if (hex.Length == 3 &&
                int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb3))
            {
                byte r = (byte)(((rgb3 >> 8) & 0xF) * 17);
                byte g = (byte)(((rgb3 >> 4) & 0xF) * 17);
                byte b = (byte)((rgb3 & 0xF) * 17);
                color = new SKColor(r, g, b, 255);
                return true;
            }
            if (hex.Length == 4 &&
                int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgba4))
            {
                byte r = (byte)(((rgba4 >> 12) & 0xF) * 17);
                byte g = (byte)(((rgba4 >> 8) & 0xF) * 17);
                byte b = (byte)(((rgba4 >> 4) & 0xF) * 17);
                byte a = (byte)((rgba4 & 0xF) * 17);
                color = new SKColor(r, g, b, a);
                return true;
            }
            if (hex.Length == 6 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb6))
            {
                color = new SKColor((byte)((rgb6 >> 16) & 0xFF), (byte)((rgb6 >> 8) & 0xFF), (byte)(rgb6 & 0xFF), 255);
                return true;
            }
            if (hex.Length == 8 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba8))
            {
                color = new SKColor((byte)((rgba8 >> 24) & 0xFF), (byte)((rgba8 >> 16) & 0xFF), (byte)((rgba8 >> 8) & 0xFF), (byte)(rgba8 & 0xFF));
                return true;
            }
        }

        return false;
    }

    private static string TransformNonTagText(string text, bool toUpper, bool richText)
    {
        if (!richText || text.IndexOf('<') < 0)
        {
            return toUpper ? text.ToUpperInvariant() : text.ToLowerInvariant();
        }

        var sb = new StringBuilder(text.Length);
        bool inTag = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '<') inTag = true;
            sb.Append(inTag ? c : (toUpper ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c)));
            if (c == '>') inTag = false;
        }
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Bounds Wireframe, Selection Highlight & Anchor Gizmos
    // -------------------------------------------------------------------------

    private static void DrawBoundsOverlay(
        SKCanvas canvas,
        UiLayoutResult layout,
        SKMatrix canvasToViewport,
        long selectedPathId)
    {
        using var wirePaint = new SKPaint
        {
            Color = new SKColor(0x4F, 0xC3, 0xF7, 0x90),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            IsAntialias = true
        };

        for (int i = 0; i < layout.ComputedRects.Count; i++)
        {
            var rect = layout.ComputedRects[i];
            if (!rect.IsVisible || rect.Node.GameObjectPathId == selectedPathId) continue;
            if (rect.LocalRect.Width <= 0.01f && rect.LocalRect.Height <= 0.01f) continue;

            var m = SKMatrix.Concat(canvasToViewport, rect.WorldMatrix);
            DrawTransformedQuad(canvas, m, rect.LocalRect, wirePaint);
        }
    }

    private static void DrawSelectionOverlay(
        SKCanvas canvas,
        UiPreviewComputedRect selected,
        SKMatrix canvasToViewport,
        bool showAnchors)
    {
        var worldToViewport = SKMatrix.Concat(canvasToViewport, selected.WorldMatrix);

        // 1. Selected RectTransform bright amber/gold border + corner handles
        using var shadowPaint = new SKPaint
        {
            Color = new SKColor(0x00, 0x00, 0x00, 0xB0),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 4f,
            IsAntialias = true
        };
        using var selPaint = new SKPaint
        {
            Color = new SKColor(0xFF, 0xB8, 0x33, 0xFF),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f,
            IsAntialias = true
        };

        DrawTransformedQuad(canvas, worldToViewport, selected.LocalRect, shadowPaint);
        DrawTransformedQuad(canvas, worldToViewport, selected.LocalRect, selPaint);

        // Corner handle squares
        var corners = GetTransformedCorners(worldToViewport, selected.LocalRect);
        using var handleFill = new SKPaint { Color = new SKColor(0xFF, 0xB8, 0x33, 0xFF), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var handleStroke = new SKPaint { Color = new SKColor(0x18, 0x1B, 0x22, 0xFF), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        for (int i = 0; i < 4; i++)
        {
            var hr = SKRect.Create(corners[i].X - 3.5f, corners[i].Y - 3.5f, 7f, 7f);
            canvas.DrawRect(hr, handleFill);
            canvas.DrawRect(hr, handleStroke);
        }

        if (!showAnchors)
        {
            return;
        }

        // 2. Anchor triangles + dashed anchor rect in parent space
        if (selected.AnchorLocalInParent.HasValue)
        {
            var parentToViewport = SKMatrix.Concat(canvasToViewport, selected.ParentWorldMatrix);
            var aRect = selected.AnchorLocalInParent.Value;

            var tl = parentToViewport.MapPoint(aRect.Left, aRect.Top);
            var tr = parentToViewport.MapPoint(aRect.Right, aRect.Top);
            var br = parentToViewport.MapPoint(aRect.Right, aRect.Bottom);
            var bl = parentToViewport.MapPoint(aRect.Left, aRect.Bottom);

            bool isStretched = (aRect.Width > 1f || aRect.Height > 1f);
            if (isStretched)
            {
                using var dashEffect = SKPathEffect.CreateDash(new[] { 4f, 4f }, 0f);
                using var anchorLinePaint = new SKPaint
                {
                    Color = new SKColor(0xFF, 0xD5, 0x4F, 0xC8),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1f,
                    IsAntialias = true,
                    PathEffect = dashEffect
                };
                using var dashPath = new SKPath();
                dashPath.MoveTo(tl);
                dashPath.LineTo(tr);
                dashPath.LineTo(br);
                dashPath.LineTo(bl);
                dashPath.Close();
                canvas.DrawPath(dashPath, anchorLinePaint);
            }

            // 4 yellow Unity-style anchor triangles pointing inward at anchor corners
            using var triFill = new SKPaint { Color = new SKColor(0xFF, 0xD5, 0x4F, 0xF0), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var triStroke = new SKPaint { Color = new SKColor(0x18, 0x1B, 0x22, 0xE0), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };

            const float sz = 7f;
            DrawAnchorTriangle(canvas, tl, -sz, -sz, triFill, triStroke);
            DrawAnchorTriangle(canvas, tr, +sz, -sz, triFill, triStroke);
            DrawAnchorTriangle(canvas, br, +sz, +sz, triFill, triStroke);
            DrawAnchorTriangle(canvas, bl, -sz, +sz, triFill, triStroke);
        }

        // 3. Pivot crosshair at selected node's world origin (0, 0 in local space)
        var pivotPt = worldToViewport.MapPoint(0f, 0f);
        using var pivotShadow = new SKPaint { Color = new SKColor(0x00, 0x00, 0x00, 0xC0), Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true };
        using var pivotPaint = new SKPaint { Color = new SKColor(0x29, 0xB6, 0xF6, 0xFF), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        const float arm = 7f;
        canvas.DrawLine(pivotPt.X - arm, pivotPt.Y, pivotPt.X + arm, pivotPt.Y, pivotShadow);
        canvas.DrawLine(pivotPt.X, pivotPt.Y - arm, pivotPt.X, pivotPt.Y + arm, pivotShadow);
        canvas.DrawCircle(pivotPt.X, pivotPt.Y, 4f, pivotShadow);
        canvas.DrawLine(pivotPt.X - arm, pivotPt.Y, pivotPt.X + arm, pivotPt.Y, pivotPaint);
        canvas.DrawLine(pivotPt.X, pivotPt.Y - arm, pivotPt.X, pivotPt.Y + arm, pivotPaint);
        canvas.DrawCircle(pivotPt.X, pivotPt.Y, 4f, pivotPaint);
    }

    private static void DrawAnchorTriangle(SKCanvas canvas, SKPoint tip, float dx, float dy, SKPaint fill, SKPaint stroke)
    {
        using var path = new SKPath();
        path.MoveTo(tip);
        path.LineTo(tip.X + dx, tip.Y + dy * 0.35f);
        path.LineTo(tip.X + dx * 0.35f, tip.Y + dy);
        path.Close();
        canvas.DrawPath(path, fill);
        canvas.DrawPath(path, stroke);
    }

    private static void DrawTransformedQuad(SKCanvas canvas, SKMatrix matrix, SKRect localRect, SKPaint paint)
    {
        var pts = GetTransformedCorners(matrix, localRect);
        using var path = new SKPath();
        path.MoveTo(pts[0]);
        path.LineTo(pts[1]);
        path.LineTo(pts[2]);
        path.LineTo(pts[3]);
        path.Close();
        canvas.DrawPath(path, paint);
    }

    private static SKPoint[] GetTransformedCorners(SKMatrix matrix, SKRect rect)
    {
        return new[]
        {
            matrix.MapPoint(rect.Left, rect.Top),
            matrix.MapPoint(rect.Right, rect.Top),
            matrix.MapPoint(rect.Right, rect.Bottom),
            matrix.MapPoint(rect.Left, rect.Bottom)
        };
    }

    // -------------------------------------------------------------------------
    // Utility Helpers (Typefaces, Images, Colors, Bounds)
    // -------------------------------------------------------------------------

    private static SKRect ComputeTransformedBounds(SKMatrix matrix, SKRect localRect)
    {
        var p0 = matrix.MapPoint(localRect.Left, localRect.Top);
        var p1 = matrix.MapPoint(localRect.Right, localRect.Top);
        var p2 = matrix.MapPoint(localRect.Right, localRect.Bottom);
        var p3 = matrix.MapPoint(localRect.Left, localRect.Bottom);

        float minX = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
        float maxX = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
        float minY = MathF.Min(MathF.Min(p0.Y, p1.Y), MathF.Min(p2.Y, p3.Y));
        float maxY = MathF.Max(MathF.Max(p0.Y, p1.Y), MathF.Max(p2.Y, p3.Y));
        return new SKRect(minX, minY, maxX, maxY);
    }

    private static SKImage GetOrCreateImage(SKBitmap bitmap, Dictionary<SKBitmap, SKImage> cache)
    {
        if (!cache.TryGetValue(bitmap, out var img))
        {
            img = SKImage.FromBitmap(bitmap);
            cache[bitmap] = img;
        }
        return img;
    }

    private static SKTypeface ResolveTextTypeface(SKTypeface? embedded, string? preferredFamily, bool bold, bool italic)
    {
        if (embedded != null)
        {
            return embedded;
        }
        return ResolveSystemTypeface(preferredFamily, bold, italic);
    }

    private static SKTypeface ResolveSystemTypeface(string? preferredFamily, bool bold, bool italic)
    {
        string styleKey = (bold ? "B" : "") + (italic ? "I" : "");
        string cacheKey = $"{preferredFamily ?? string.Empty}|{styleKey}";

        var cached = SystemTypefaceCache.GetOrAdd(cacheKey, _ =>
        {
            var style = (bold, italic) switch
            {
                (true, true) => SKFontStyle.BoldItalic,
                (true, false) => SKFontStyle.Bold,
                (false, true) => SKFontStyle.Italic,
                _ => SKFontStyle.Normal
            };

            var fm = SKFontManager.Default;
            if (!string.IsNullOrWhiteSpace(preferredFamily))
            {
                var exact = fm.MatchFamily(preferredFamily.Trim(), style);
                if (exact != null) return exact;
            }

            string[] fallbacks =
            {
                "Segoe UI",
                "Noto Sans",
                "Noto Sans CJK JP",
                "Arial",
                "DejaVu Sans",
                "Liberation Sans",
                "Helvetica",
                "sans-serif"
            };

            for (int i = 0; i < fallbacks.Length; i++)
            {
                var matched = fm.MatchFamily(fallbacks[i], style);
                if (matched != null) return matched;
            }

            return SKTypeface.Default;
        });

        return cached ?? SKTypeface.Default;
    }

    private static SKColor ToSkColor(Color c, float alphaMultiplier)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(c.A * alphaMultiplier * 255f), 0, 255);
        return new SKColor(r, g, b, a);
    }

    private static SKColor MultiplyColor(Color a, Color b, float alphaMultiplier)
    {
        return new SKColor(
            (byte)Math.Clamp((int)MathF.Round(a.R * b.R * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a.G * b.G * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a.B * b.B * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a.A * b.A * alphaMultiplier * 255f), 0, 255));
    }

    private static SKColor ScaleAlpha(SKColor c, float alphaMultiplier)
    {
        byte a = (byte)Math.Clamp((int)MathF.Round(c.Alpha * alphaMultiplier), 0, 255);
        return new SKColor(c.Red, c.Green, c.Blue, a);
    }

    private static SKColor LerpColor(SKColor a, SKColor b, float t)
    {
        float u = Math.Clamp(t, 0f, 1f);
        return new SKColor(
            (byte)MathF.Round(a.Red + (b.Red - a.Red) * u),
            (byte)MathF.Round(a.Green + (b.Green - a.Green) * u),
            (byte)MathF.Round(a.Blue + (b.Blue - a.Blue) * u),
            (byte)MathF.Round(a.Alpha + (b.Alpha - a.Alpha) * u));
    }

    private static SKColor SampleVertexGradient(TmpVertexGradient g, float u, float v)
    {
        var top = LerpColor(g.TopLeft, g.TopRight, u);
        var bot = LerpColor(g.BottomLeft, g.BottomRight, u);
        return LerpColor(top, bot, v);
    }
}
