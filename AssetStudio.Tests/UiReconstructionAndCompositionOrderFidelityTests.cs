#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using SkiaSharp;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NQuat = System.Numerics.Quaternion;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;
using NVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class UiReconstructionAndCompositionOrderFidelityTests
{
    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    [Fact]
    public void CanvasModes_RectTransformAnchorsPivot_CanvasScalerAllModesAndPhysicalUnits_AndExternalCameraYaml()
    {
        // ConstantPixelSize
        var (cw0, ch0, s0) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 0, ScaleFactor = 2.0f }, 800, 600);
        Assert.Equal(2.0f, s0, 4);
        Assert.Equal(400f, cw0, 3);
        Assert.Equal(300f, ch0, 3);

        // ScaleWithScreenSize: MatchWidthOrHeight, Expand, Shrink
        var (_, _, sMatchW) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), ScreenMatchMode = 0, MatchWidthOrHeight = 0f }, 2000, 1500);
        var (_, _, sMatchH) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), ScreenMatchMode = 0, MatchWidthOrHeight = 1f }, 2000, 1500);
        var (_, _, sMatchMid) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), ScreenMatchMode = 0, MatchWidthOrHeight = 0.5f }, 2000, 1500);
        var (_, _, sExpand) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), ScreenMatchMode = 1 }, 2000, 1500);
        var (_, _, sShrink) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
            new UiPreviewScalerSettings { ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), ScreenMatchMode = 2 }, 2000, 1500);
        Assert.Equal(2f, sMatchW, 4);
        Assert.Equal(3f, sMatchH, 4);
        Assert.Equal(MathF.Sqrt(6f), sMatchMid, 4);
        Assert.Equal(2f, sExpand, 4);
        Assert.Equal(3f, sShrink, 4);

        // ConstantPhysicalSize across all 5 physical units (Centimeters, Millimeters, Inches, Points, Picas)
        var unitExpectations = new (int Unit, float UnitDpi)[]
        {
            (0, 2.54f),
            (1, 25.4f),
            (2, 1f),
            (3, 72f),
            (4, 6f)
        };
        foreach (var (unit, unitDpi) in unitExpectations)
        {
            var (_, _, sPhysical) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
                new UiPreviewScalerSettings { ScaleMode = 2, PhysicalUnit = unit, ScreenDpi = 144f, FallbackScreenDpi = 96f }, 800, 600);
            Assert.Equal(144f / unitDpi, sPhysical, 4);

            var (_, _, sFallback) = UiCanvasPreviewRenderer.ComputeCanvasMetrics(
                new UiPreviewScalerSettings { ScaleMode = 2, PhysicalUnit = unit, ScreenDpi = 0f, FallbackScreenDpi = 120f }, 800, 600);
            Assert.Equal(120f / unitDpi, sFallback, 4);
        }

        // RectTransform anchors, OffsetMin/OffsetMax semantics, and asymmetric pivot
        var stretchedChild = new UiPreviewNode
        {
            GameObjectPathId = 11,
            Name = "StretchedChild",
            Depth = 1,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.1f, 0.2f),
                AnchorMax = new Vector2(0.9f, 0.8f),
                // offsetMin = (20, 10), offsetMax = (-30, -15) => sizeDelta = (-50, -25), pivot = (0.25, 0.75)
                SizeDelta = new Vector2(-50f, -25f),
                Pivot = new Vector2(0.25f, 0.75f),
                AnchoredPosition = new Vector2(
                    20f + (-50f) * 0.25f,
                    10f + (-25f) * 0.75f)
            },
            Image = new UiPreviewImageData { Color = new Color(0.2f, 0.8f, 0.3f, 1f) }
        };
        var overlayRoot = CreateRootCanvasNode(10, "OverlayCanvas", stretchedChild);
        using (var overlayDoc = UiPreviewDocument.CreateSynthetic(
                   "OverlayCanvas",
                   [overlayRoot],
                   new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0, SortingOrder = 5 },
                   new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f }))
        {
            var layout = UiCanvasPreviewRenderer.ComputeLayout(overlayDoc, 500, 400);
            var childBounds = layout.ByPathId[11].WorldBounds;
            // X: [0.1*500 + 20, 0.9*500 - 30] = [70, 420]; Y (flipped): [400 - (0.8*400 - 15), 400 - (0.2*400 + 10)] = [95, 310]
            Assert.Equal(70f, childBounds.Left, 1);
            Assert.Equal(420f, childBounds.Right, 1);
            Assert.Equal(95f, childBounds.Top, 1);
            Assert.Equal(310f, childBounds.Bottom, 1);
        }

        // ScreenSpaceCamera preserves CameraFileId / CameraPathId / PlaneDistance in GPU batches and YAML
        var camChild = new UiPreviewNode
        {
            GameObjectPathId = 21,
            Name = "CamQuad",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 100f, 50f),
            Image = new UiPreviewImageData { Color = new Color(1f, 0f, 0f, 1f) }
        };
        using (var camDoc = UiPreviewDocument.CreateSynthetic(
                   "CamCanvas",
                   [CreateRootCanvasNode(20, "CamCanvas", camChild)],
                   new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 1, CameraFileId = 3, CameraPathId = 777L, PlaneDistance = 12.5f }))
        {
            var view = NMatrix.CreateLookAt(NVec3.Zero, NVec3.UnitZ, NVec3.UnitY);
            var proj = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 100f);
            using var batches = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([camDoc], 320, 180, view * proj, view, MathF.PI / 3f, 16f / 9f);
            var batch = Assert.Single(batches.GetOrderedBatches(Scene3DUiCanvasBucket.ScreenSpaceCamera));
            Assert.Equal(12.5f, batch.PlaneDistance, 3);
            Assert.Equal(777L, batch.CameraPathId);
            Assert.True(batch.DepthTestEnabled);
        }

        var reconDoc = new UiCanvasDocument
        {
            RootName = "ExternalCamCanvas",
            CanvasSettings = new UiCanvasSettings
            {
                RenderMode = UiCanvasRenderMode.ScreenSpaceCamera,
                CameraFileId = 2,
                CameraPathId = 999L,
                PlaneDistance = 22.5f
            },
            RootNodes =
            [
                new UiHierarchyNode
                {
                    Name = "ExternalCamCanvas",
                    GameObjectPathId = 100L,
                    DeterministicFileId = 100L,
                    CanvasSettings = new UiCanvasSettings
                    {
                        RenderMode = UiCanvasRenderMode.ScreenSpaceCamera,
                        CameraFileId = 2,
                        CameraPathId = 999L,
                        PlaneDistance = 22.5f
                    },
                    RectTransform = new UiRectTransformData { SizeDelta = new Vector2(800f, 600f) }
                }
            ]
        };
        string yaml = UnityUiReconstructionService.BuildUnityYaml(reconDoc);
        Assert.Contains("m_RenderMode: 1", yaml, StringComparison.Ordinal);
        Assert.Contains("m_Camera: {fileID: 0}", yaml, StringComparison.Ordinal);
        Assert.Contains("m_PlaneDistance: 22.5", yaml, StringComparison.Ordinal);

        // WorldSpace preserves true 3D transform when preserveWorldSpaceTransform: true
        var wsRoot = new UiPreviewNode
        {
            GameObjectPathId = 30,
            Name = "WorldCanvas",
            Depth = 0,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(4f, 2f),
                Pivot = new Vector2(0.5f, 0.5f),
                LocalPosition = new Vector3(3f, 5f, 7f),
                LocalScale = new Vector3(2f, 2f, 1f),
                LocalRotation = new Quaternion(0f, 0f, 0f, 1f)
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 31,
                    Name = "WorldPanel",
                    Depth = 1,
                    Rect = FullStretchRect(),
                    Image = new UiPreviewImageData { Color = new Color(1f, 0f, 1f, 1f) }
                }
            }
        };
        using var wsDoc = UiPreviewDocument.CreateSynthetic(
            "WorldCanvas",
            [wsRoot],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 2 });
        var wsLayout = UiCanvasPreviewRenderer.ComputeLayout(wsDoc, 400, 300, showInactive: false, preserveWorldSpaceTransform: true);
        Assert.Equal(4f, wsLayout.ByPathId[31].LocalRect.Width, 3);
        Assert.Equal(2f, wsLayout.ByPathId[31].LocalRect.Height, 3);
        Assert.Equal(new Vector3(3f, 5f, 7f), wsRoot.Rect.LocalPosition);
        var wsMatrix = Scene3DGpuUiBatchBuilder.ComputeWorldMatrixFromTransform(wsRoot.Rect);
        Assert.Equal(new NVec3(3f, 5f, 7f), wsMatrix.Translation);
        Assert.Equal(2f, wsMatrix.M11, 4);
    }

    [Fact]
    public void MaskAndRectMask2D_NestedShowMaskGraphicInvisibleChildrenOverrideSortingAndRotatedStencil_SkiaAndGpu()
    {
        var resources = new UiPreviewResourceBank();
        resources.AddBitmap("mask_white", CreateSolidBitmap(32, 32, SKColors.White));

        var hiddenChild = new UiPreviewNode
        {
            GameObjectPathId = 103,
            Name = "HiddenChild",
            Depth = 3,
            IsActiveSelf = false,
            IsActiveInHierarchy = false,
            Rect = FullStretchRect(),
            Image = new UiPreviewImageData { Color = new Color(0f, 1f, 1f, 1f) }
        };

        // Nested Mask with ShowMaskGraphic = true and OverrideSorting nested canvas inside it (must not double-draw mask graphic).
        var outerShowMask = new UiPreviewNode
        {
            GameObjectPathId = 100,
            Name = "OuterShowMask",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 120f, 120f),
            Mask = new UiPreviewMaskData { IsRectMask2D = false, ShowMaskGraphic = true },
            Image = new UiPreviewImageData { Color = new Color(0f, 0f, 1f, 1f), ResourceKey = "mask_white" },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 101,
                    Name = "InnerHideMask",
                    Depth = 2,
                    Rect = TopLeftRect(20f, 20f, 80f, 80f),
                    Mask = new UiPreviewMaskData { IsRectMask2D = false, ShowMaskGraphic = false },
                    Image = new UiPreviewImageData { Color = new Color(1f, 1f, 0f, 1f), ResourceKey = "mask_white" },
                    Children =
                    {
                        new UiPreviewNode
                        {
                            GameObjectPathId = 102,
                            Name = "RedFill",
                            Depth = 3,
                            Rect = FullStretchRect(),
                            Image = new UiPreviewImageData { Color = new Color(1f, 0f, 0f, 1f) }
                        },
                        hiddenChild
                    }
                },
                new UiPreviewNode
                {
                    GameObjectPathId = 104,
                    Name = "OverrideCanvas",
                    Depth = 2,
                    NestedCanvas = new UiPreviewCanvasOverrideData { OverrideSorting = true, SortingOrder = 50 },
                    Rect = TopLeftRect(0f, 0f, 40f, 40f),
                    Image = new UiPreviewImageData { Color = new Color(0f, 1f, 0f, 1f) }
                }
            }
        };

        // Nested RectMask2D with padding + softness (intersection of outer and inner clips).
        var nestedRectMask = new UiPreviewNode
        {
            GameObjectPathId = 200,
            Name = "OuterRectMask",
            Depth = 1,
            Rect = TopLeftRect(150f, 10f, 120f, 100f),
            Mask = new UiPreviewMaskData
            {
                IsRectMask2D = true,
                Padding = new Vector4(10f, 10f, 10f, 10f),
                Softness = new Vector2(8f, 0f)
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 201,
                    Name = "InnerRectMask",
                    Depth = 2,
                    Rect = TopLeftRect(20f, 0f, 120f, 80f),
                    Mask = new UiPreviewMaskData { IsRectMask2D = true, Padding = new Vector4(0f, 0f, 20f, 15f) },
                    Children =
                    {
                        new UiPreviewNode
                        {
                            GameObjectPathId = 202,
                            Name = "MagentaFill",
                            Depth = 3,
                            Rect = TopLeftRect(-40f, -40f, 220f, 200f),
                            Image = new UiPreviewImageData { Color = new Color(1f, 0f, 1f, 1f) }
                        }
                    }
                }
            }
        };

        // Rotated RectMask2D must promote to GPU stencil.
        var rotatedRectMask = new UiPreviewNode
        {
            GameObjectPathId = 300,
            Name = "RotatedRectMask",
            Depth = 1,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 1f),
                AnchorMax = new Vector2(0f, 1f),
                AnchoredPosition = new Vector2(340f, -60f),
                SizeDelta = new Vector2(60f, 60f),
                Pivot = new Vector2(0.5f, 0.5f),
                LocalRotationZDegrees = 45f
            },
            Mask = new UiPreviewMaskData { IsRectMask2D = true },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 301,
                    Name = "CyanChild",
                    Depth = 2,
                    Rect = FullStretchRect(),
                    Image = new UiPreviewImageData { Color = new Color(0f, 1f, 1f, 1f) }
                }
            }
        };

        using var doc = UiPreviewDocument.CreateSynthetic(
            "MaskCanvas",
            [CreateRootCanvasNode(1, "MaskCanvas", outerShowMask, nestedRectMask, rotatedRectMask)],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0, SortingOrder = 1 },
            new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f },
            resources);

        using var skBmp = RenderExactCanvas(doc, 400, 160);
        // Inside inner mask: red. Outside inner mask but inside outer mask: blue.
        var insideInner = skBmp.GetPixel(60, 60);
        Assert.True(insideInner.Red > 200 && insideInner.Green < 50 && insideInner.Blue < 50, $"Expected red inside nested mask, got {insideInner}");
        var outerRing = skBmp.GetPixel(115, 115);
        Assert.True(outerRing.Blue > 200 && outerRing.Red < 50, $"Expected blue outer mask graphic, got {outerRing}");
        // OverrideSorting child draws green on top.
        var overridePx = skBmp.GetPixel(25, 25);
        Assert.True(overridePx.Green > 200 && overridePx.Red < 50, $"Expected green override child, got {overridePx}");

        // Nested RectMask2D intersection: outer=[160..260, 20..100], inner=[170..270, 25..90] => [170..260, 25..90].
        var rectInside = skBmp.GetPixel(215, 55);
        Assert.True(rectInside.Red > 200 && rectInside.Blue > 200 && rectInside.Green < 50, $"Expected magenta inside intersection, got {rectInside}");
        var rectOutsideTop = skBmp.GetPixel(215, 18);
        Assert.True(rectOutsideTop.Red < 60 && rectOutsideTop.Blue < 70, $"Expected clipped backdrop above intersection, got {rectOutsideTop}");

        // Rotated RectMask2D diamond center is cyan; far corner of unrotated bounding box is dark backdrop.
        var rotCenter = skBmp.GetPixel(340, 60);
        Assert.True(rotCenter.Green > 200 && rotCenter.Blue > 200 && rotCenter.Red < 50, $"Expected cyan inside rotated RectMask2D, got {rotCenter}");
        var rotCorner = skBmp.GetPixel(312, 32);
        Assert.True(rotCorner.Red < 60 && rotCorner.Green < 60 && rotCorner.Blue < 70, $"Expected clipped backdrop outside rotated diamond, got {rotCorner}");

        var ortho = Scene3DGpuUiBatchBuilder.BuildOverlayOrthoMatrix(400, 160);
        using var batches = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([doc], 400, 160, ortho, NMatrix.Identity, MathF.PI / 3f, 400f / 160f);
        Assert.True(batches.MaxStencilDepthUsed >= 2, $"Expected nested Mask stencil depth >= 2, got {batches.MaxStencilDepthUsed}.");

        // No hidden child batch (cyan only comes from RotatedRectMask).
        // OuterShowMask blue graphic must be written exactly once across all Push/Standard batches.
        int blueMaskGraphicWrites = batches.Batches.Count(b =>
            b.WriteColorEnabled
            && b.Bucket == Scene3DUiCanvasBucket.ScreenSpaceOverlay
            && b.StartIndex >= 0
            && Enumerable.Range(0, b.IndexCount).Any(k =>
            {
                var col = batches.Vertices[batches.Indices[b.StartIndex + k]].Color;
                return col.Z > 0.9f && col.X < 0.1f && col.Y < 0.1f;
            }));
        Assert.Equal(1, blueMaskGraphicWrites);

        // Verify PushMaskWrite exists for rotated RectMask2D.
        int pushCount = batches.Batches.Count(b => b.StencilCommand == Scene3DUiStencilCommandKind.PushMaskWrite);
        Assert.True(pushCount >= 3, $"Expected >= 3 stencil pushes (2 Masks + 1 rotated RectMask2D), got {pushCount}.");

        // Verify soft RectMask2D propagated non-zero MaskSoftness and enabled ClipRect flag.
        Assert.Contains(batches.Batches, b => b.Constants.MaskSoftness.Z > 0.5f && b.Constants.MaskSoftness.X >= 7.5f);
    }

    [Fact]
    public void TextMeshProAndLegacyFont_MultiAtlasFallbackKerningSdfUnderlayParitySubMeshSpriteRichTextAndFlippedGlyphs()
    {
        var resources = new UiPreviewResourceBank();

        // Multi-atlas TMP SDF font: page 0 holds 'A', page 1 holds 'B'; fallback font holds 'F'.
        var sdfPage0 = CreateSdfSquareAtlas(64, 64, 16, 16, 32, 32);
        var sdfPage1 = CreateSdfSquareAtlas(64, 64, 16, 16, 32, 32);
        var sdfFallbackPage = CreateSdfSquareAtlas(64, 64, 16, 16, 32, 32);
        var alphaPage0 = UiCanvasPreviewBuilder.ConvertTmpAtlasToAlphaBitmap(sdfPage0, isSdf: true);
        var alphaPage1 = UiCanvasPreviewBuilder.ConvertTmpAtlasToAlphaBitmap(sdfPage1, isSdf: true);
        var alphaFallbackPage = UiCanvasPreviewBuilder.ConvertTmpAtlasToAlphaBitmap(sdfFallbackPage, isSdf: true);

        var sdfParams = new UiPreviewTmpSdfMaterialParams(
            FaceDilate: 0.05f,
            OutlineWidth: 0.1f,
            OutlineSoftness: 0.02f,
            OutlineColor: new Color(0f, 0f, 0f, 1f),
            UnderlayColor: new Color(0f, 1f, 0f, 1f),
            UnderlayOffsetX: 0f,
            UnderlayOffsetY: 1.5f,
            UnderlayDilate: 0.05f,
            UnderlaySoftness: 0.02f,
            GradientScale: 5f,
            TextureWidth: 64f,
            TextureHeight: 64f,
            HasOutline: true,
            HasUnderlay: true,
            WeightNormal: 0f,
            WeightBold: 0.5f,
            ScaleRatioA: 1f,
            ScaleRatioB: 1f,
            ScaleRatioC: 1f);

        var mainTmp = new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = "tmp_main",
            AssetName = "MainTmp",
            PointSize = 32f,
            LineHeight = 40f,
            AscentLine = 32f,
            DescentLine = -8f,
            AtlasWidth = 64,
            AtlasHeight = 64,
            AtlasPadding = 5,
            IsSdf = true,
            AlphaAtlasPages = [alphaPage0, alphaPage1],
            SdfDistanceAtlasPages = [sdfPage0, sdfPage1],
            FallbackFontResourceKeys = ["tmp_fallback"],
            GlyphsByUnicode = new Dictionary<uint, UiPreviewTmpGlyphMetric>
            {
                ['A'] = new('A', 1, 16, 16, 32, 32, 24, 24, 2, 24, 28, 1f, AtlasIndex: 0),
                ['B'] = new('B', 2, 16, 16, 32, 32, 24, 24, 2, 24, 28, 1f, AtlasIndex: 1)
            },
            GlyphPairAdjustmentsByGlyphIndex = new Dictionary<ulong, UiPreviewGlyphPairAdjustment>
            {
                [((ulong)1 << 32) | 2] = new(1, 2, 0f, 0f, 12f, 0f, 0f, 0f, 0f, 0f)
            },
            LegacyKerningByUnicode = new Dictionary<ulong, float>
            {
                [((ulong)'A' << 32) | 'B'] = 12f
            },
            DefaultMaterialParams = sdfParams
        };

        var fallbackTmp = new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = "tmp_fallback",
            AssetName = "FallbackTmp",
            PointSize = 32f,
            LineHeight = 40f,
            AscentLine = 32f,
            DescentLine = -8f,
            AtlasWidth = 64,
            AtlasHeight = 64,
            AtlasPadding = 5,
            IsSdf = true,
            AlphaAtlasPages = [alphaFallbackPage],
            SdfDistanceAtlasPages = [sdfFallbackPage],
            GlyphsByUnicode = new Dictionary<uint, UiPreviewTmpGlyphMetric>
            {
                ['F'] = new('F', 10, 16, 16, 32, 32, 24, 24, 2, 24, 28, 1f, AtlasIndex: 0)
            },
            DefaultMaterialParams = sdfParams
        };

        var subMeshTmp = new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = "tmp_sub",
            AssetName = "SubTmp",
            PointSize = 32f,
            LineHeight = 40f,
            AscentLine = 32f,
            DescentLine = -8f,
            AtlasWidth = 64,
            AtlasHeight = 64,
            AtlasPadding = 5,
            IsSdf = true,
            AlphaAtlasPages = [alphaPage0.Copy()],
            SdfDistanceAtlasPages = [sdfPage0.Copy()],
            GlyphsByUnicode = new Dictionary<uint, UiPreviewTmpGlyphMetric>
            {
                ['S'] = new('S', 20, 16, 16, 32, 32, 24, 24, 2, 24, 28, 1f, AtlasIndex: 0)
            },
            DefaultMaterialParams = sdfParams
        };

        var spriteBmp = CreateSolidBitmap(32, 32, new SKColor(0xFF, 0xCC, 0x00, 0xFF));
        var spriteAsset = new UiPreviewTmpSpriteAssetEntry
        {
            ResourceKey = "tmp_sprites",
            AssetName = "Icons",
            SpriteSheetBitmap = spriteBmp,
            GlyphsByIndex = new Dictionary<int, UiPreviewTmpSpriteGlyph>
            {
                [0] = new(0, "star", 0, 0, 0, 32, 32, 24, 24, 0, 24, 24, 1f)
            },
            GlyphsByName = new Dictionary<string, UiPreviewTmpSpriteGlyph>(StringComparer.OrdinalIgnoreCase)
            {
                ["star"] = new(0, "star", 0, 0, 0, 32, 32, 24, 24, 0, 24, 24, 1f)
            }
        };

        resources.AddTmpFont("tmp_main", mainTmp);
        resources.AddTmpFont("tmp_fallback", fallbackTmp);
        resources.AddTmpFont("tmp_sub", subMeshTmp);
        resources.AddTmpSpriteAsset("tmp_sprites", spriteAsset);

        // Rich text <sprite> inside <color=#FF0000><b><size=40>...</size></b></color> must preserve enclosing style for trailing text.
        var tokens = UiCanvasPreviewRenderer.ParseTmpRichTokens(
            "<color=#FF0000><b><size=40>A<sprite name=\"star\">B</size></b></color>",
            richText: true,
            baseBold: false,
            baseItalic: false,
            baseUnderline: false,
            baseStrike: false,
            spriteAsset: spriteAsset);
        Assert.Equal(3, tokens.Count);
        Assert.Equal("A", tokens[0].Span.Text);
        Assert.NotNull(tokens[1].SpriteGlyph);
        Assert.Equal("B", tokens[2].Span.Text);
        Assert.Equal(tokens[0].Span.ColorOverride, tokens[2].Span.ColorOverride);
        Assert.Equal(tokens[0].Span.Bold, tokens[2].Span.Bold);
        Assert.Equal(tokens[0].Span.AbsSize, tokens[2].Span.AbsSize);

        // Single-glyph SDF underlay sign parity test (Skia vs GPU SceneUiPs.dxbc across D3D11 + Vulkan + OpenGL).
        var sdfTestNode = new UiPreviewNode
        {
            GameObjectPathId = 40,
            Name = "SdfUnderlayGlyph",
            Depth = 1,
            Rect = TopLeftRect(20f, 30f, 120f, 100f),
            TmpText = new UiPreviewTmpTextData
            {
                Text = "A",
                Color = new Color(1f, 0f, 0f, 1f),
                FontSize = 64f,
                TmpFontResourceKey = "tmp_main",
                SdfMaterial = sdfParams,
                RichText = true
            }
        };

        // Multi-atlas + fallback + kerning + submesh + sprite node.
        var richTmpNode = new UiPreviewNode
        {
            GameObjectPathId = 41,
            Name = "MultiAtlasTmp",
            Depth = 1,
            Rect = TopLeftRect(10f, 10f, 300f, 80f),
            TmpText = new UiPreviewTmpTextData
            {
                Text = "ABFS<sprite name=\"star\">",
                Color = new Color(1f, 1f, 1f, 1f),
                FontSize = 32f,
                TmpFontResourceKey = "tmp_main",
                SpriteAssetResourceKey = "tmp_sprites",
                EnableKerning = true,
                RichText = true,
                SdfMaterial = sdfParams,
                SubMeshes =
                [
                    new UiPreviewTmpSubMeshData
                    {
                        MaterialName = "SubMat",
                        FontResourceKey = "tmp_sub",
                        SdfMaterial = sdfParams,
                        IsFallbackMaterial = true
                    }
                ]
            }
        };

        // Build sdfDoc before tmpDoc disposes the shared resource bank owning alphaPage0 and sdfPage0.
        var sdfOnlyRes = new UiPreviewResourceBank();
        sdfOnlyRes.AddTmpFont("tmp_main", new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = "tmp_main",
            AssetName = "MainTmp",
            PointSize = 32f,
            LineHeight = 40f,
            AscentLine = 32f,
            DescentLine = -8f,
            AtlasWidth = 64,
            AtlasHeight = 64,
            AtlasPadding = 5,
            IsSdf = true,
            AlphaAtlasPages = [alphaPage0.Copy()],
            SdfDistanceAtlasPages = [sdfPage0.Copy()],
            GlyphsByUnicode = new Dictionary<uint, UiPreviewTmpGlyphMetric>
            {
                ['A'] = new('A', 1, 16, 16, 32, 32, 24, 24, 2, 24, 28, 1f, AtlasIndex: 0)
            },
            DefaultMaterialParams = sdfParams
        });
        using var sdfDoc = UiPreviewDocument.CreateSynthetic(
            "SdfParity",
            [CreateRootCanvasNode(3, "SdfParity", sdfTestNode)],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0 },
            new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f },
            sdfOnlyRes);

        using (var tmpDoc = UiPreviewDocument.CreateSynthetic(
                   "TmpMultiAtlas",
                   [CreateRootCanvasNode(1, "TmpMultiAtlas", richTmpNode)],
                   new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0 },
                   new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f },
                   resources))
        {
            var ortho = Scene3DGpuUiBatchBuilder.BuildOverlayOrthoMatrix(320, 120);
            using var gpuBatches = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([tmpDoc], 320, 120, ortho, NMatrix.Identity, MathF.PI / 3f, 320f / 120f);
            Assert.Contains(gpuBatches.Batches, b => b.TextureKey == "tmp_main#atlas0" && b.ShaderMode == Scene3DUiShaderMode.SdfText);
            Assert.Contains(gpuBatches.Batches, b => b.TextureKey == "tmp_main#atlas1" && b.ShaderMode == Scene3DUiShaderMode.SdfText);
            Assert.Contains(gpuBatches.Batches, b => b.TextureKey == "tmp_fallback#atlas0" && b.ShaderMode == Scene3DUiShaderMode.SdfText);
            Assert.Contains(gpuBatches.Batches, b => b.TextureKey == "tmp_sub#atlas0" && b.ShaderMode == Scene3DUiShaderMode.SdfText);
            Assert.Contains(gpuBatches.Batches, b => b.TextureKey == "tmp_sprites" && b.ShaderMode == Scene3DUiShaderMode.Standard);

            // Kerning check: 'B' on atlas1 must start at advance(28) + kerning(12) past 'A' on atlas0.
            var bA = gpuBatches.Batches.First(b => b.TextureKey == "tmp_main#atlas0");
            var bB = gpuBatches.Batches.First(b => b.TextureKey == "tmp_main#atlas1");
            float minXA = Enumerable.Range(0, bA.IndexCount).Min(k => gpuBatches.Vertices[gpuBatches.Indices[bA.StartIndex + k]].Position.X);
            float minXB = Enumerable.Range(0, bB.IndexCount).Min(k => gpuBatches.Vertices[gpuBatches.Indices[bB.StartIndex + k]].Position.X);
            Assert.True(minXB - minXA > 35f, $"Expected TMP kerning shift (+12px on 28px advance), got delta={minXB - minXA:F2}");

            // Legacy Bitmap Font with Flipped == true and kerning.
            var bmpAtlas = CreateHalfRedHalfBlueBitmap(32, 32);
            var bmpFont = new UiPreviewBitmapFontEntry
            {
                ResourceKey = "bmp_legacy",
                AssetName = "LegacyBmp",
                FontSize = 16f,
                LineSpacing = 20f,
                Ascent = 16f,
                AtlasBitmap = bmpAtlas,
                CharactersByUnicode = new Dictionary<uint, FontCharacterRect>
                {
                    ['L'] = new('L', 0f, 0f, 1f, 1f, 0f, 16f, 24f, -16f, 24f, Flipped: false),
                    ['R'] = new('R', 0f, 0f, 1f, 1f, 0f, 16f, 24f, -16f, 24f, Flipped: true)
                },
                KerningByPair = new Dictionary<ulong, float>
                {
                    [((ulong)'L' << 32) | 'R'] = 6f
                }
            };
            var legacyRes = new UiPreviewResourceBank();
            legacyRes.AddBitmapFont("bmp_legacy", bmpFont);
            var legacyNode = new UiPreviewNode
            {
                GameObjectPathId = 50,
                Name = "LegacyFontNode",
                Depth = 1,
                Rect = TopLeftRect(10f, 10f, 140f, 40f),
                LegacyText = new UiPreviewTextData
                {
                    Text = "LR",
                    Color = new Color(1f, 1f, 1f, 1f),
                    FontSize = 16,
                    BitmapFontResourceKey = "bmp_legacy"
                }
            };
            using var legacyDoc = UiPreviewDocument.CreateSynthetic(
                "LegacyFont",
                [CreateRootCanvasNode(2, "LegacyFont", legacyNode)],
                new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0 },
                new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f },
                legacyRes);

            using var legacySk = RenderExactCanvas(legacyDoc, 140, 60);
            var orthoLegacy = Scene3DGpuUiBatchBuilder.BuildOverlayOrthoMatrix(140, 60);
            using var legacyGpu = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([legacyDoc], 140, 60, orthoLegacy, NMatrix.Identity, MathF.PI / 3f, 140f / 60f);
            var legacyBatch = Assert.Single(legacyGpu.Batches);
            Assert.Equal(12, legacyBatch.IndexCount);

            // Second quad ('R') must stay inside expected dstRect [40..64, 10..26] (24 advance + 6 kerning = 30px from x=10).
            float rMinX = Enumerable.Range(6, 6).Min(k => legacyGpu.Vertices[legacyGpu.Indices[legacyBatch.StartIndex + k]].Position.X);
            float rMaxX = Enumerable.Range(6, 6).Max(k => legacyGpu.Vertices[legacyGpu.Indices[legacyBatch.StartIndex + k]].Position.X);
            float rMinY = Enumerable.Range(6, 6).Min(k => legacyGpu.Vertices[legacyGpu.Indices[legacyBatch.StartIndex + k]].Position.Y);
            float rMaxY = Enumerable.Range(6, 6).Max(k => legacyGpu.Vertices[legacyGpu.Indices[legacyBatch.StartIndex + k]].Position.Y);
            Assert.Equal(40f, rMinX, 1);
            Assert.Equal(64f, rMaxX, 1);
            Assert.True(rMinY >= 9.5f && rMaxY <= 26.5f, $"Flipped glyph quad escaped dstRect Y bounds: [{rMinY:F1}, {rMaxY:F1}]");

            // Confirm Skia drew visible pixels inside the flipped glyph dstRect too.
            int litFlipped = 0;
            for (int y = 11; y < 25; y++)
            {
                for (int x = 41; x < 63; x++)
                {
                    var px = legacySk.GetPixel(x, y);
                    if (px.Red > 150 || px.Blue > 150) litFlipped++;
                }
            }
            Assert.True(litFlipped > 50, $"Expected visible flipped legacy glyph pixels in Skia dstRect, got {litFlipped}.");
        }

        // SDF underlay sign parity between Skia and GPU SceneUiPs.dxbc across D3D11 + Vulkan + OpenGL.
        using var skSdfBmp = RenderExactCanvas(sdfDoc, 160, 140);
        float skFaceY = ComputeColorCentroidY(skSdfBmp, static (r, g, b) => r > 150 && g < 80);
        float skUnderlayY = ComputeColorCentroidY(skSdfBmp, static (r, g, b) => g > 120 && r < 80);
        float skDeltaSign = skUnderlayY - skFaceY;
        Assert.True(MathF.Abs(skDeltaSign) > 0.5f, $"Expected measurable Skia SDF underlay offset, faceY={skFaceY:F2}, underY={skUnderlayY:F2}");

        var viewRh = NMatrix.CreateLookAt(NVec3.Zero, NVec3.UnitZ, NVec3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 160f / 140f, 0.1f, 100f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, NVec3.Zero);
        var orthoSdf = Scene3DGpuUiBatchBuilder.BuildOverlayOrthoMatrix(160, 140);
        using var sdfGpuBatches = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([sdfDoc], 160, 140, orthoSdf, view, MathF.PI / 3f, 160f / 140f);
        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.SetGpuUiBatches(sdfGpuBatches);
            var frame = renderer.Render(
                [], view, proj, eye, 160, 140, 0f, CancellationToken.None,
                new Scene3DShaderRenderOptions(EnableShadows: false, EnableSkybox: false, EnableFog: false, RequireCpuReadback: true, UnifiedMode: true));
            renderer.SetGpuUiBatches(null);
            float gpuFaceY = ComputeColorCentroidY(frame.RgbaPixels, 160, 140, static (r, g, b) => r > 150 && g < 80);
            float gpuUnderlayY = ComputeColorCentroidY(frame.RgbaPixels, 160, 140, static (r, g, b) => g > 120 && r < 80);
            float gpuDeltaSign = gpuUnderlayY - gpuFaceY;
            Assert.True(MathF.Abs(gpuDeltaSign) > 0.5f && MathF.Sign(gpuDeltaSign) == MathF.Sign(skDeltaSign),
                $"[{backend.Kind}] SDF underlay Y sign mismatch: skia={skDeltaSign:F2}, gpu={gpuDeltaSign:F2}");
        }
    }

    [Fact]
    public void UiToolkit_SelectorSpecificityPseudoClassRejectionFlexboxOverflowAndPanelSettings_SkiaAndGpu()
    {
        const string uxml = """
            <UXML>
              <VisualElement name="row" class="container">
                <VisualElement name="a" class="box" />
                <VisualElement name="b" class="box" style="max-width: 60px; background-color: #0000ff;" />
                <VisualElement name="c" class="box" />
              </VisualElement>
              <VisualElement name="clipper" class="clip">
                <VisualElement name="child" />
              </VisualElement>
            </UXML>
            """;

        const string uss = """
            VisualElement { background-color: #202020; }
            .box { flex-grow: 1; height: 40px; min-width: 20px; background-color: #ff0000; }
            .box:hover { background-color: #00ff00; }
            .box:active { background-color: #ffff00; }
            #a { background-color: #00cc00; }
            .container { flex-direction: row; justify-content: flex-start; align-items: center; width: 200px; height: 80px; }
            .clip { width: 80px; height: 50px; overflow: hidden; background-color: #101010; }
            #child { width: 160px; height: 100px; background-color: #ff00ff; }
            """;

        var sheet = Scene3DUiToolkitLayoutRenderer.ParseRawUss(uss, "TestUss");
        var ps = new UiToolkitPanelSettingsData
        {
            Name = "HudPanel",
            ScaleMode = UiToolkitScaleMode.ScaleWithScreenSize,
            ReferenceResolution = new NVec2(400f, 300f),
            ScreenMatchMode = 0,
            Match = 0f,
            SortingOrder = 42f
        };

        var doc = Scene3DUiToolkitLayoutRenderer.LoadFromRawUxml(uxml, [sheet], ps, "ToolkitTest", viewportWidth: 800, viewportHeight: 600);
        Assert.Equal(2.0f, doc.ScaleFactor, 4);
        Assert.Equal(400f, doc.LogicalWidth, 3);
        Assert.Equal(300f, doc.LogicalHeight, 3);
        Assert.Equal(42, doc.SortingOrder);

        var row = FindElement(doc.RootElement, "row");
        var boxA = FindElement(doc.RootElement, "a");
        var boxB = FindElement(doc.RootElement, "b");
        var boxC = FindElement(doc.RootElement, "c");
        var clipper = FindElement(doc.RootElement, "clipper");
        var child = FindElement(doc.RootElement, "child");

        Assert.Equal(UiToolkitFlexDirection.Row, row.Style.FlexDirection);
        Assert.Equal(UiToolkitAlign.Center, row.Style.AlignItems);
        Assert.True(boxB.LayoutRect.Width <= 60.1f, $"Expected max-width clamp <= 60px, got {boxB.LayoutRect.Width:F2}");
        Assert.True(boxA.LayoutRect.Width > 65f && boxC.LayoutRect.Width > 65f);
        Assert.Equal(boxA.LayoutRect.Width, boxC.LayoutRect.Width, 1);

        // #a specificity overrides .box; pseudo-classes :hover / :active must not apply at rest on #c.
        Assert.True(boxA.Style.BackgroundColor.Y > 0.7f && boxA.Style.BackgroundColor.X < 0.1f);
        Assert.True(boxC.Style.BackgroundColor.X > 0.9f && boxC.Style.BackgroundColor.Y < 0.1f);
        Assert.True(boxB.Style.BackgroundColor.Z > 0.9f); // inline style overrides class
        Assert.True(clipper.Style.OverflowHidden);
        Assert.NotNull(child.ClipRect);

        using var skBmp = Scene3DUiToolkitLayoutRenderer.RenderToBitmap(doc, 800, 600);
        // Box #a center (logical x=35, y=40 -> physical 70, 80) is green; box #c center is red.
        var pxA = skBmp.GetPixel((int)(boxA.LayoutRect.MidX * 2f), (int)(boxA.LayoutRect.MidY * 2f));
        var pxC = skBmp.GetPixel((int)(boxC.LayoutRect.MidX * 2f), (int)(boxC.LayoutRect.MidY * 2f));
        Assert.True(pxA.Green > 180 && pxA.Red < 50, $"Expected #a green from ID specificity, got {pxA}");
        Assert.True(pxC.Red > 200 && pxC.Green < 50, $"Expected #c red (no :hover/:active at rest), got {pxC}");

        // Child inside overflow:hidden clipper is clipped beyond clipper bounds.
        var clippedOutPx = skBmp.GetPixel((int)((clipper.LayoutRect.Right + 20f) * 2f), (int)(clipper.LayoutRect.MidY * 2f));
        Assert.True(clippedOutPx.Red < 60 && clippedOutPx.Blue < 70, $"Expected overflow child clipped in Skia, got {clippedOutPx}");

        using var overlayBatches = Scene3DUiToolkitLayoutRenderer.BuildGpuBatches(doc, 800, 600);
        Assert.NotEmpty(overlayBatches.Batches);
        Assert.All(overlayBatches.Batches, b =>
        {
            Assert.Equal(Scene3DUiCanvasBucket.UiToolkitOverlay, b.Bucket);
            Assert.Equal(42, b.SortingOrder);
        });
        Assert.Contains(overlayBatches.Batches, b => b.Constants.MaskSoftness.Z > 0.5f);

        // Verify TargetTexturePathId routes to UiToolkitTargetTexture bucket.
        var rtDoc = Scene3DUiToolkitLayoutRenderer.LoadFromRawUxml(
            uxml, [sheet],
            new UiToolkitPanelSettingsData { Name = "RtPanel", ScaleMode = UiToolkitScaleMode.ConstantPixelSize, Scale = 1f, TargetTexturePathId = 999L, SortingOrder = 7f },
            "ToolkitRt", 400, 300);
        using var rtBatches = Scene3DUiToolkitLayoutRenderer.BuildGpuBatches(rtDoc, 400, 300);
        Assert.NotEmpty(rtBatches.Batches);
        Assert.All(rtBatches.Batches, b => Assert.Equal(Scene3DUiCanvasBucket.UiToolkitTargetTexture, b.Bucket));
    }

    [Fact]
    public void UnifiedCompositionOrder_StagesACDEF_DepthPostFxSortingOrderMaskAndRectMask2D_AllBackends()
    {
        const int width = 256;
        const int height = 160;
        var eyeRh = new NVec3(0f, 0f, -1f);
        var viewRh = NMatrix.CreateLookAt(eyeRh, new NVec3(0f, 0f, 5f), NVec3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, (float)width / height, 0.1f, 50f);
        var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var viewProj = view * proj;

        // Screen-space camera white quad positioned clear of 3D geometry and deep corner vignette so green ColorFilter + vignette are both measurable.
        var camCanvasNode = new UiPreviewNode
        {
            GameObjectPathId = 1001,
            Name = "CamPostFxQuad",
            Depth = 1,
            Rect = TopLeftRect(158f, 36f, 26f, 22f),
            Image = new UiPreviewImageData { Color = new Color(1f, 1f, 1f, 1f) }
        };
        using var camDoc = UiPreviewDocument.CreateSynthetic(
            "CamCanvas",
            [CreateRootCanvasNode(1000, "CamCanvas", camCanvasNode)],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 1, PlaneDistance = 5f, SortingOrder = 0 },
            new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f });

        // WorldSpace magenta quad at z = 4.0 spanning behind closer red occluder (z = 2.0) and in front of farther blue wall (z = 8.0).
        var worldCanvasNode = new UiPreviewNode
        {
            GameObjectPathId = 2001,
            Name = "WorldMagentaQuad",
            Depth = 0,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(3.6f, 1.4f),
                Pivot = new Vector2(0.5f, 0.5f),
                LocalPosition = new Vector3(0f, 0f, 4.0f),
                LocalRotation = new Quaternion(0f, 0f, 0f, 1f),
                LocalScale = Vector3.One
            },
            Children =
            {
                new UiPreviewNode
                {
                    GameObjectPathId = 2002,
                    Name = "WorldFill",
                    Depth = 1,
                    Rect = FullStretchRect(),
                    Image = new UiPreviewImageData { Color = new Color(1f, 0f, 1f, 1f) }
                }
            }
        };
        using var worldDoc = UiPreviewDocument.CreateSynthetic(
            "WorldCanvas",
            [worldCanvasNode],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 2, SortingOrder = 0 });

        var overlayRes = new UiPreviewResourceBank();
        overlayRes.AddBitmap("circle_mask", CreateCircleMaskBitmap(40));
        // Overlay canvas (SortingOrder = 10): crisp white corner swatch + Mask yellow swatch + RectMask2D cyan swatch + overlap swatch.
        var overlayNodes = new[]
        {
            // Corner white swatch: must stay bright white despite red 3D backdrop, green ColorFilter, and vignette!
            new UiPreviewNode
            {
                GameObjectPathId = 3001,
                Name = "CrispOverlayWhite",
                Depth = 1,
                Rect = TopLeftRect(4f, 4f, 36f, 36f),
                Image = new UiPreviewImageData { Color = new Color(1f, 1f, 1f, 1f) }
            },
            // Masked yellow quad (stencil clip): center yellow, outer corner untouched.
            new UiPreviewNode
            {
                GameObjectPathId = 3002,
                Name = "OverlayStencilMask",
                Depth = 1,
                Rect = TopLeftRect(190f, 6f, 44f, 44f),
                Mask = new UiPreviewMaskData { IsRectMask2D = false, ShowMaskGraphic = false },
                Image = new UiPreviewImageData { Color = new Color(1f, 1f, 1f, 1f), ResourceKey = "circle_mask" },
                Children =
                {
                    new UiPreviewNode
                    {
                        GameObjectPathId = 3003,
                        Name = "MaskedYellow",
                        Depth = 2,
                        Rect = FullStretchRect(),
                        Image = new UiPreviewImageData { Color = new Color(1f, 1f, 0f, 1f) }
                    }
                }
            },
            // RectMask2D cyan quad with 10px padding: inside cyan, outside padding dark.
            new UiPreviewNode
            {
                GameObjectPathId = 3004,
                Name = "OverlayRectMask",
                Depth = 1,
                Rect = TopLeftRect(190f, 62f, 52f, 52f),
                Mask = new UiPreviewMaskData { IsRectMask2D = true, Padding = new Vector4(10f, 10f, 10f, 10f) },
                Children =
                {
                    new UiPreviewNode
                    {
                        GameObjectPathId = 3005,
                        Name = "ClippedCyan",
                        Depth = 2,
                        Rect = FullStretchRect(),
                        Image = new UiPreviewImageData { Color = new Color(0f, 1f, 1f, 1f) }
                    }
                }
            },
            // SortingOrder overlap swatch (orange).
            new UiPreviewNode
            {
                GameObjectPathId = 3006,
                Name = "OverlayOrderOrange",
                Depth = 1,
                Rect = TopLeftRect(100f, 120f, 44f, 32f),
                Image = new UiPreviewImageData { Color = new Color(1f, 0.5f, 0f, 1f) }
            }
        };
        using var overlayDoc = UiPreviewDocument.CreateSynthetic(
            "OverlayCanvas",
            [CreateRootCanvasNode(3000, "OverlayCanvas", overlayNodes)],
            new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0, SortingOrder = 10 },
            new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 0, ScaleFactor = 1f },
            overlayRes);

        const string uitkOverlapUxml = "<UXML><VisualElement name=\"panel\" /></UXML>";
        const string uitkOverlapUss = "#panel { position: absolute; left: 100px; top: 120px; width: 44px; height: 32px; background-color: #0044ff; }";
        var uitkSheet = Scene3DUiToolkitLayoutRenderer.ParseRawUss(uitkOverlapUss, "OrderUss");
        var uitkBelow = Scene3DUiToolkitLayoutRenderer.LoadFromRawUxml(
            uitkOverlapUxml, [uitkSheet],
            new UiToolkitPanelSettingsData { Name = "Below", ScaleMode = UiToolkitScaleMode.ConstantPixelSize, Scale = 1f, SortingOrder = 5f },
            "UitkBelow", width, height);
        var uitkAbove = Scene3DUiToolkitLayoutRenderer.LoadFromRawUxml(
            uitkOverlapUxml, [uitkSheet],
            new UiToolkitPanelSettingsData { Name = "Above", ScaleMode = UiToolkitScaleMode.ConstantPixelSize, Scale = 1f, SortingOrder = 20f },
            "UitkAbove", width, height);

        // GPU particle batch (bright yellow quad at right-lower world region, z = 4.5).
        var particleSet = BuildSingleQuadParticleBatch(center: new NVec3(1.5f, -1.25f, 4.5f), halfSize: 0.45f, color: new NVec4(1f, 0.9f, 0.1f, 1f));

        // Stage E post-FX: green ColorFilter + vignette + ACES tonemapping.
        var grading = new Scene3DCameraGrading(uint.MaxValue, null);
        var volume = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 0f, Colliders: null,
            PostExposure: 0f, Contrast: 0f, Saturation: 0f, Tonemapping: Scene3DTonemapping.Aces)
        {
            ColorFilter = new NVec3(0.65f, 1.0f, 0.65f),
            Vignette = new Scene3DUrpVignetteOverride(Enabled: true, ColorLinear: NVec3.Zero, Center: new NVec2(0.5f, 0.5f), Intensity: 0.65f, Smoothness: 0.4f, Rounded: false)
        };
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: true, grading, [volume])
        };
        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NVec3.Normalize(new NVec3(0.2f, 0.8f, -0.5f)),
            KeyLightColor: NVec3.One,
            FillLightDirection: -NVec3.UnitY,
            FillLightColor: NVec3.Zero,
            AmbientColor: new NVec3(0.1f, 0.1f, 0.1f),
            UsingSceneLights: false,
            SummaryText: "CompositionTest")
        {
            Environment = env
        };

        var quadVerts = new float[]
        {
            -1f, -1f, 0f,  0f, 0f, -1f,  0f, 0f,
             1f, -1f, 0f,  0f, 0f, -1f,  1f, 0f,
             1f,  1f, 0f,  0f, 0f, -1f,  1f, 1f,
            -1f,  1f, 0f,  0f, 0f, -1f,  0f, 1f
        };
        var quadIndices = new[] { 0, 1, 2, 0, 2, 3 };

        var draws = new[]
        {
            // Farther blue opaque wall (z = 8.0) covering viewport.
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(12f, 8f, 1f) * NMatrix.CreateTranslation(0f, 0f, 8.0f),
                ViewDepth: 9f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Closer red opaque occluder (z = 2.0) covering left half of WorldSpace magenta quad.
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.9f, 1.5f, 1f) * NMatrix.CreateTranslation(-0.9f, 0f, 2.0f),
                ViewDepth: 3f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0),
            // Transparent 3D green quad (z = 5.0) positioned over upper-middle region above WorldSpace quad.
            new Scene3DShaderDraw(2, MaterialKey: 3, MeshKey: 1,
                WorldUnity: NMatrix.CreateScale(0.9f, 0.45f, 1f) * NMatrix.CreateTranslation(0.2f, 1.25f, 5.0f),
                ViewDepth: 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };

        var renderOptions = new Scene3DShaderRenderOptions(
            EnableShadows: false, EnableSkybox: false, EnableFog: false, RequireCpuReadback: true, UnifiedMode: true);

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMesh(1, quadVerts, quadIndices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NVec4(0.05f, 0.1f, 0.95f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), IsUnlit: true, IsDoubleSided: true));
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NVec4(0.95f, 0.02f, 0.02f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), IsUnlit: true, IsDoubleSided: true));
            renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(new NVec4(0.05f, 0.95f, 0.1f, 0.55f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), AlphaMode: 2, RenderQueue: 3000, IsUnlit: true, IsDoubleSided: true));
            renderer.SetGpuParticleBatches(particleSet);

            var (occX, occY) = ProjectToPixel(new NVec3(-0.9f, 0f, 2.0f), viewProj, width, height);
            var (worldUiX, worldUiY) = ProjectToPixel(new NVec3(0.9f, 0f, 4.0f), viewProj, width, height);
            var (transX, transY) = ProjectToPixel(new NVec3(0.2f, 1.25f, 5.0f), viewProj, width, height);
            var (partX, partY) = ProjectToPixel(new NVec3(1.5f, -1.25f, 4.5f), viewProj, width, height);

            // First pass: Overlay Canvas (10) > UI Toolkit panel (5) => overlap must be orange.
            using (var batchesBelow = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([worldDoc, camDoc, overlayDoc], width, height, viewProj, view, MathF.PI / 3f, (float)width / height))
            {
                Scene3DGpuUiBatchBuilder.AppendUiToolkitDocument(batchesBelow, uitkBelow, width, height);
                renderer.SetGpuUiBatches(batchesBelow);

                var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, renderOptions, lighting, 0.1f, 50f);
                Assert.Equal(width * height * 4, frame.RgbaPixels.Length);

                // Closer red occluder must occlude WorldSpace magenta quad.
                var occludedPx = ReadRgba(frame.RgbaPixels, width, occX, occY);
                Assert.True(occludedPx.R > occludedPx.G + 40 && occludedPx.R > occludedPx.B + 60,
                    $"[{backend.Kind}] Closer opaque red must occlude WorldSpace magenta quad at ({occX},{occY}), got {occludedPx}");

                // Farther blue wall must be covered by WorldSpace magenta quad (both R and B present, G suppressed).
                var worldUiPx = ReadRgba(frame.RgbaPixels, width, worldUiX, worldUiY);
                Assert.True(worldUiPx.R > 60 && worldUiPx.B > 60 && worldUiPx.G < 40,
                    $"[{backend.Kind}] WorldSpace magenta quad must draw in front of far blue wall at ({worldUiX},{worldUiY}), got {worldUiPx}");

                // ScreenSpaceCamera white patch must be tinted strongly green by Stage E post-FX.
                var camUiPx = ReadRgba(frame.RgbaPixels, width, 171, 47);
                Assert.True(camUiPx.G > camUiPx.R + 40 && camUiPx.G > camUiPx.B + 40,
                    $"[{backend.Kind}] ScreenSpaceCamera Canvas must participate in green ColorFilter post-FX, got {camUiPx}");

                // Transparent 3D green quad blends over far blue wall.
                var transPx = ReadRgba(frame.RgbaPixels, width, transX, transY);
                Assert.True(transPx.G > 80, $"[{backend.Kind}] Expected green transparent 3D quad contribution at ({transX},{transY}), got {transPx}");

                // GPU Particle quad renders visibly in Stage C.
                var partPx = ReadRgba(frame.RgbaPixels, width, partX, partY);
                Assert.True(partPx.G > 120, $"[{backend.Kind}] Expected GPU particle visible in Stage C at ({partX},{partY}), got {partPx}");

                // Stage F ScreenSpaceOverlay white corner swatch must be crisp white (no depth cull, no green filter, no vignette).
                var overlayWhite = ReadRgba(frame.RgbaPixels, width, 20, 20);
                Assert.True(overlayWhite.R > 235 && overlayWhite.G > 235 && overlayWhite.B > 235,
                    $"[{backend.Kind}] Overlay Canvas must bypass depth & post-FX, got {overlayWhite}");

                // Overlay stencil Mask clips yellow circle: inside (212, 28) is yellow, outside corner (193, 9) is NOT yellow.
                var maskIn = ReadRgba(frame.RgbaPixels, width, 212, 28);
                var maskOut = ReadRgba(frame.RgbaPixels, width, 193, 9);
                Assert.True(maskIn.R > 220 && maskIn.G > 220 && maskIn.B < 40, $"[{backend.Kind}] Expected yellow inside GPU stencil Mask, got {maskIn}");
                Assert.False(maskOut.R > 200 && maskOut.G > 200 && maskOut.B < 60, $"[{backend.Kind}] Stencil Mask leaked outside circle at corner, got {maskOut}");

                // Overlay RectMask2D clips cyan inside 10px padding: inside (216, 88) is cyan, outside padding (195, 67) is NOT cyan.
                var rmIn = ReadRgba(frame.RgbaPixels, width, 216, 88);
                var rmOut = ReadRgba(frame.RgbaPixels, width, 195, 67);
                Assert.True(rmIn.G > 220 && rmIn.B > 220 && rmIn.R < 40, $"[{backend.Kind}] Expected cyan inside GPU RectMask2D, got {rmIn}");
                Assert.False(rmOut.G > 200 && rmOut.B > 200 && rmOut.R < 60, $"[{backend.Kind}] RectMask2D leaked into padding border, got {rmOut}");

                // SortingOrder 10 (orange Canvas) > 5 (blue UI Toolkit) => overlap pixel (122, 136) must be orange.
                var overlapBelow = ReadRgba(frame.RgbaPixels, width, 122, 136);
                Assert.True(overlapBelow.R > 210 && overlapBelow.G > 90 && overlapBelow.B < 50,
                    $"[{backend.Kind}] Expected Overlay Canvas (SortingOrder=10) over UI Toolkit (5) orange, got {overlapBelow}");

                renderer.SetGpuUiBatches(null);
            }

            // Second pass: UI Toolkit panel (20) > Overlay Canvas (10) => overlap pixel must be blue.
            using (var batchesAbove = Scene3DGpuUiBatchBuilder.BuildFromCanvasDocuments([worldDoc, camDoc, overlayDoc], width, height, viewProj, view, MathF.PI / 3f, (float)width / height))
            {
                Scene3DGpuUiBatchBuilder.AppendUiToolkitDocument(batchesAbove, uitkAbove, width, height);
                renderer.SetGpuUiBatches(batchesAbove);

                var frameAbove = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, renderOptions, lighting, 0.1f, 50f);
                var overlapAbove = ReadRgba(frameAbove.RgbaPixels, width, 122, 136);
                Assert.True(overlapAbove.B > 210 && overlapAbove.R < 50,
                    $"[{backend.Kind}] Expected UI Toolkit (SortingOrder=20) over Overlay Canvas (10) blue, got {overlapAbove}");

                renderer.SetGpuUiBatches(null);
            }
            renderer.SetGpuParticleBatches(null);
        }
    }

    private static Scene3DGpuParticleBatchSet BuildSingleQuadParticleBatch(NVec3 center, float halfSize, NVec4 color)
    {
        var set = new Scene3DGpuParticleBatchSet();
        var nrm = new NVec3(0f, 0f, -1f);
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = center + new NVec3(-halfSize, -halfSize, 0f), Normal = nrm, Color = color, Uv0 = new NVec2(0f, 0f), Uv1 = new NVec2(0f, 0f) });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = center + new NVec3(halfSize, -halfSize, 0f), Normal = nrm, Color = color, Uv0 = new NVec2(1f, 0f), Uv1 = new NVec2(1f, 0f) });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = center + new NVec3(halfSize, halfSize, 0f), Normal = nrm, Color = color, Uv0 = new NVec2(1f, 1f), Uv1 = new NVec2(1f, 1f) });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = center + new NVec3(-halfSize, halfSize, 0f), Normal = nrm, Color = color, Uv0 = new NVec2(0f, 1f), Uv1 = new NVec2(0f, 1f) });
        set.Indices.AddRange([0, 1, 2, 0, 2, 3]);
        set.Batches.Add(new Scene3DGpuParticleBatch
        {
            StartIndex = 0,
            IndexCount = 6,
            BlendMode = ParticleBlendMode.AlphaBlend,
            RenderQueue = 3000,
            CameraDistanceSquared = 30f,
            DepthTestEnabled = true,
            DepthWriteEnabled = false
        });
        return set;
    }

    private static SKBitmap RenderExactCanvas(UiPreviewDocument doc, int width, int height)
    {
        var options = new UiRenderOptions
        {
            ScreenWidth = width,
            ScreenHeight = height,
            Zoom = 1f,
            ShowBounds = false,
            ShowAnchors = false,
            Backdrop = UiBackdropMode.Dark,
            DrawCanvasFrame = false,
            DrawResolutionBadge = false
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
        foreach (var c in children) root.Children.Add(c);
        return root;
    }

    private static UiPreviewRectData TopLeftRect(float x, float y, float w, float h) => new()
    {
        AnchorMin = new Vector2(0f, 1f),
        AnchorMax = new Vector2(0f, 1f),
        AnchoredPosition = new Vector2(x, -y),
        SizeDelta = new Vector2(w, h),
        Pivot = new Vector2(0f, 1f)
    };

    private static UiPreviewRectData FullStretchRect() => new()
    {
        AnchorMin = Vector2.Zero,
        AnchorMax = new Vector2(1f, 1f),
        AnchoredPosition = Vector2.Zero,
        SizeDelta = Vector2.Zero,
        Pivot = new Vector2(0.5f, 0.5f)
    };

    private static SKBitmap CreateSolidBitmap(int w, int h, SKColor color)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var c = new SKCanvas(bmp);
        c.Clear(color);
        return bmp;
    }

    private static SKBitmap CreateCircleMaskBitmap(int size)
    {
        var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.Transparent);
        using var p = new SKPaint { Color = SKColors.White, IsAntialias = false, Style = SKPaintStyle.Fill };
        c.DrawCircle(size * 0.5f, size * 0.5f, size * 0.45f, p);
        return bmp;
    }

    private static SKBitmap CreateHalfRedHalfBlueBitmap(int w, int h)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var c = new SKCanvas(bmp);
        using var p = new SKPaint { Style = SKPaintStyle.Fill };
        p.Color = SKColors.Red;
        c.DrawRect(0, 0, w * 0.5f, h, p);
        p.Color = SKColors.Blue;
        c.DrawRect(w * 0.5f, 0, w * 0.5f, h, p);
        return bmp;
    }

    private static SKBitmap CreateSdfSquareAtlas(int w, int h, int boxX, int boxY, int boxW, int boxH)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        float cx = boxX + boxW * 0.5f;
        float cy = boxY + boxH * 0.5f;
        float hx = boxW * 0.3f;
        float hy = boxH * 0.3f;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float dx = MathF.Abs(x - cx) - hx;
                float dy = MathF.Abs(y - cy) - hy;
                float outside = MathF.Sqrt(MathF.Max(dx, 0f) * MathF.Max(dx, 0f) + MathF.Max(dy, 0f) * MathF.Max(dy, 0f));
                float inside = MathF.Min(MathF.Max(dx, dy), 0f);
                float signedDist = outside + inside;
                byte d = (byte)Math.Clamp(MathF.Round((0.5f - signedDist / 16f) * 255f), 0f, 255f);
                bmp.SetPixel(x, y, new SKColor(d, d, d, d));
            }
        }
        return bmp;
    }

    private static float ComputeColorCentroidY(SKBitmap bmp, Func<byte, byte, byte, bool> predicate)
    {
        double sumY = 0;
        long count = 0;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (predicate(px.Red, px.Green, px.Blue))
                {
                    sumY += y;
                    count++;
                }
            }
        }
        return count > 0 ? (float)(sumY / count) : float.NaN;
    }

    private static float ComputeColorCentroidY(byte[] rgba, int width, int height, Func<byte, byte, byte, bool> predicate)
    {
        double sumY = 0;
        long count = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                if (predicate(rgba[o], rgba[o + 1], rgba[o + 2]))
                {
                    sumY += y;
                    count++;
                }
            }
        }
        return count > 0 ? (float)(sumY / count) : float.NaN;
    }

    private static (int X, int Y) ProjectToPixel(NVec3 worldPos, NMatrix viewProj, int width, int height)
    {
        var clip = NVec4.Transform(new NVec4(worldPos, 1f), viewProj);
        float invW = 1f / clip.W;
        float ndcX = clip.X * invW;
        float ndcY = clip.Y * invW;
        int px = Math.Clamp((int)MathF.Round((ndcX * 0.5f + 0.5f) * (width - 1)), 0, width - 1);
        int py = Math.Clamp((int)MathF.Round((0.5f - ndcY * 0.5f) * (height - 1)), 0, height - 1);
        return (px, py);
    }

    private static (byte R, byte G, byte B, byte A) ReadRgba(byte[] rgba, int width, int x, int y)
    {
        int o = (y * width + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    private static UiToolkitElementNode FindElement(UiToolkitElementNode root, string name)
    {
        if (string.Equals(root.Name, name, StringComparison.Ordinal))
        {
            return root;
        }
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (TryFindElement(root.Children[i], name) is { } found)
            {
                return found;
            }
        }
        throw new InvalidOperationException($"Element '{name}' not found.");
    }

    private static UiToolkitElementNode? TryFindElement(UiToolkitElementNode node, string name)
    {
        if (string.Equals(node.Name, name, StringComparison.Ordinal))
        {
            return node;
        }
        for (int i = 0; i < node.Children.Count; i++)
        {
            var found = TryFindElement(node.Children[i], name);
            if (found != null) return found;
        }
        return null;
    }
}
