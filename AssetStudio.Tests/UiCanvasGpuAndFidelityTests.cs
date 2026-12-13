#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UiCanvasGpuAndFidelityTests
{
    [Fact]
    public void RenderToSkCanvas_GpuAndCpuParity_PreservesParentClipAndCachesSkImages()
    {
        var resources = new UiPreviewResourceBank();
        var spriteBmp = CreateColoredNineSliceSprite();
        resources.AddBitmap("spr_btn", spriteBmp);

        var buttonNode = new UiPreviewNode
        {
            GameObjectPathId = 10,
            Name = "ActionButton",
            HierarchyPath = "Canvas/ActionButton",
            Depth = 1,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                AnchoredPosition = Vector2.Zero,
                SizeDelta = new Vector2(200f, 100f),
                Pivot = new Vector2(0.5f, 0.5f)
            },
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "spr_btn",
                SpriteName = "BtnSprite",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                ImageType = 1,
                FillCenter = true
            }
        };

        var root = CreateRootCanvasNode(1, "GpuParityCanvas", buttonNode);
        using var doc = UiPreviewDocument.CreateSynthetic(
            "GpuParityCanvas",
            new[] { root },
            canvas: new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0 },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(400f, 300f) },
            resources: resources,
            initialSelectedPathId: 10);

        using var vm = new UiCanvasPreviewViewModel();
        vm.ShowAnchors = false;
        vm.ShowBounds = false;
        vm.BackdropMode = UiBackdropMode.Checker;
        vm.LoadDocument(doc);

        using var cpuBmp = new SKBitmap(new SKImageInfo(400, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var gpuBmp = new SKBitmap(new SKImageInfo(400, 300, SKColorType.Bgra8888, SKAlphaType.Premul));

        using (var cpuCanvas = new SKCanvas(cpuBmp))
        {
            Assert.True(vm.RenderToSkCanvas(cpuCanvas, 400, 300, isGpuCanvas: false));
            Assert.False(vm.LastFrameUsedGpu);
        }

        Assert.Equal(1, doc.Resources.CachedImageCount);
        var cachedImageBefore = doc.Resources.GetOrCreateImage(spriteBmp);

        using (var gpuCanvas = new SKCanvas(gpuBmp))
        {
            Assert.True(vm.RenderToSkCanvas(gpuCanvas, 400, 300, isGpuCanvas: true));
            Assert.True(vm.LastFrameUsedGpu);
        }

        // Exact same cached SKImage reused across renders
        Assert.Equal(1, doc.Resources.CachedImageCount);
        Assert.Same(cachedImageBefore, doc.Resources.GetOrCreateImage(spriteBmp));

        // Exact pixel parity between isGpuCanvas=false and isGpuCanvas=true
        var cpuSpan = cpuBmp.GetPixelSpan();
        var gpuSpan = gpuBmp.GetPixelSpan();
        Assert.Equal(cpuSpan.Length, gpuSpan.Length);
        Assert.True(cpuSpan.SequenceEqual(gpuSpan), "Expected byte-for-byte parity between CPU and GPU Skia render paths.");

        // Hit-test updated directly from RenderToSkCanvas without WriteableBitmap
        var hit = vm.HitTestAtViewportPoint(200f, 150f);
        Assert.NotNull(hit);
        Assert.Equal(10, hit!.GameObjectPathId);

        // Compositor clip & offset preservation (DrawRect with SKBlendMode.Src + TotalMatrix preservation)
        using var compositeBmp = new SKBitmap(new SKImageInfo(500, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var compositeCanvas = new SKCanvas(compositeBmp))
        {
            var outerSentinel = new SKColor(0x11, 0xCC, 0x77, 0xFF);
            compositeCanvas.Clear(outerSentinel);
            compositeCanvas.Save();
            compositeCanvas.Translate(50f, 50f);
            compositeCanvas.ClipRect(new SKRect(0f, 0f, 400f, 300f));
            Assert.True(vm.RenderToSkCanvas(compositeCanvas, 400, 300, isGpuCanvas: true));
            compositeCanvas.Restore();
        }

        // Pixels outside the clipped control viewport must remain untouched (proving canvas.Clear is not called)
        Assert.Equal(new SKColor(0x11, 0xCC, 0x77, 0xFF), compositeBmp.GetPixel(10, 10));
        Assert.Equal(new SKColor(0x11, 0xCC, 0x77, 0xFF), compositeBmp.GetPixel(490, 390));
        // Center of offset viewport (50+200, 50+150) should show green 9-slice center
        var centerPx = compositeBmp.GetPixel(250, 200);
        Assert.True(centerPx.Green > 180 && centerPx.Red < 80, $"Expected green center inside translated viewport, got {centerPx}");
    }

    [Fact]
    public async Task ViewModel_ConcurrentRenderToSkCanvasAndPanZoom_IsThreadSafe()
    {
        var resources = new UiPreviewResourceBank();
        resources.AddBitmap("spr", CreateColoredNineSliceSprite());

        var children = new List<UiPreviewNode>();
        for (int i = 0; i < 40; i++)
        {
            children.Add(new UiPreviewNode
            {
                GameObjectPathId = 100 + i,
                Name = $"Item_{i}",
                HierarchyPath = $"Canvas/Item_{i}",
                Depth = 1,
                Rect = new UiPreviewRectData
                {
                    AnchorMin = new Vector2(0.5f, 0.5f),
                    AnchorMax = new Vector2(0.5f, 0.5f),
                    AnchoredPosition = new Vector2((i % 8 - 4) * 50f, (i / 8 - 2) * 50f),
                    SizeDelta = new Vector2(40f, 40f),
                    Pivot = new Vector2(0.5f, 0.5f)
                },
                Image = new UiPreviewImageData
                {
                    Color = new Color(1f, 1f, 1f, 1f),
                    ResourceKey = "spr",
                    SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                    ImageType = 1
                }
            });
        }

        var root = CreateRootCanvasNode(1, "StressCanvas", children.ToArray());
        var doc = UiPreviewDocument.CreateSynthetic(
            "StressCanvas",
            new[] { root },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(800f, 600f) },
            resources: resources);

        using var vm = new UiCanvasPreviewViewModel();
        vm.LoadDocument(doc);

        using var cts = new CancellationTokenSource();
        var renderTask = Task.Run(() =>
        {
            using var target = new SKBitmap(new SKImageInfo(320, 240, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(target);
            for (int f = 0; f < 30 && !cts.IsCancellationRequested; f++)
            {
                vm.RenderToSkCanvas(canvas, 320, 240, isGpuCanvas: (f & 1) == 0);
            }
        }, cts.Token);

        var mutateTask = Task.Run(() =>
        {
            for (int m = 0; m < 60 && !cts.IsCancellationRequested; m++)
            {
                vm.ApplyPanDelta(2f, -1f);
                vm.ZoomAround(m % 2 == 0 ? 1.05 : 0.95, 160f, 120f, 320f, 240f);
                vm.ShowBounds = (m % 3 == 0);
                _ = vm.HitTestAtViewportPoint(160f, 120f);
            }
        }, cts.Token);

        await Task.WhenAll(renderTask, mutateTask);
        Assert.Equal(1, doc.Resources.CachedImageCount);
    }

    [Fact]
    public void NineSlice_PreservesCorners_HonorsFillCenterFalse_PpuMultiplier_Clamping_AndTiled9Patch()
    {
        var resources = new UiPreviewResourceBank();
        resources.AddBitmap("panel_9slice", CreateColoredNineSliceSprite());
        resources.AddBitmap("tiled_9slice", CreateStripedCenterNineSliceSprite());

        // 1. Standard 9-slice (200x100) with fillCenter = true
        var slicedFull = new UiPreviewNode
        {
            GameObjectPathId = 10,
            Name = "SlicedFull",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 200f, 100f),
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "panel_9slice",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                SpritePixelsPerUnit = 100f,
                PixelsPerUnitMultiplier = 1f,
                ImageType = 1,
                FillCenter = true
            }
        };

        // 2. 9-slice with fillCenter = false -> center must remain dark backdrop
        var slicedHollow = new UiPreviewNode
        {
            GameObjectPathId = 11,
            Name = "SlicedHollow",
            Depth = 1,
            Rect = TopLeftRect(230f, 10f, 200f, 100f),
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "panel_9slice",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                SpritePixelsPerUnit = 100f,
                PixelsPerUnitMultiplier = 1f,
                ImageType = 1,
                FillCenter = false
            }
        };

        // 3. 9-slice with PixelsPerUnitMultiplier = 2f -> 8px borders shrink to 4px
        var slicedDensePpu = new UiPreviewNode
        {
            GameObjectPathId = 12,
            Name = "SlicedDensePpu",
            Depth = 1,
            Rect = TopLeftRect(10f, 130f, 200f, 100f),
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "panel_9slice",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                SpritePixelsPerUnit = 100f,
                PixelsPerUnitMultiplier = 2f,
                ImageType = 1,
                FillCenter = true
            }
        };

        // 4. Tiny rect (10x10) smaller than 8+8 border sum -> proportional clamping to 5px corners
        var slicedClamped = new UiPreviewNode
        {
            GameObjectPathId = 13,
            Name = "SlicedClamped",
            Depth = 1,
            Rect = TopLeftRect(230f, 130f, 10f, 10f),
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "panel_9slice",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                SpritePixelsPerUnit = 100f,
                PixelsPerUnitMultiplier = 1f,
                ImageType = 1,
                FillCenter = true
            }
        };

        // 5. Tiled 9-slice (ImageType = 2) with 8px red corners and 16px alternating yellow/cyan center tiles
        var tiledNinePatch = new UiPreviewNode
        {
            GameObjectPathId = 14,
            Name = "TiledNinePatch",
            Depth = 1,
            Rect = TopLeftRect(10f, 250f, 112f, 48f), // 8px left + 6*16px center tiles + 8px right = 112
            Image = new UiPreviewImageData
            {
                Color = new Color(1f, 1f, 1f, 1f),
                ResourceKey = "tiled_9slice",
                SpriteBorder = new Vector4(8f, 8f, 8f, 8f),
                SpritePixelsPerUnit = 100f,
                PixelsPerUnitMultiplier = 1f,
                ImageType = 2, // Tiled
                FillCenter = true
            }
        };

        var root = CreateRootCanvasNode(1, "NineSliceCanvas", slicedFull, slicedHollow, slicedDensePpu, slicedClamped, tiledNinePatch);
        using var doc = UiPreviewDocument.CreateSynthetic(
            "NineSliceCanvas",
            new[] { root },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(460f, 320f), ReferencePixelsPerUnit = 100f },
            resources: resources);

        using var bmp = RenderExactCanvas(doc, 460, 320);

        // 1. SlicedFull: top-left corner (10+4, 10+4) = red; top edge (10+100, 10+4) = blue; center (10+100, 10+50) = green; bottom-right corner (10+196, 10+96) = red
        var tlCorner = bmp.GetPixel(14, 14);
        Assert.True(tlCorner.Red > 200 && tlCorner.Green < 50 && tlCorner.Blue < 50, $"Expected unstretched red TL corner, got {tlCorner}");
        var topEdge = bmp.GetPixel(110, 14);
        Assert.True(topEdge.Blue > 200 && topEdge.Red < 50, $"Expected blue top edge, got {topEdge}");
        var center = bmp.GetPixel(110, 60);
        Assert.True(center.Green > 200 && center.Red < 50 && center.Blue < 50, $"Expected stretched green center, got {center}");
        var brCorner = bmp.GetPixel(206, 106);
        Assert.True(brCorner.Red > 200 && brCorner.Green < 50 && brCorner.Blue < 50, $"Expected unstretched red BR corner, got {brCorner}");

        // 2. SlicedHollow (fillCenter=false): corner is red, center is dark backdrop (#181B22)
        var hollowCorner = bmp.GetPixel(234, 14);
        Assert.True(hollowCorner.Red > 200 && hollowCorner.Green < 50, $"Expected red corner on hollow 9-slice, got {hollowCorner}");
        var hollowCenter = bmp.GetPixel(330, 60);
        Assert.True(hollowCenter.Red < 50 && hollowCenter.Green < 50 && hollowCenter.Blue < 60, $"Expected transparent/backdrop center when FillCenter=false, got {hollowCenter}");

        // 3. SlicedDensePpu (PPU mult = 2 => border is 4px instead of 8px):
        // At offset (2, 2) => red corner; at offset (6, 6) => already inside green center!
        var denseCorner = bmp.GetPixel(12, 132);
        Assert.True(denseCorner.Red > 200 && denseCorner.Green < 50, $"Expected 4px red corner at PPU mult 2x, got {denseCorner}");
        var denseCenterAt6 = bmp.GetPixel(16, 136);
        Assert.True(denseCenterAt6.Green > 200 && denseCenterAt6.Red < 60, $"Expected green center at 6px inset when 8px border halved to 4px, got {denseCenterAt6}");

        // 4. Clamped 10x10 rect: corner pixels are red (clamped 5px borders, no green center)
        var clampedPx = bmp.GetPixel(232, 132);
        Assert.True(clampedPx.Red > 200 && clampedPx.Green < 50, $"Expected clamped red corner inside 10x10 rect, got {clampedPx}");

        // 5. Tiled 9-slice: corner (14, 254) = red; center repeats alternating 8px yellow / 8px cyan halves across multiple 16px tiles!
        var tiledCorner = bmp.GetPixel(14, 254);
        Assert.True(tiledCorner.Red > 200 && tiledCorner.Green < 50 && tiledCorner.Blue < 50, $"Expected unstretched red corner on Tiled 9-slice, got {tiledCorner}");
        var tile0FirstHalf = bmp.GetPixel(10 + 8 + 3, 250 + 24);  // Tile 0 left half -> yellow (R>200, G>200, B<50)
        var tile0SecondHalf = bmp.GetPixel(10 + 8 + 12, 250 + 24); // Tile 0 right half -> cyan (R<50, G>200, B>200)
        var tile2FirstHalf = bmp.GetPixel(10 + 8 + 32 + 3, 250 + 24);  // Tile 2 left half -> yellow again!
        var tile2SecondHalf = bmp.GetPixel(10 + 8 + 32 + 12, 250 + 24); // Tile 2 right half -> cyan again!
        Assert.True(tile0FirstHalf.Red > 200 && tile0FirstHalf.Green > 200 && tile0FirstHalf.Blue < 60, $"Expected yellow first half of tile 0, got {tile0FirstHalf}");
        Assert.True(tile0SecondHalf.Red < 60 && tile0SecondHalf.Green > 200 && tile0SecondHalf.Blue > 200, $"Expected cyan second half of tile 0, got {tile0SecondHalf}");
        Assert.True(tile2FirstHalf.Red > 200 && tile2FirstHalf.Green > 200 && tile2FirstHalf.Blue < 60, $"Expected repeating yellow first half of tile 2, got {tile2FirstHalf}");
        Assert.True(tile2SecondHalf.Red < 60 && tile2SecondHalf.Green > 200 && tile2SecondHalf.Blue > 200, $"Expected repeating cyan second half of tile 2, got {tile2SecondHalf}");
    }

    [Fact]
    public void Masks_RectMask2DWithPaddingAndSoftness_AndAlphaSpriteMaskWithShowMaskGraphic()
    {
        var resources = new UiPreviewResourceBank();
        resources.AddBitmap("circle_mask", CreateCircleMaskSprite(100));

        // 1. RectMask2D with Padding (left=20, bottom=10, right=30, top=15)
        var rectMaskNode = new UiPreviewNode
        {
            GameObjectPathId = 20,
            Name = "PaddedRectMask",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 160f, 100f),
            Mask = new UiPreviewMaskData
            {
                IsRectMask2D = true,
                ShowMaskGraphic = true,
                Padding = new Vector4(20f, 10f, 30f, 15f)
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 21,
                    Name = "OversizedRedChild",
                    Depth = 2,
                    Rect = FullStretchRect(),
                    Image = new UiPreviewImageData { Color = new Color(1f, 0f, 0f, 1f) }
                }
            }
        };

        // 2. RectMask2D with Softness (30px horizontal edge feather)
        var softMaskNode = new UiPreviewNode
        {
            GameObjectPathId = 22,
            Name = "SoftRectMask",
            Depth = 1,
            Rect = TopLeftRect(190f, 10f, 120f, 80f),
            Mask = new UiPreviewMaskData
            {
                IsRectMask2D = true,
                ShowMaskGraphic = true,
                Softness = new Vector2(30f, 0f)
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 23,
                    Name = "SoftWhiteFill",
                    Depth = 2,
                    Rect = FullStretchRect(),
                    Image = new UiPreviewImageData { Color = new Color(1f, 1f, 1f, 1f) }
                }
            }
        };

        // 3. Circular Sprite Mask with showMaskGraphic = false
        var hiddenGraphicMask = new UiPreviewNode
        {
            GameObjectPathId = 30,
            Name = "CircleMaskHiddenGraphic",
            Depth = 1,
            Rect = TopLeftRect(10f, 140f, 100f, 100f),
            Image = new UiPreviewImageData
            {
                Color = new Color(0f, 1f, 0f, 1f), // green mask graphic (must be suppressed!)
                ResourceKey = "circle_mask"
            },
            Mask = new UiPreviewMaskData
            {
                IsRectMask2D = false,
                ShowMaskGraphic = false
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 31,
                    Name = "HalfWidthRedChild",
                    Depth = 2,
                    Rect = TopLeftRect(0f, 0f, 50f, 100f), // covers only left half of circle!
                    Image = new UiPreviewImageData { Color = new Color(1f, 0f, 0f, 1f) }
                }
            }
        };

        // 4. Circular Sprite Mask with showMaskGraphic = true
        var visibleGraphicMask = new UiPreviewNode
        {
            GameObjectPathId = 40,
            Name = "CircleMaskVisibleGraphic",
            Depth = 1,
            Rect = TopLeftRect(140f, 140f, 100f, 100f),
            Image = new UiPreviewImageData
            {
                Color = new Color(0f, 1f, 0f, 1f), // green mask graphic (must remain visible!)
                ResourceKey = "circle_mask"
            },
            Mask = new UiPreviewMaskData
            {
                IsRectMask2D = false,
                ShowMaskGraphic = true
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 41,
                    Name = "HalfWidthRedChild2",
                    Depth = 2,
                    Rect = TopLeftRect(0f, 0f, 50f, 100f), // covers only left half of circle
                    Image = new UiPreviewImageData { Color = new Color(1f, 0f, 0f, 1f) }
                }
            }
        };

        var root = CreateRootCanvasNode(1, "MaskCanvas", rectMaskNode, softMaskNode, hiddenGraphicMask, visibleGraphicMask);
        using var doc = UiPreviewDocument.CreateSynthetic(
            "MaskCanvas",
            new[] { root },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(340f, 260f) },
            resources: resources);

        using var bmp = RenderExactCanvas(doc, 340, 260);

        // 1. Padded RectMask2D: rect is [10..170, 10..110], padded clip is [30..140, 25..100]
        var insidePadded = bmp.GetPixel(80, 60);
        Assert.True(insidePadded.Red > 220 && insidePadded.Blue < 40, $"Expected red inside padded RectMask2D, got {insidePadded}");
        var leftPadClipped = bmp.GetPixel(20, 60);
        Assert.True(leftPadClipped.Red < 50, $"Expected left padding margin clipped, got {leftPadClipped}");
        var rightPadClipped = bmp.GetPixel(155, 60);
        Assert.True(rightPadClipped.Red < 50, $"Expected right padding margin clipped, got {rightPadClipped}");
        var topPadClipped = bmp.GetPixel(80, 17);
        Assert.True(topPadClipped.Red < 50, $"Expected top padding margin clipped, got {topPadClipped}");
        var bottomPadClipped = bmp.GetPixel(80, 105);
        Assert.True(bottomPadClipped.Red < 50, $"Expected bottom padding margin clipped, got {bottomPadClipped}");

        // 2. Softness RectMask2D: center (190+60, 50) is bright white, feathered near left edge (190+8, 50) is dimmed mid-gray!
        var softCenter = bmp.GetPixel(250, 50);
        var softEdge = bmp.GetPixel(198, 50);
        Assert.True(softCenter.Red > 240, $"Expected opaque white center inside soft RectMask2D, got {softCenter}");
        Assert.True(softEdge.Red > 35 && softEdge.Red < 180, $"Expected feathered mid-alpha pixel near soft edge, got {softEdge}");

        // 3. Circular Mask (showMaskGraphic = false): rect is [10..110, 140..240], circle center=(60, 190), radius=46
        // Corner (14, 144) is INSIDE RectTransform & inside left-half red child, but OUTSIDE circle -> MUST be dark backdrop!
        var hiddenMaskCorner = bmp.GetPixel(14, 144);
        Assert.True(hiddenMaskCorner.Red < 50 && hiddenMaskCorner.Green < 50, $"Expected corner outside circle mask clipped to backdrop, got {hiddenMaskCorner}");
        // Left-center inside circle (40, 190) -> red child visible!
        var hiddenMaskInsideChild = bmp.GetPixel(40, 190);
        Assert.True(hiddenMaskInsideChild.Red > 220 && hiddenMaskInsideChild.Green < 50, $"Expected red child inside circle mask, got {hiddenMaskInsideChild}");
        // Right-center inside circle (80, 190) -> child doesn't reach here AND showMaskGraphic=false -> dark backdrop (NOT green)!
        var hiddenMaskUncovered = bmp.GetPixel(80, 190);
        Assert.True(hiddenMaskUncovered.Green < 50 && hiddenMaskUncovered.Red < 50, $"Expected backdrop (not green mask graphic) when showMaskGraphic=false, got {hiddenMaskUncovered}");

        // 4. Circular Mask (showMaskGraphic = true): rect is [140..240, 140..240], circle center=(190, 190)
        // Corner (144, 144) outside circle -> dark backdrop!
        var visibleMaskCorner = bmp.GetPixel(144, 144);
        Assert.True(visibleMaskCorner.Red < 50 && visibleMaskCorner.Green < 50, $"Expected corner outside circle mask clipped, got {visibleMaskCorner}");
        // Left-center inside circle (170, 190) -> red child on top of green mask!
        var visibleMaskChild = bmp.GetPixel(170, 190);
        Assert.True(visibleMaskChild.Red > 220 && visibleMaskChild.Green < 50, $"Expected red child inside visible circle mask, got {visibleMaskChild}");
        // Right-center inside circle (210, 190) -> green mask graphic IS visible!
        var visibleMaskGraphicPx = bmp.GetPixel(210, 190);
        Assert.True(visibleMaskGraphicPx.Green > 220 && visibleMaskGraphicPx.Red < 50, $"Expected green mask graphic when showMaskGraphic=true, got {visibleMaskGraphicPx}");
    }

    [Fact]
    public void TmpRichText_ParsesAllSupportedTags_AndCleanlyStripsUnsupportedTmpTags()
    {
        const string input =
            "<align=center><font=\"HeaderFont\" material=\"HeaderMat\"><sprite name=\"icon_star\" index=0 tint=1>" +
            "<b><color=#FF0000>Alert</color></b> " +
            "<alpha=#80><i>Fade</i></alpha> " +
            "<mark=#FFFF0066><size=42><u>Big</u></size></mark>" +
            "<br/>" +
            "<voffset=4><mspace=10><material=\"Glow\"><s>Old</s> <size=+6>Plus</size></material></mspace></voffset>" +
            "<noparse><b>Raw</b></noparse>";

        var spans = UiCanvasPreviewRenderer.ParseRichTextSpans(input, richText: true);

        // Concatenate all rendered non-linebreak text to verify zero leaked tags
        string plain = string.Concat(spans.Where(s => !s.IsLineBreak).Select(s => s.Text));
        Assert.Equal("Alert Fade BigOld Plus<b>Raw</b>", plain);
        Assert.DoesNotContain("<sprite", plain, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<font", plain, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<material", plain, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<mspace", plain, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<voffset", plain, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<align", plain, StringComparison.OrdinalIgnoreCase);

        var alertSpan = spans.Single(s => s.Text == "Alert");
        Assert.True(alertSpan.Bold);
        Assert.Equal(new SKColor(0xFF, 0x00, 0x00, 0xFF), alertSpan.ColorOverride);

        var fadeSpan = spans.Single(s => s.Text == "Fade");
        Assert.True(fadeSpan.Italic);
        Assert.Equal((byte)0x80, fadeSpan.AlphaOverride);

        var bigSpan = spans.Single(s => s.Text == "Big");
        Assert.True(bigSpan.Underline);
        Assert.Equal(42f, bigSpan.AbsSize);
        Assert.Equal(new SKColor(0xFF, 0xFF, 0x00, 0x66), bigSpan.MarkColor);

        Assert.Contains(spans, s => s.IsLineBreak);

        var oldSpan = spans.Single(s => s.Text == "Old");
        Assert.True(oldSpan.Strikethrough);

        var plusSpan = spans.Single(s => s.Text == "Plus");
        Assert.Equal(6f, plusSpan.SizeDelta);

        var rawSpan = spans.Single(s => s.Text == "<b>Raw</b>");
        Assert.False(rawSpan.Bold);
    }

    [Fact]
    public void TmpRichText_RendersColorsMarksLineBreaksOutlinesShadowsAndAutoSize()
    {
        var richLabel = new UiPreviewNode
        {
            GameObjectPathId = 50,
            Name = "RichTmpLabel",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 380f, 140f),
            TmpText = new UiPreviewTmpTextData
            {
                Text = "<sprite name=\"badge\"><b><color=#FF2020>RED</color></b><br><mark=#00DD00FF><color=#000000>MARK</color></mark>",
                Color = new Color(1f, 1f, 1f, 1f),
                FontSize = 40f,
                HorizontalAlignment = 1, // Left
                VerticalAlignment = 256, // Top
                RichText = true,
                WordWrapping = false
            }
        };

        var outlinedLabel = new UiPreviewNode
        {
            GameObjectPathId = 51,
            Name = "OutlinedTmpLabel",
            Depth = 1,
            Rect = TopLeftRect(10f, 160f, 380f, 80f),
            TmpText = new UiPreviewTmpTextData
            {
                Text = "OUTLINE",
                Color = new Color(1f, 1f, 1f, 1f),
                FontSize = 42f,
                HorizontalAlignment = 1,
                VerticalAlignment = 512,
                OutlineColor = new Color(0f, 0.2f, 1f, 1f), // bright blue outline
                OutlineWidth = 3f,
                ShadowColor = new Color(1f, 0.5f, 0f, 1f), // orange shadow
                ShadowOffset = new Vector2(4f, 4f)
            }
        };

        // Narrow box with AutoSizing enabled -> should shrink text cleanly to fit width without spilling far outside
        var autoSizedLabel = new UiPreviewNode
        {
            GameObjectPathId = 52,
            Name = "AutoSizedLabel",
            Depth = 1,
            Rect = TopLeftRect(260f, 10f, 120f, 40f),
            TmpText = new UiPreviewTmpTextData
            {
                Text = "AUTOSIZE",
                Color = new Color(1f, 1f, 0f, 1f),
                FontSize = 48f,
                EnableAutoSizing = true,
                FontSizeMin = 8f,
                FontSizeMax = 48f,
                HorizontalAlignment = 1,
                VerticalAlignment = 512,
                WordWrapping = true,
                OverflowMode = 0 // Overflow (so if auto-size failed to shrink, yellow pixels would spill past x=380!)
            }
        };

        var root = CreateRootCanvasNode(1, "TmpCanvas", richLabel, outlinedLabel, autoSizedLabel);
        using var doc = UiPreviewDocument.CreateSynthetic(
            "TmpCanvas",
            new[] { root },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(440f, 260f) });

        using var bmp = RenderExactCanvas(doc, 440, 260);

        // Top line [10..200, 10..65] should contain red pixels from <color=#FF2020>RED</color>
        int redPixels = CountPixels(bmp, 10, 10, 200, 65, p => p.Red > 180 && p.Green < 90 && p.Blue < 90);
        Assert.True(redPixels > 20, $"Expected red TMP pixels on line 1, found {redPixels}");

        // Second line [10..200, 55..135] (after <br>) should contain green highlight pixels from <mark=#00DD00FF>
        int greenMarkPixels = CountPixels(bmp, 10, 55, 200, 135, p => p.Green > 160 && p.Red < 80 && p.Blue < 80);
        Assert.True(greenMarkPixels > 80, $"Expected green <mark> background pixels on line 2 after <br>, found {greenMarkPixels}");

        // Outlined label [10..380, 160..240] should have white glyph pixels, blue outline pixels, AND orange shadow pixels!
        int whiteTextPixels = CountPixels(bmp, 10, 160, 380, 240, p => p.Red > 200 && p.Green > 200 && p.Blue > 200);
        int blueOutlinePixels = CountPixels(bmp, 10, 160, 380, 240, p => p.Blue > 150 && p.Red < 100);
        int orangeShadowPixels = CountPixels(bmp, 10, 160, 380, 240, p => p.Red > 150 && p.Green > 60 && p.Blue < 90);
        Assert.True(whiteTextPixels > 30, $"Expected white TMP main text pixels, found {whiteTextPixels}");
        Assert.True(blueOutlinePixels > 30, $"Expected blue TMP outline pixels, found {blueOutlinePixels}");
        Assert.True(orangeShadowPixels > 10, $"Expected orange TMP shadow pixels, found {orangeShadowPixels}");

        // AutoSized label in [260..380, 10..50]: should have yellow text inside box and zero spillover past x=390
        int yellowInside = CountPixels(bmp, 260, 10, 380, 50, p => p.Red > 160 && p.Green > 160 && p.Blue < 90);
        int yellowSpillover = CountPixels(bmp, 392, 10, 438, 50, p => p.Red > 160 && p.Green > 160 && p.Blue < 90);
        Assert.True(yellowInside > 15, $"Expected auto-sized yellow text inside narrow rect, found {yellowInside}");
        Assert.Equal(0, yellowSpillover);
    }

    [Fact]
    public void Builder_ExtractsPpuMultiplier_RectMask2DSoftness_OutlineShadow_AndTmpMaterialEffects()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSf(am, "ui_fidelity_level");

        // Sprite with 9-slice border
        var sprite = CreateSyntheticObj<Sprite>(sf, 10, ClassIDType.Sprite);
        sprite.m_Name = "PanelBorderSprite";
        sprite.m_Border = new Vector4(12f, 10f, 14f, 8f);
        sprite.m_PixelsToUnits = 200f;

        // TMP Material with OUTLINE_ON and UNDERLAY_ON
        var tmpMat = CreateSyntheticObj<Material>(sf, 11, ClassIDType.Material);
        tmpMat.m_Name = "TmpOutlinedMat";
        tmpMat.m_ValidKeywords = new[] { "OUTLINE_ON", "UNDERLAY_ON" };
        tmpMat.m_SavedProperties = new UnityPropertySheet
        {
            m_Floats = new[]
            {
                new KeyValuePair<string, float>("_OutlineWidth", 0.25f),
                new KeyValuePair<string, float>("_UnderlayOffsetX", 0.5f),
                new KeyValuePair<string, float>("_UnderlayOffsetY", -0.5f)
            },
            m_Colors = new[]
            {
                new KeyValuePair<string, Color>("_OutlineColor", new Color(0f, 0f, 0f, 1f)),
                new KeyValuePair<string, Color>("_UnderlayColor", new Color(0.1f, 0.1f, 0.1f, 0.8f))
            }
        };

        var imgScript = CreateMonoScript(sf, 20, "Image");
        var rectMaskScript = CreateMonoScript(sf, 21, "RectMask2D");
        var outlineScript = CreateMonoScript(sf, 22, "Outline");
        var shadowScript = CreateMonoScript(sf, 23, "Shadow");
        var tmpScript = CreateMonoScript(sf, 24, "TextMeshProUGUI");

        var go = CreateSyntheticObj<GameObject>(sf, 100, ClassIDType.GameObject);
        go.m_Name = "FidelityNode";
        go.m_IsActive = true;

        var rt = CreateSyntheticObj<RectTransform>(sf, 101, ClassIDType.RectTransform);
        rt.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        rt.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        rt.m_LocalPosition = Vector3.Zero;
        rt.m_LocalScale = Vector3.One;
        rt.m_Father = new PPtr<Transform>(0, 0, sf);
        rt.m_Children = Array.Empty<PPtr<Transform>>();
        rt.m_AnchorMin = new Vector2(0f, 0f);
        rt.m_AnchorMax = new Vector2(1f, 1f);
        rt.m_AnchoredPosition = Vector2.Zero;
        rt.m_SizeDelta = new Vector2(800f, 600f);
        rt.m_Pivot = new Vector2(0.5f, 0.5f);

        var imgMb = CreateMonoBehaviour(sf, 102, go.m_PathID, imgScript.m_PathID);
        var rectMaskMb = CreateMonoBehaviour(sf, 103, go.m_PathID, rectMaskScript.m_PathID);
        var outlineMb = CreateMonoBehaviour(sf, 104, go.m_PathID, outlineScript.m_PathID);
        var shadowMb = CreateMonoBehaviour(sf, 105, go.m_PathID, shadowScript.m_PathID);
        var tmpMb = CreateMonoBehaviour(sf, 106, go.m_PathID, tmpScript.m_PathID);

        go.m_Transform = rt;
        go.m_Components = new[]
        {
            new PPtr<Component>(0, rt.m_PathID, sf),
            new PPtr<Component>(0, imgMb.m_PathID, sf),
            new PPtr<Component>(0, rectMaskMb.m_PathID, sf),
            new PPtr<Component>(0, outlineMb.m_PathID, sf),
            new PPtr<Component>(0, shadowMb.m_PathID, sf),
            new PPtr<Component>(0, tmpMb.m_PathID, sf)
        };

        var resolver = new UiAssetResolver(
            ReadMonoBehaviourFields: mb =>
            {
                if (ReferenceEquals(mb, imgMb))
                {
                    return new OrderedDictionary
                    {
                        ["m_Sprite"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = sprite.m_PathID },
                        ["m_Color"] = new OrderedDictionary { ["r"] = 1f, ["g"] = 1f, ["b"] = 1f, ["a"] = 1f },
                        ["m_Type"] = 1,
                        ["m_FillCenter"] = false,
                        ["m_PixelsPerUnitMultiplier"] = 2.5f
                    };
                }
                if (ReferenceEquals(mb, rectMaskMb))
                {
                    return new OrderedDictionary
                    {
                        ["m_Padding"] = new OrderedDictionary { ["x"] = 4f, ["y"] = 6f, ["z"] = 8f, ["w"] = 10f },
                        ["m_Softness"] = new OrderedDictionary { ["x"] = 12, ["y"] = 16 }
                    };
                }
                if (ReferenceEquals(mb, outlineMb))
                {
                    return new OrderedDictionary
                    {
                        ["m_EffectColor"] = new OrderedDictionary { ["r"] = 0f, ["g"] = 0f, ["b"] = 0f, ["a"] = 0.9f },
                        ["m_EffectDistance"] = new OrderedDictionary { ["x"] = 2f, ["y"] = -2f },
                        ["m_UseGraphicAlpha"] = true
                    };
                }
                if (ReferenceEquals(mb, shadowMb))
                {
                    return new OrderedDictionary
                    {
                        ["m_EffectColor"] = new OrderedDictionary { ["r"] = 0f, ["g"] = 0f, ["b"] = 0f, ["a"] = 0.5f },
                        ["m_EffectDistance"] = new OrderedDictionary { ["x"] = 3f, ["y"] = -4f },
                        ["m_UseGraphicAlpha"] = false
                    };
                }
                if (ReferenceEquals(mb, tmpMb))
                {
                    return new OrderedDictionary
                    {
                        ["m_text"] = "Hello TMP",
                        ["m_fontSize"] = 32f,
                        ["m_overflowMode"] = 3,
                        ["m_sharedMaterial"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = tmpMat.m_PathID }
                    };
                }
                return null;
            });

        using var doc = UiCanvasPreviewBuilder.BuildFromGameObject(go, resolver);
        Assert.Single(doc.Roots);
        var node = doc.Roots[0];

        Assert.NotNull(node.Image);
        Assert.Equal(new Vector4(12f, 10f, 14f, 8f), node.Image!.SpriteBorder);
        Assert.Equal(200f, node.Image.SpritePixelsPerUnit, 3);
        Assert.Equal(2.5f, node.Image.PixelsPerUnitMultiplier, 3);
        Assert.False(node.Image.FillCenter);

        Assert.NotNull(node.Mask);
        Assert.True(node.Mask!.IsRectMask2D);
        Assert.Equal(new Vector4(4f, 6f, 8f, 10f), node.Mask.Padding);
        Assert.Equal(new Vector2(12f, 16f), node.Mask.Softness);

        Assert.NotNull(node.OutlineEffect);
        Assert.True(node.OutlineEffect!.IsOutline);
        Assert.Equal(new Vector2(2f, -2f), node.OutlineEffect.EffectDistance);

        Assert.NotNull(node.ShadowEffect);
        Assert.False(node.ShadowEffect!.IsOutline);
        Assert.Equal(new Vector2(3f, -4f), node.ShadowEffect.EffectDistance);
        Assert.False(node.ShadowEffect.UseGraphicAlpha);

        Assert.NotNull(node.TmpText);
        Assert.Equal(3, node.TmpText!.OverflowMode);
        Assert.True(node.TmpText.OutlineWidth > 0.5f);
        Assert.True(node.TmpText.OutlineColor.A > 0.9f);
        Assert.True(node.TmpText.ShadowColor.A > 0.7f);
        Assert.True(node.TmpText.ShadowOffset.X > 0.5f && node.TmpText.ShadowOffset.Y > 0.5f);
    }

    // -------------------------------------------------------------------------
    // Synthetic Helpers
    // -------------------------------------------------------------------------

    private static SKBitmap RenderExactCanvas(UiPreviewDocument doc, int width, int height)
    {
        var options = new UiRenderOptions
        {
            ScreenWidth = width,
            ScreenHeight = height,
            Zoom = 1f,
            ShowBounds = false,
            ShowAnchors = false,
            DrawCanvasFrame = false,
            DrawResolutionBadge = false,
            Backdrop = UiBackdropMode.Dark
        };
        return UiCanvasPreviewRenderer.RenderFrame(doc, options, width, height, out _);
    }

    private static UiPreviewNode CreateRootCanvasNode(long pathId, string name, params UiPreviewNode[] children)
    {
        var root = new UiPreviewNode
        {
            GameObjectPathId = pathId,
            Name = name,
            HierarchyPath = name,
            Depth = 0,
            Rect = FullStretchRect()
        };
        for (int i = 0; i < children.Length; i++)
        {
            root.Children.Add(children[i]);
        }
        return root;
    }

    private static UiPreviewRectData FullStretchRect() => new()
    {
        AnchorMin = Vector2.Zero,
        AnchorMax = new Vector2(1f, 1f),
        AnchoredPosition = Vector2.Zero,
        SizeDelta = Vector2.Zero,
        Pivot = new Vector2(0.5f, 0.5f)
    };

    private static UiPreviewRectData TopLeftRect(float left, float top, float width, float height) => new()
    {
        AnchorMin = new Vector2(0f, 1f),
        AnchorMax = new Vector2(0f, 1f),
        AnchoredPosition = new Vector2(left, -top),
        SizeDelta = new Vector2(width, height),
        Pivot = new Vector2(0f, 1f)
    };

    /// <summary>
    /// 32x32 sprite with 8px red corners, 8px blue edges, and 16x16 green center.
    /// </summary>
    private static SKBitmap CreateColoredNineSliceSprite()
    {
        var bmp = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (int y = 0; y < 32; y++)
        {
            bool yBorder = y < 8 || y >= 24;
            for (int x = 0; x < 32; x++)
            {
                bool xBorder = x < 8 || x >= 24;
                SKColor color;
                if (xBorder && yBorder) color = new SKColor(255, 0, 0, 255);      // Corners: Red
                else if (xBorder || yBorder) color = new SKColor(0, 0, 255, 255); // Edges: Blue
                else color = new SKColor(0, 255, 0, 255);                         // Center: Green
                bmp.SetPixel(x, y, color);
            }
        }
        return bmp;
    }

    /// <summary>
    /// 32x32 sprite with 8px red corners/edges and a 16x16 center split into 8px yellow (left) + 8px cyan (right).
    /// </summary>
    private static SKBitmap CreateStripedCenterNineSliceSprite()
    {
        var bmp = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (int y = 0; y < 32; y++)
        {
            bool yBorder = y < 8 || y >= 24;
            for (int x = 0; x < 32; x++)
            {
                bool xBorder = x < 8 || x >= 24;
                SKColor color;
                if (xBorder || yBorder) color = new SKColor(255, 0, 0, 255);
                else if (x < 16) color = new SKColor(255, 255, 0, 255); // Left center half: Yellow
                else color = new SKColor(0, 255, 255, 255);             // Right center half: Cyan
                bmp.SetPixel(x, y, color);
            }
        }
        return bmp;
    }

    private static SKBitmap CreateCircleMaskSprite(int size)
    {
        var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        float cx = size * 0.5f;
        float cy = size * 0.5f;
        float radius = size * 0.46f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - cx;
                float dy = y + 0.5f - cy;
                bool inside = (dx * dx + dy * dy) <= radius * radius;
                bmp.SetPixel(x, y, inside ? SKColors.White : SKColors.Transparent);
            }
        }
        return bmp;
    }

    private static int CountPixels(SKBitmap bmp, int x0, int y0, int x1, int y1, Func<SKColor, bool> predicate)
    {
        int count = 0;
        int minX = Math.Clamp(x0, 0, bmp.Width - 1);
        int maxX = Math.Clamp(x1, 0, bmp.Width - 1);
        int minY = Math.Clamp(y0, 0, bmp.Height - 1);
        int maxY = Math.Clamp(y1, 0, bmp.Height - 1);
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (predicate(bmp.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static SerializedFile CreateSyntheticSf(AssetsManager am, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        var lockField = typeof(SerializedFile).GetField(
            "objectCollectionLock",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        lockField?.SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.version = new[] { 2022, 3, 62, 3 };
        sf.unityVersion = "2022.3.62f3";
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new CompactObjectInfoDictionary();
        am.assetsFileList.Add(sf);
        return sf;
    }

    private static T CreateSyntheticObj<T>(SerializedFile sf, long pathId, ClassIDType type) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        sf.Objects.Add(obj);
        sf.ObjectsDic[pathId] = obj;
        return obj;
    }

    private static MonoScript CreateMonoScript(SerializedFile sf, long pathId, string className)
    {
        var ms = CreateSyntheticObj<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_ClassName = className;
        ms.m_Namespace = "UnityEngine.UI";
        return ms;
    }

    private static MonoBehaviour CreateMonoBehaviour(SerializedFile sf, long pathId, long goPathId, long scriptPathId)
    {
        var mb = CreateSyntheticObj<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_GameObject = new PPtr<GameObject>(0, goPathId, sf);
        mb.m_Enabled = 1;
        mb.m_Script = new PPtr<MonoScript>(0, scriptPathId, sf);
        return mb;
    }
}
