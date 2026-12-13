#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using Xunit;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UiCanvasAndParticlePreviewTests
{
    [Fact]
    public void UiCanvasRenderer_ComputesUnityRectTransformLayoutAndRendersImagesMasksAndText()
    {
        var resources = new UiPreviewResourceBank();

        // Create a 32x32 opaque white sprite for 9-slice testing
        var spriteBmp = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(spriteBmp))
        {
            c.Clear(SKColors.White);
        }
        resources.AddBitmap("spr_panel", spriteBmp);

        // Create a synthetic TMP SDF glyph atlas with glyph 'A' (65) as a solid SDF disc inside [0..32, 0..32]
        var sdfAtlas = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                float dx = x - 16f;
                float dy = y - 48f; // bottom-left Y=16 in Unity corresponds to top-down Y=48
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                byte sdf = (byte)Math.Clamp((int)MathF.Round((0.5f + (10f - dist) * 0.04f) * 255f), 0, 255);
                sdfAtlas.SetPixel(x, y, new SKColor(255, 255, 255, sdf));
            }
        }
        var decodedTmpAtlas = UiCanvasPreviewBuilder.ConvertTmpAtlasToAlphaBitmap(sdfAtlas, isSdf: true);
        sdfAtlas.Dispose();

        var tmpFont = new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = "tmp_test",
            FamilyName = "SyntheticSDF",
            PointSize = 32f,
            LineHeight = 36f,
            AscentLine = 28f,
            DescentLine = -8f,
            AtlasWidth = 64,
            AtlasHeight = 64,
            AtlasPadding = 4,
            IsSdf = true,
            AlphaAtlasBitmap = decodedTmpAtlas,
            GlyphsByUnicode = new Dictionary<uint, UiPreviewTmpGlyphMetric>
            {
                ['A'] = new UiPreviewTmpGlyphMetric(
                    Unicode: 'A',
                    GlyphIndex: 1,
                    AtlasX: 4f,
                    AtlasY: 4f,
                    AtlasWidth: 24f,
                    AtlasHeight: 24f,
                    Width: 24f,
                    Height: 24f,
                    HorizontalBearingX: 2f,
                    HorizontalBearingY: 22f,
                    HorizontalAdvance: 26f,
                    Scale: 1f,
                    AtlasIndex: 0)
            }
        };
        resources.AddTmpFont("tmp_test", tmpFont);

        var bgPanel = new UiPreviewNode
        {
            GameObjectPathId = 10,
            Name = "PanelBg",
            HierarchyPath = "Canvas/PanelBg",
            Depth = 1,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 0f),
                AnchorMax = new Vector2(1f, 1f),
                AnchoredPosition = Vector2.Zero,
                SizeDelta = new Vector2(-100f, -100f),
                Pivot = new Vector2(0.5f, 0.5f)
            },
            Image = new UiPreviewImageData
            {
                Color = new Color(0.15f, 0.45f, 0.85f, 1f),
                ResourceKey = "spr_panel",
                SpriteName = "PanelSlice",
                SpriteBorder = new Vector4(6f, 6f, 6f, 6f),
                ImageType = 1, // Sliced
                FillCenter = true
            }
        };

        var maskHost = new UiPreviewNode
        {
            GameObjectPathId = 20,
            Name = "ClipBox",
            HierarchyPath = "Canvas/PanelBg/ClipBox",
            Depth = 2,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 1f),
                AnchorMax = new Vector2(0f, 1f),
                AnchoredPosition = new Vector2(50f, -50f),
                SizeDelta = new Vector2(200f, 100f),
                Pivot = new Vector2(0f, 1f)
            },
            Mask = new UiPreviewMaskData { IsRectMask2D = true, ShowMaskGraphic = true }
        };

        // Child wider than maskHost — pixels to the right of ClipBox must be clipped!
        var clippedBar = new UiPreviewNode
        {
            GameObjectPathId = 21,
            Name = "WideBar",
            HierarchyPath = "Canvas/PanelBg/ClipBox/WideBar",
            Depth = 3,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0f, 0.5f),
                AnchorMax = new Vector2(0f, 0.5f),
                AnchoredPosition = new Vector2(0f, 0f),
                SizeDelta = new Vector2(500f, 80f),
                Pivot = new Vector2(0f, 0.5f)
            },
            Image = new UiPreviewImageData
            {
                Color = new Color(0.95f, 0.15f, 0.15f, 1f),
                ImageType = 0
            }
        };
        maskHost.Children.Add(clippedBar);

        var tmpLabel = new UiPreviewNode
        {
            GameObjectPathId = 30,
            Name = "TitleTMP",
            HierarchyPath = "Canvas/PanelBg/TitleTMP",
            Depth = 2,
            Rect = new UiPreviewRectData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                AnchoredPosition = Vector2.Zero,
                SizeDelta = new Vector2(300f, 80f),
                Pivot = new Vector2(0.5f, 0.5f)
            },
            TmpText = new UiPreviewTmpTextData
            {
                Text = "<b><color=#FFFF00>AAA</color></b>",
                Color = new Color(1f, 1f, 1f, 1f),
                FontSize = 36f,
                HorizontalAlignment = 2, // Center
                VerticalAlignment = 512, // Middle
                RichText = true,
                TmpFontResourceKey = "tmp_test"
            }
        };

        bgPanel.Children.Add(maskHost);
        bgPanel.Children.Add(tmpLabel);

        var root = new UiPreviewNode
        {
            GameObjectPathId = 1,
            Name = "HudCanvas",
            HierarchyPath = "HudCanvas",
            Depth = 0,
            Rect = new UiPreviewRectData
            {
                AnchorMin = Vector2.Zero,
                AnchorMax = new Vector2(1f, 1f),
                SizeDelta = Vector2.Zero,
                Pivot = new Vector2(0.5f, 0.5f)
            },
            Children = { bgPanel }
        };

        using var doc = UiPreviewDocument.CreateSynthetic(
            "HudCanvas",
            new[] { root },
            canvas: new UiPreviewCanvasSettings { HasCanvasComponent = true, RenderMode = 0, SortingOrder = 1 },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(1000f, 500f), MatchWidthOrHeight = 0.5f },
            resources: resources,
            initialSelectedPathId: 30);

        var layout = UiCanvasPreviewRenderer.ComputeLayout(doc, 1000, 500, showInactive: false);
        var panelRect = layout.ComputedRects.Single(r => r.Node.GameObjectPathId == 10);
        Assert.InRange(panelRect.WorldBounds.Left, 49.5f, 50.5f);
        Assert.InRange(panelRect.WorldBounds.Top, 49.5f, 50.5f);
        Assert.InRange(panelRect.WorldBounds.Width, 899.5f, 900.5f);
        Assert.InRange(panelRect.WorldBounds.Height, 399.5f, 400.5f);

        var options = new UiRenderOptions
        {
            ScreenWidth = 1000,
            ScreenHeight = 500,
            Zoom = 1f,
            ShowBounds = false,
            ShowAnchors = false,
            DrawCanvasFrame = false,
            DrawResolutionBadge = false,
            Backdrop = UiBackdropMode.Dark
        };

        using var bmp = UiCanvasPreviewRenderer.RenderFrame(doc, options, 1000, 500, out var cache);
        Assert.Equal(1000, bmp.Width);
        Assert.Equal(500, bmp.Height);

        // Inside ClipBox (panel left=50 + 50 = 100..300, top=50 + 50 = 100..200): WideBar red should be visible!
        var insideMaskPixel = bmp.GetPixel(180, 150);
        Assert.True(insideMaskPixel.Red > 180 && insideMaskPixel.Blue < 80, $"Expected red bar inside RectMask2D, got {insideMaskPixel}");

        // Outside ClipBox to the right (x=380, y=150): clipped! Should be blue PanelBg, NOT red!
        var outsideMaskPixel = bmp.GetPixel(380, 150);
        Assert.True(outsideMaskPixel.Blue > 150 && outsideMaskPixel.Red < 90, $"Expected blue panel outside RectMask2D, got {outsideMaskPixel}");

        // HitTest inside ClipBox should hit WideBar (21) as frontmost element, while outside should hit PanelBg (10)
        var hitInside = UiCanvasPreviewRenderer.HitTest(cache, 180f, 150f);
        Assert.NotNull(hitInside);
        Assert.Equal(21, hitInside!.GameObjectPathId);

        var hitOutside = UiCanvasPreviewRenderer.HitTest(cache, 380f, 150f);
        Assert.NotNull(hitOutside);
        Assert.Equal(10, hitOutside!.GameObjectPathId);

        // Verify TMP SDF glyphs rendered yellow pixels around center (500, 250)
        int yellowPixels = 0;
        for (int y = 215; y <= 285; y++)
        {
            for (int x = 440; x <= 560; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (px.Red > 180 && px.Green > 180 && px.Blue < 120)
                {
                    yellowPixels++;
                }
            }
        }
        Assert.True(yellowPixels > 25, $"Expected yellow SDF TMP glyphs around center, found {yellowPixels} pixel(s)");
    }

    [Fact]
    public void UiCanvasPreviewViewModel_ManagesPresetsFilteringSelectionAndPngExport()
    {
        var childA = new UiPreviewNode
        {
            GameObjectPathId = 200,
            Name = "StartButton",
            HierarchyPath = "MenuCanvas/StartButton",
            Depth = 1,
            Rect = new UiPreviewRectData { SizeDelta = new Vector2(240f, 64f) },
            Image = new UiPreviewImageData { Color = new Color(0.2f, 0.7f, 0.3f, 1f) }
        };
        var childHidden = new UiPreviewNode
        {
            GameObjectPathId = 201,
            Name = "HiddenDebug",
            HierarchyPath = "MenuCanvas/HiddenDebug",
            Depth = 1,
            IsActiveSelf = false,
            IsActiveInHierarchy = false,
            Rect = new UiPreviewRectData { SizeDelta = new Vector2(100f, 40f) }
        };
        var root = new UiPreviewNode
        {
            GameObjectPathId = 100,
            Name = "MenuCanvas",
            HierarchyPath = "MenuCanvas",
            Depth = 0,
            Rect = new UiPreviewRectData { AnchorMin = Vector2.Zero, AnchorMax = new Vector2(1f, 1f), SizeDelta = Vector2.Zero },
            Children = { childA, childHidden }
        };

        var doc = UiPreviewDocument.CreateSynthetic(
            "MenuCanvas",
            new[] { root },
            scaler: new UiPreviewScalerSettings { HasCanvasScalerComponent = true, ScaleMode = 1, ReferenceResolution = new Vector2(1280f, 720f) });

        using var vm = new UiCanvasPreviewViewModel();
        int invalidations = 0;
        vm.FrameInvalidated += () => invalidations++;

        vm.LoadDocument(doc);
        Assert.True(vm.IsActive);
        Assert.Equal(1280, vm.EffectiveCanvasScreenWidth);
        Assert.Equal(720, vm.EffectiveCanvasScreenHeight);
        Assert.Equal(2, vm.HierarchyRows.Count); // inactive hidden by default

        vm.ShowInactive = true;
        Assert.Equal(3, vm.HierarchyRows.Count);

        vm.SearchText = "Start";
        Assert.Single(vm.HierarchyRows);
        Assert.Equal("StartButton", vm.HierarchyRows[0].Name);

        vm.SearchText = string.Empty;
        vm.ZoomAround(1.5);
        Assert.True(vm.Zoom > 1.4);
        vm.ResetView();
        Assert.Equal(1.0, vm.Zoom, 3);

        var png = vm.RenderCurrentCanvasToPngBytes();
        Assert.NotNull(png);
        Assert.True(png!.Length > 100);
        Assert.Equal(0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);
        Assert.Equal((byte)'N', png[2]);
        Assert.Equal((byte)'G', png[3]);
        Assert.True(invalidations >= 2);
    }

    [Fact]
    public void ParticleSystemParserSimulatorAndRenderer_AreDeterministicAndProduceVisualFrames()
    {
        var psFields = new OrderedDictionary
        {
            ["lengthInSec"] = 3.0f,
            ["simulationSpeed"] = 1.0f,
            ["looping"] = true,
            ["prewarm"] = true,
            ["playOnAwake"] = true,
            ["randomSeed"] = 12345,
            ["autoRandomSeed"] = false,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(1.5f),
                ["startSpeed"] = MakeConstantCurveDict(4.0f),
                ["startSize"] = MakeConstantCurveDict(0.8f),
                ["startColor"] = MakeColorGradientDict(1f, 0.5f, 0.1f, 1f),
                ["maxNumParticles"] = 200,
                ["gravityModifier"] = MakeConstantCurveDict(0.2f)
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(40f),
                ["m_Bursts"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["time"] = 0.0f,
                        ["countCurve"] = MakeConstantCurveDict(15f),
                        ["cycleCount"] = 1,
                        ["repeatInterval"] = 0.1f,
                        ["probability"] = 1.0f
                    }
                }
            },
            ["ShapeModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["type"] = (int)ParticleShapeType.Cone,
                ["angle"] = 25f,
                ["length"] = 2f,
                ["radius"] = new OrderedDictionary { ["value"] = 0.5f },
                ["arc"] = new OrderedDictionary { ["value"] = 360f }
            },
            ["ColorModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["gradient"] = MakeTwoKeyGradientDict(
                    (1f, 0.9f, 0.3f, 1f),
                    (1f, 0.1f, 0.0f, 0f))
            },
            ["UVModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["tilesX"] = 2,
                ["tilesY"] = 2,
                ["animationType"] = 0,
                ["cycles"] = 1f,
                ["frameOverTime"] = MakeConstantCurveDict(1f)
            }
        };

        var psrFields = new OrderedDictionary
        {
            ["m_Enabled"] = true,
            ["m_RenderMode"] = (ushort)ParticleRenderMode.Billboard,
            ["m_LengthScale"] = 2f,
            ["m_MaxParticleSize"] = 1.5f
        };

        var emitter = ParticleSystemPreviewBuilder.ParseEmitterFromDictionaries(
            "FireJet",
            psFields,
            psrFields);

        Assert.Equal("FireJet", emitter.Name);
        Assert.Equal(ParticleShapeType.Cone, emitter.ShapeType);
        Assert.True(emitter.Prewarm);
        Assert.Single(emitter.Bursts);
        Assert.True(emitter.ColorOverLifetime.Enabled);
        Assert.True(emitter.TextureSheetAnimation.Enabled);
        Assert.Equal(2, emitter.TextureSheetAnimation.TilesX);

        using var doc = new ParticleEffectDocument
        {
            Title = "FireJet",
            Emitters = new[] { emitter },
            SuggestedDuration = 3.0f,
            BoundsCenter = NumVec3.Zero,
            BoundsRadius = 4.0f
        };

        // Determinism check: two independent simulators scrubbed to t=1.2s must match identically
        var simA = new ParticleSystemSimulator(doc);
        var simB = new ParticleSystemSimulator(doc);
        Assert.True(simA.ActiveParticleCount > 0, "Prewarmed looping emitter should already have active particles at t=0.");

        simA.SeekTo(1.2f);
        simB.SeekTo(1.2f);
        Assert.Equal(simA.ActiveParticleCount, simB.ActiveParticleCount);
        Assert.True(simA.ActiveParticleCount > 5);

        var pA = simA.GetEmitterParticles(0);
        var pB = simB.GetEmitterParticles(0);
        for (int i = 0; i < pA.Length; i++)
        {
            Assert.Equal(pA[i].Alive, pB[i].Alive);
            if (pA[i].Alive)
            {
                Assert.Equal(pA[i].Position, pB[i].Position);
                Assert.Equal(pA[i].CurrentColor, pB[i].CurrentColor);
            }
        }

        // Render frame and verify glowing warm pixels were drawn on dark backdrop
        using var renderer = new ParticleSystemPreviewRenderer();
        var camera = new ParticleCameraState();
        camera.FrameBounds(doc.BoundsCenter, doc.BoundsRadius);
        var renderOpts = new ParticleRenderOptions
        {
            ShowGrid = true,
            ShowEmitterShapes = true,
            Backdrop = ParticleBackdropMode.Midnight,
            BlendOverride = ParticleBlendMode.Auto
        };

        using var frame = renderer.RenderFrame(simA, camera, renderOpts, 512, 384);
        Assert.Equal(512, frame.Width);
        Assert.Equal(384, frame.Height);

        int warmGlowPixels = 0;
        for (int y = 0; y < frame.Height; y += 2)
        {
            for (int x = 0; x < frame.Width; x += 2)
            {
                var px = frame.GetPixel(x, y);
                if (px.Red > 120 && px.Red > px.Blue + 30)
                {
                    warmGlowPixels++;
                }
            }
        }
        Assert.True(warmGlowPixels > 40, $"Expected visible warm additive fire particles, got only {warmGlowPixels} warm sample pixels.");
    }

    [Fact]
    public void ParticleSystemPreviewViewModel_DrivesPlaybackScrubbingAndPngExport()
    {
        var emitter = new ParticleEmitterSpec
        {
            Name = "SparkBurst",
            Duration = 2.0f,
            Looping = true,
            Prewarm = true,
            EmissionEnabled = true,
            RateOverTime = ParticleMinMaxCurve.FromConstant(30f),
            StartLifetime = ParticleMinMaxCurve.FromConstant(1.0f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(2.0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.6f),
            StartColor = ParticleMinMaxGradient.FromColor(new NumVec4(0.3f, 0.8f, 1.0f, 1.0f)),
            MaxParticles = 128,
            DetectedBlendMode = ParticleBlendMode.Additive
        };

        var doc = new ParticleEffectDocument
        {
            Title = "SparkBurst",
            Emitters = new[] { emitter },
            SuggestedDuration = 2.0f,
            BoundsCenter = NumVec3.Zero,
            BoundsRadius = 3.0f
        };

        using var vm = new ParticleSystemPreviewViewModel();
        vm.LoadDocument(doc);
        Assert.True(vm.IsActive);
        Assert.True(vm.IsPlaying);
        Assert.Single(vm.Emitters);
        Assert.True(vm.ActiveParticleCount > 0);

        vm.StepFrame(0.25);
        Assert.InRange(vm.CurrentTimeSeconds, 0.24, 0.26);

        vm.CurrentTimeSeconds = 1.0;
        Assert.Equal(1.0, vm.CurrentTimeSeconds, 3);

        vm.TogglePlayPauseCommand.Execute(null);
        Assert.False(vm.IsPlaying);
        Assert.Equal("Play", vm.PlayPauseButtonText);

        vm.Emitters[0].IsEnabled = false;
        vm.StepFrame(0.1);
        Assert.Equal(0, vm.ActiveParticleCount);

        vm.Emitters[0].IsEnabled = true;
        vm.RestartCommand.Execute(null);
        Assert.Equal(0.0, vm.CurrentTimeSeconds, 3);
        Assert.True(vm.ActiveParticleCount > 0);

        var png = vm.RenderCurrentFrameToPngBytes(320, 240);
        Assert.NotNull(png);
        Assert.True(png!.Length > 100);
        Assert.Equal(0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);
        Assert.Equal((byte)'N', png[2]);
        Assert.Equal((byte)'G', png[3]);
    }

    private static OrderedDictionary MakeConstantCurveDict(float value) => new()
    {
        ["minMaxState"] = (ushort)0,
        ["scalar"] = value,
        ["minScalar"] = value
    };

    private static OrderedDictionary MakeColorGradientDict(float r, float g, float b, float a) => new()
    {
        ["minMaxState"] = (ushort)0,
        ["maxColor"] = new OrderedDictionary { ["r"] = r, ["g"] = g, ["b"] = b, ["a"] = a },
        ["minColor"] = new OrderedDictionary { ["r"] = r, ["g"] = g, ["b"] = b, ["a"] = a }
    };

    private static OrderedDictionary MakeTwoKeyGradientDict(
        (float r, float g, float b, float a) start,
        (float r, float g, float b, float a) end) => new()
    {
        ["minMaxState"] = (ushort)1,
        ["maxGradient"] = new OrderedDictionary
        {
            ["key0"] = new OrderedDictionary { ["r"] = start.r, ["g"] = start.g, ["b"] = start.b, ["a"] = start.a },
            ["key1"] = new OrderedDictionary { ["r"] = end.r, ["g"] = end.g, ["b"] = end.b, ["a"] = end.a },
            ["ctime0"] = (ushort)0,
            ["ctime1"] = (ushort)65535,
            ["atime0"] = (ushort)0,
            ["atime1"] = (ushort)65535,
            ["m_NumColorKeys"] = (byte)2,
            ["m_NumAlphaKeys"] = (byte)2,
            ["m_Mode"] = (byte)0
        }
    };

    [Fact]
    public void UnityProjectExporter_ExportsUiCanvasSpritesAndParticleSystemsWithOfficialGuidsAndManifestMerge()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSf(am, "level0", @"C:\synthetic\base\level0");

        // Create Texture2D + Sprite (9-slice)
        var tex = CreateSyntheticRgbaTexture(sf, 100, "UiPanelTex", 4, 4);
        var sprite = CreateSyntheticObj<Sprite>(sf, 101, ClassIDType.Sprite);
        sprite.m_Name = "UiPanelSprite";
        sprite.m_PixelsToUnits = 100f;
        sprite.m_Pivot = new Vector2(0.5f, 0.5f);
        sprite.m_Border = new Vector4(4f, 4f, 4f, 4f);
        sprite.m_RD = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
        sprite.m_RD.texture = new PPtr<Texture2D>(0, tex.m_PathID, sf);

        // Create Particle Material
        var fxMat = CreateSyntheticObj<Material>(sf, 102, ClassIDType.Material);
        fxMat.m_Name = "SparkMat";
        fxMat.m_Shader = new PPtr<Shader>(0, 0, sf);
        fxMat.m_Parent = new PPtr<Material>(0, 0, sf);
        fxMat.m_CustomRenderQueue = 3000;
        fxMat.m_ValidKeywords = Array.Empty<string>();
        fxMat.m_InvalidKeywords = Array.Empty<string>();
        fxMat.disabledShaderPasses = Array.Empty<string>();
        fxMat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        fxMat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = new[] { new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(new PPtr<Texture>(0, tex.m_PathID, sf), new Vector2(1f, 1f), Vector2.Zero)) },
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };

        // Official uGUI Image + TMPro TextMeshProUGUI MonoScripts
        var imageScript = CreateSyntheticObj<MonoScript>(sf, 110, ClassIDType.MonoScript);
        imageScript.m_AssemblyName = "UnityEngine.UI.dll";
        imageScript.m_Namespace = "UnityEngine.UI";
        imageScript.m_ClassName = "Image";

        var tmpScript = CreateSyntheticObj<MonoScript>(sf, 111, ClassIDType.MonoScript);
        tmpScript.m_AssemblyName = "Unity.TextMeshPro.dll";
        tmpScript.m_Namespace = "TMPro";
        tmpScript.m_ClassName = "TextMeshProUGUI";

        // Canvas Root GameObject
        var canvasGo = CreateSyntheticObj<GameObject>(sf, 200, ClassIDType.GameObject);
        canvasGo.m_Name = "TestHudCanvas";
        canvasGo.m_IsActive = true;
        var canvasRt = CreateSyntheticObj<RectTransform>(sf, 201, ClassIDType.RectTransform);
        canvasRt.m_GameObject = new PPtr<GameObject>(0, canvasGo.m_PathID, sf);
        canvasRt.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        canvasRt.m_LocalPosition = Vector3.Zero;
        canvasRt.m_LocalScale = Vector3.One;
        canvasRt.m_Father = new PPtr<Transform>(0, 0, sf);
        canvasRt.m_Children = Array.Empty<PPtr<Transform>>();
        canvasRt.m_AnchorMin = Vector2.Zero;
        canvasRt.m_AnchorMax = new Vector2(1f, 1f);
        canvasRt.m_AnchoredPosition = Vector2.Zero;
        canvasRt.m_SizeDelta = new Vector2(1920, 1080);
        canvasRt.m_Pivot = new Vector2(0.5f, 0.5f);

        var canvasComp = CreateSyntheticObj<AssetStudio.Object>(sf, 202, ClassIDType.Canvas);
        var canvasGroup = CreateSyntheticObj<AssetStudio.Object>(sf, 203, ClassIDType.CanvasGroup);
        var canvasRenderer = CreateSyntheticObj<AssetStudio.Object>(sf, 204, ClassIDType.CanvasRenderer);

        var imgMb = CreateSyntheticObj<MonoBehaviour>(sf, 205, ClassIDType.MonoBehaviour);
        imgMb.m_GameObject = new PPtr<GameObject>(0, canvasGo.m_PathID, sf);
        imgMb.m_Enabled = 1;
        imgMb.m_Script = new PPtr<MonoScript>(0, imageScript.m_PathID, sf);

        var tmpMb = CreateSyntheticObj<MonoBehaviour>(sf, 206, ClassIDType.MonoBehaviour);
        tmpMb.m_GameObject = new PPtr<GameObject>(0, canvasGo.m_PathID, sf);
        tmpMb.m_Enabled = 1;
        tmpMb.m_Script = new PPtr<MonoScript>(0, tmpScript.m_PathID, sf);

        canvasGo.m_Transform = canvasRt;
        canvasGo.m_Components = new[]
        {
            new PPtr<Component>(0, canvasRt.m_PathID, sf),
            new PPtr<Component>(0, canvasComp.m_PathID, sf),
            new PPtr<Component>(0, canvasGroup.m_PathID, sf),
            new PPtr<Component>(0, canvasRenderer.m_PathID, sf),
            new PPtr<Component>(0, imgMb.m_PathID, sf),
            new PPtr<Component>(0, tmpMb.m_PathID, sf)
        };

        // ParticleSystem GameObject
        var fxGo = CreateSyntheticObj<GameObject>(sf, 300, ClassIDType.GameObject);
        fxGo.m_Name = "TestSparkFx";
        fxGo.m_IsActive = true;
        var fxTr = CreateSyntheticObj<Transform>(sf, 301, ClassIDType.Transform);
        fxTr.m_GameObject = new PPtr<GameObject>(0, fxGo.m_PathID, sf);
        fxTr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        fxTr.m_LocalPosition = Vector3.Zero;
        fxTr.m_LocalScale = Vector3.One;
        fxTr.m_Father = new PPtr<Transform>(0, 0, sf);
        fxTr.m_Children = Array.Empty<PPtr<Transform>>();

        var psObj = CreateSyntheticObj<AssetStudio.Object>(sf, 302, ClassIDType.ParticleSystem);
        var psrObj = CreateSyntheticObj<AssetStudio.Object>(sf, 303, ClassIDType.ParticleSystemRenderer);
        fxGo.m_Transform = fxTr;
        fxGo.m_Components = new[]
        {
            new PPtr<Component>(0, fxTr.m_PathID, sf),
            new PPtr<Component>(0, psObj.m_PathID, sf),
            new PPtr<Component>(0, psrObj.m_PathID, sf)
        };

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, imgMb))
            {
                return new OrderedDictionary
                {
                    ["m_Sprite"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = sprite.m_PathID },
                    ["m_Color"] = new OrderedDictionary { ["r"] = 1f, ["g"] = 1f, ["b"] = 1f, ["a"] = 1f },
                    ["m_Type"] = 1
                };
            }
            if (ReferenceEquals(mb, tmpMb))
            {
                return new OrderedDictionary
                {
                    ["m_text"] = "HELLO UNITY",
                    ["m_fontSize"] = 36f
                };
            }
            return null;
        }

        OrderedDictionary? NativeFields(AssetStudio.Object obj)
        {
            if (ReferenceEquals(obj, canvasComp))
            {
                return new OrderedDictionary { ["m_Enabled"] = true, ["m_RenderMode"] = 0, ["m_SortingOrder"] = 5 };
            }
            if (ReferenceEquals(obj, canvasGroup))
            {
                return new OrderedDictionary { ["m_Enabled"] = true, ["m_Alpha"] = 0.85f, ["m_Interactable"] = true, ["m_BlocksRaycasts"] = true };
            }
            if (ReferenceEquals(obj, psObj))
            {
                return new OrderedDictionary
                {
                    ["lengthInSec"] = 3.5f,
                    ["looping"] = true,
                    ["playOnAwake"] = true,
                    ["InitialModule"] = new OrderedDictionary { ["enabled"] = true, ["maxNumParticles"] = 250, ["startLifetime"] = MakeConstantCurveDict(1.5f) },
                    ["EmissionModule"] = new OrderedDictionary { ["enabled"] = true, ["rateOverTime"] = MakeConstantCurveDict(25f) }
                };
            }
            if (ReferenceEquals(obj, psrObj))
            {
                return new OrderedDictionary
                {
                    ["m_Enabled"] = true,
                    ["m_RenderMode"] = 0,
                    ["m_Materials"] = new List<object> { new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = fxMat.m_PathID } }
                };
            }
            return null;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "as_ui_fx_export_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var exporter = new UnityProjectExporterService();
            var sceneResult = exporter.ExportSceneToUnityProject(
                new[] { canvasGo, fxGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempDir,
                    SceneName = "UiAndFxScene",
                    UnityVersion = "2022.3.62f3",
                    MonoBehaviourFieldProvider = MbFields,
                    NativeObjectFieldProvider = NativeFields
                });

            Assert.True(sceneResult.Success, sceneResult.ErrorMessage);
            Assert.NotNull(sceneResult.Manifest);
            var stats = sceneResult.Manifest!.Statistics;
            Assert.Equal(1, stats.Canvases);
            Assert.Equal(1, stats.CanvasGroups);
            Assert.Equal(1, stats.CanvasRenderers);
            Assert.Equal(1, stats.ParticleSystems);
            Assert.Equal(1, stats.ParticleSystemRenderers);
            Assert.Equal(1, stats.UniqueSprites);
            Assert.Equal(1, stats.UniqueMaterials);

            string sceneYaml = File.ReadAllText(sceneResult.SceneFilePath);
            Assert.Contains("--- !u!223 &", sceneYaml); // Canvas
            Assert.Contains("--- !u!225 &", sceneYaml); // CanvasGroup
            Assert.Contains("--- !u!222 &", sceneYaml); // CanvasRenderer
            Assert.Contains("--- !u!224 &", sceneYaml); // RectTransform
            Assert.Contains("--- !u!198 &", sceneYaml); // ParticleSystem
            Assert.Contains("--- !u!199 &", sceneYaml); // ParticleSystemRenderer
            Assert.Contains("fe87c0e1cc204ed48ad3b37840f39efc", sceneYaml); // Official UnityEngine.UI.Image GUID
            Assert.Contains("f4688fdb7df04437aeb418b961361dc5", sceneYaml); // Official TMPro.TextMeshProUGUI GUID
            Assert.Contains("fileID: 21300000, guid: ", sceneYaml); // Bound Sprite asset
            Assert.Contains("fileID: 2100000, guid: ", sceneYaml); // Bound Particle Material asset
            Assert.Contains("HELLO UNITY", sceneYaml);

            // Verify Sprite .meta exported with Sprite importer + 9-slice border
            string spriteMetaPath = Path.Combine(tempDir, "Assets", "Sprites", "UiPanelSprite.png.meta");
            Assert.True(File.Exists(spriteMetaPath));
            string spriteMeta = File.ReadAllText(spriteMetaPath);
            Assert.Contains("textureType: 8", spriteMeta);
            Assert.Contains("spriteMode: 1", spriteMeta);
            Assert.Contains("spriteBorder: {x: 4, y: 4, z: 4, w: 4}", spriteMeta);

            // Verify Packages/manifest.json contains uGUI, TMP, and ParticleSystem module
            string pkgManifestPath = Path.Combine(tempDir, "Packages", "manifest.json");
            Assert.True(File.Exists(pkgManifestPath));
            string pkgManifest = File.ReadAllText(pkgManifestPath);
            Assert.Contains("\"com.unity.ugui\"", pkgManifest);
            Assert.Contains("\"com.unity.textmeshpro\"", pkgManifest);
            Assert.Contains("\"com.unity.modules.particlesystem\"", pkgManifest);

            // Export a particle-only prefab into the SAME Unity project and verify manifest.json preserves TMP!
            var fxPrefabResult = exporter.ExportPrefabToUnityProject(
                fxGo,
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempDir,
                    SceneName = "FxOnlyPrefab",
                    UnityVersion = "2022.3.62f3",
                    NativeObjectFieldProvider = NativeFields
                });
            Assert.True(fxPrefabResult.Success, fxPrefabResult.ErrorMessage);
            string mergedPkgManifest = File.ReadAllText(pkgManifestPath);
            Assert.Contains("\"com.unity.textmeshpro\"", mergedPkgManifest);
            Assert.Contains("\"com.unity.modules.particlesystem\"", mergedPkgManifest);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AssetsManager_ResolveHandle_RejectsCrossDirectorySameFileNameMismatch()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sfBase = CreateSyntheticSf(am, "level1", @"C:\synthetic\base\level1");
        sfBase.ObjectInfoDic[42] = new ObjectInfo
        {
            m_PathID = 42,
            byteStart = 128,
            byteSize = 64,
            classID = (int)ClassIDType.GameObject
        };

        var mismatchedPathHandle = new AssetHandle
        {
            PathID = 42,
            Type = ClassIDType.GameObject,
            SourceFile = sfBase,
            OriginalPath = @"C:\synthetic\dlc\level1",
            SerializedFileName = "level1",
            ByteStart = 128,
            ByteSize = 64
        };

        Assert.Null(am.ResolveHandle(mismatchedPathHandle));

        var mismatchedClassHandle = new AssetHandle
        {
            PathID = 42,
            Type = ClassIDType.Transform,
            SourceFile = sfBase,
            OriginalPath = @"C:\synthetic\base\level1",
            SerializedFileName = "level1",
            ByteStart = 128,
            ByteSize = 64
        };

        Assert.Null(am.ResolveHandle(mismatchedClassHandle));
    }

    [Fact]
    public void UiAndParticleViewModels_TargetSelectorAndExportUnityCommand_WorkWithoutAvalonia()
    {
        using var uiVm = new UiCanvasPreviewViewModel();
        UiPreviewTargetOption? uiPicked = null;
        int uiExportClicks = 0;
        uiVm.TargetOptionSelected += opt => uiPicked = opt;
        uiVm.ExportUnityRequested += () => uiExportClicks++;

        var uiOptions = new[]
        {
            new UiPreviewTargetOption("HUD_Main (12 direct)", 100, "sfA"),
            new UiPreviewTargetOption("HUD_Pause (4 direct)", 200, "sfA")
        };
        uiVm.SetTargetOptions(uiOptions, selectedIndex: 0);
        Assert.True(uiVm.HasMultipleTargets);
        Assert.Null(uiPicked); // SetTargetOptions suppresses spurious selection notification

        uiVm.SelectedTargetOption = uiOptions[1];
        Assert.Equal(uiOptions[1], uiPicked);
        uiVm.ExportUnityCommand.Execute(null);
        Assert.Equal(1, uiExportClicks);

        using var fxVm = new ParticleSystemPreviewViewModel();
        ParticlePreviewTargetOption? fxPicked = null;
        int fxExportClicks = 0;
        fxVm.TargetOptionSelected += opt => fxPicked = opt;
        fxVm.ExportUnityRequested += () => fxExportClicks++;

        var fxOptions = new[]
        {
            new ParticlePreviewTargetOption("FireA (3 emitters)", 300, "sfB"),
            new ParticlePreviewTargetOption("SmokeB (2 emitters)", 400, "sfB")
        };
        fxVm.SetTargetOptions(fxOptions, selectedIndex: 0);
        Assert.True(fxVm.HasMultipleTargets);
        Assert.Null(fxPicked);

        fxVm.SelectedTargetOption = fxOptions[1];
        Assert.Equal(fxOptions[1], fxPicked);
        fxVm.ExportUnityCommand.Execute(null);
        Assert.Equal(1, fxExportClicks);
    }

    [Fact]
    public void ParticleTextureNormalization_SynthesizesSmoothAlphaForOpaqueBlackBackgroundSprites()
    {
        // Synthetic DXT1-style 64x64 grayscale puff on pure black background with opaque A=255 everywhere
        using var src = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                float dx = (x - 31.5f) / 22f;
                float dy = (y - 31.5f) / 22f;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                byte v = dist >= 1f ? (byte)2 : (byte)Math.Clamp((int)MathF.Round((1f - dist) * 255f), 0, 255);
                src.SetPixel(x, y, new SKColor(v, v, v, 255));
            }
        }

        using var normalized = ParticleSystemPreviewBuilder.NormalizeParticleTexture(src);
        Assert.Equal(SKAlphaType.Premul, normalized.AlphaType);
        // Near-black DXT1 noise at corners must become fully transparent
        Assert.Equal((byte)0, normalized.GetPixel(0, 0).Alpha);
        Assert.Equal((byte)0, normalized.GetPixel(63, 63).Alpha);
        // Center of smoke puff must remain pure unpremultiplied white with high alpha (zero dark halo)
        var center = normalized.GetPixel(32, 32);
        Assert.True(center.Alpha >= 220, $"Expected center alpha >= 220, got {center.Alpha}");
        Assert.Equal((byte)255, center.Red);
        Assert.Equal((byte)255, center.Green);
        Assert.Equal((byte)255, center.Blue);
    }

    [Fact]
    public void ParticleTextureComposition_CombinesSeamlessMainNoiseWithDarkBackgroundAlphaMask()
    {
        using var mainNoise = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var alphaMask = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul));

        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                byte noise = (byte)(120 + ((x * 7 + y * 13) % 135));
                mainNoise.SetPixel(x, y, new SKColor(noise, noise, noise, 255));

                float dx = (x - 31.5f) / 20f;
                float dy = (y - 31.5f) / 20f;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                byte mask = dist >= 1f ? (byte)0 : (byte)Math.Clamp((int)MathF.Round((1f - dist) * 255f), 0, 255);
                alphaMask.SetPixel(x, y, new SKColor(mask, mask, mask, 255));
            }
        }

        using var composed = ParticleSystemPreviewBuilder.ComposeParticleTextureWithAlphaMask(
            mainNoise,
            alphaMask,
            new NumVec2(3f, 3f),
            new NumVec2(4f, 4f));

        Assert.Equal((byte)0, composed.GetPixel(0, 0).Alpha);
        Assert.Equal((byte)0, composed.GetPixel(63, 0).Alpha);
        Assert.True(composed.GetPixel(32, 32).Alpha >= 180);
    }

    [Fact]
    public void ParticleDetectBlendMode_DistinguishesHdrpEmissiveFireFromDarkSmoke()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-fx", "synthetic_fx.bundle");

        var fireMat = CreateSyntheticObj<Material>(sf, 1001, ClassIDType.Material);
        fireMat.m_Name = "Vfx_FireYellow";
        fireMat.m_SavedProperties = new UnityPropertySheet
        {
            m_Floats = new[]
            {
                new KeyValuePair<string, float>("_SrcBlend", 1f),
                new KeyValuePair<string, float>("_DstBlend", 10f),
                new KeyValuePair<string, float>("_Power_Luminance", 1000f)
            },
            m_Colors = new[]
            {
                new KeyValuePair<string, Color>("_Color", new Color(1024f, 1024f, 1024f, 1f))
            }
        };

        var smokeMat = CreateSyntheticObj<Material>(sf, 1002, ClassIDType.Material);
        smokeMat.m_Name = "Vfx_FireBlack";
        smokeMat.m_SavedProperties = new UnityPropertySheet
        {
            m_Floats = new[]
            {
                new KeyValuePair<string, float>("_SrcBlend", 1f),
                new KeyValuePair<string, float>("_DstBlend", 10f),
                new KeyValuePair<string, float>("_Power_Luminance", 350f)
            },
            m_Colors = new[]
            {
                new KeyValuePair<string, Color>("_Color", new Color(1024f, 1024f, 1024f, 1f))
            }
        };

        Assert.Equal(ParticleBlendMode.Additive, ParticleSystemPreviewBuilder.DetectBlendMode(fireMat, "Shader Graphs/VFX Basic"));
        Assert.Equal(ParticleBlendMode.AlphaBlend, ParticleSystemPreviewBuilder.DetectBlendMode(smokeMat, "Shader Graphs/VFX Basic"));
    }

    [Fact]
    public void ParticleSourceRectAndSimulator_ApplyUvTilingBleedInsetAndEffectiveVelocity()
    {
        var spec = new ParticleEmitterSpec
        {
            Name = "FireSheet",
            Duration = 5f,
            ScalingMode = 0, // Hierarchy
            WorldMatrix = System.Numerics.Matrix4x4.CreateScale(10f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.4f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(20f),
            Velocity = new ParticleVelocityModule
            {
                Enabled = true,
                InWorldSpace = true,
                Y = ParticleMinMaxCurve.FromConstant(0.5f)
            },
            TextureSheetAnimation = new ParticleUvModule
            {
                Enabled = true,
                TilesX = 8,
                TilesY = 8
            },
            TextureScale = new NumVec2(4f, 4f)
        };

        // 8x8 UVModule combined with 4x4 alpha tiling maps cleanly onto 2x2 flipbook tiles with inset
        var rect0 = ParticleSystemPreviewRenderer.ComputeSourceRect(spec, tileIndex: 0, texW: 512, texH: 512);
        var rect1 = ParticleSystemPreviewRenderer.ComputeSourceRect(spec, tileIndex: 1, texW: 512, texH: 512);
        Assert.True(rect0.Left > 0f && rect0.Right < 256f, $"Expected bleed-guarded tile 0 inside [0..256], got [{rect0.Left}..{rect0.Right}]");
        Assert.True(rect1.Left > 256f && rect1.Right < 512f, $"Expected bleed-guarded tile 1 inside [256..512], got [{rect1.Left}..{rect1.Right}]");

        // Simulator must record VelocityOverLifetime into EffectiveVelocity for stretched billboards
        var doc = new ParticleEffectDocument { Emitters = new[] { spec }, SuggestedDuration = 5f };
        var sim = new ParticleSystemSimulator(doc);
        sim.SeekTo(0.4f);
        var particles = sim.GetEmitterParticles(0);
        bool sawRising = false;
        for (int i = 0; i < particles.Length; i++)
        {
            if (particles[i].Alive && particles[i].EffectiveVelocity.Y > 1f)
            {
                sawRising = true;
                break;
            }
        }
        Assert.True(sawRising, "Expected EffectiveVelocity.Y to reflect scaled VelocityOverLifetime even when StartSpeed is 0.");
    }

    private static SerializedFile CreateSyntheticSf(AssetsManager am, string fileName, string originalPath)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        var lockField = typeof(SerializedFile).GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        lockField?.SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.fullName = originalPath;
        sf.originalPath = originalPath;
        sf.unityVersion = "2022.3.62f3";
        sf.version = new[] { 2022, 3, 62, 3 };
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new CompactObjectInfoDictionary();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
        am.assetsFileList.Add(sf);
        return sf;
    }

    private static T CreateSyntheticObj<T>(SerializedFile sf, long pathId, ClassIDType classId) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        sf.AddObject(obj);
        return obj;
    }

    private static Texture2D CreateSyntheticRgbaTexture(SerializedFile sf, long pathId, string name, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 220;
            pixels[i + 1] = 160;
            pixels[i + 2] = 90;
            pixels[i + 3] = 255;
        }
        var tex = CreateSyntheticObj<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(pixels);
        return tex;
    }
}
