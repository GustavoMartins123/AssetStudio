#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AssetStudio;
using AssetStudio.CLI;
using AssetStudio.SceneExport.Recovery;
using AssetStudio.Scripting;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class AdvancedUnityReconstructionAndRoundtripTests : IDisposable
{
    private readonly string _tempRoot;

    public AdvancedUnityReconstructionAndRoundtripTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"AssetStudio_AdvUnityRecon_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. Complete UI Toolkit Reconstruction (UXML + USS + TSS + PanelSettings)
    // =========================================================================

    [Fact]
    public void UiToolkitReconstruction_ReconstructsTemplatesInstancesInlineStylesCustomNamespacesAndFullUssTss()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-uitoolkit-full", "6000.0.45f1");

        var uiDocScript = CreateSyntheticMonoScript(sf, 10, "UnityEngine.UIElements", "UIDocument", "UnityEngine.UIElementsModule");
        var panelScript = CreateSyntheticMonoScript(sf, 11, "UnityEngine.UIElements", "PanelSettings", "UnityEngine.UIElementsModule");
        var vtaScript = CreateSyntheticMonoScript(sf, 12, "UnityEngine.UIElements", "VisualTreeAsset", "UnityEngine.UIElementsModule");
        var ussScript = CreateSyntheticMonoScript(sf, 13, "UnityEngine.UIElements", "StyleSheet", "UnityEngine.UIElementsModule");
        var tssScript = CreateSyntheticMonoScript(sf, 14, "UnityEngine.UIElements", "ThemeStyleSheet", "UnityEngine.UIElementsModule");

        var bgTex = CreateSolidRgbaTexture2D(sf, 20, "T_UiBg", 45, 55, 80, 255);
        var hiDpiTex = CreateSolidRgbaTexture2D(sf, 21, "T_UiBg_2x", 65, 75, 100, 255);
        var iconSprite = CreateSyntheticObject<Sprite>(sf, 22, ClassIDType.Sprite);
        iconSprite.m_Name = "Sp_BadgeIcon";
        var uiFont = CreateSyntheticObject<Font>(sf, 23, ClassIDType.Font);
        uiFont.m_Name = "HudSans";

        var baseVarsUss = CreateSyntheticMonoBehaviour(sf, 30, null, ussScript, "BaseVars");
        var hudUss = CreateSyntheticMonoBehaviour(sf, 31, null, ussScript, "HudStyles");
        var darkThemeTss = CreateSyntheticMonoBehaviour(sf, 32, null, tssScript, "DarkTheme");
        var itemRowTemplate = CreateSyntheticMonoBehaviour(sf, 33, null, vtaScript, "ItemRowTemplate");
        var mainVta = CreateSyntheticMonoBehaviour(sf, 34, null, vtaScript, "HudRoot");
        var strippedVta = CreateSyntheticMonoBehaviour(sf, 35, null, vtaScript, "StrippedUnity6Doc");
        var panelSettings = CreateSyntheticMonoBehaviour(sf, 36, null, panelScript, "MainPanelSettings");

        var rootGo = CreateSyntheticGameObject(sf, 40, "HudDocumentHost", true, 5);
        var rootTr = CreateSyntheticTransform(sf, 41, rootGo, null, Vector3.Zero);
        var uiDoc = CreateSyntheticMonoBehaviour(sf, 42, rootGo, uiDocScript, "HudDoc");
        AttachComponents(rootGo, rootTr, uiDoc);

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, uiDoc))
            {
                return new OrderedDictionary
                {
                    ["m_PanelSettings"] = PPtrDict(panelSettings.m_PathID),
                    ["sourceAsset"] = PPtrDict(mainVta.m_PathID),
                    ["m_SortingOrder"] = 12f
                };
            }
            if (ReferenceEquals(mb, panelSettings))
            {
                return new OrderedDictionary
                {
                    ["themeStyleSheet"] = PPtrDict(darkThemeTss.m_PathID),
                    ["m_ReferenceResolution"] = new Vector2(1920f, 1080f),
                    ["m_ScaleMode"] = 1
                };
            }
            if (ReferenceEquals(mb, baseVarsUss))
            {
                return new OrderedDictionary
                {
                    ["colors"] = new object[] { new Color(0.2f, 0.8f, 0.6f, 1f) },
                    ["m_Rules"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Properties"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_Name"] = "--accent-color",
                                    ["m_Values"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_ValueType"] = 4, ["valueIndex"] = 0 }
                                    }
                                }
                            }
                        }
                    },
                    ["m_ComplexSelectors"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["ruleIndex"] = 0,
                            ["m_Selectors"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_PreviousRelationship"] = 0,
                                    ["m_Parts"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_Type"] = 4, ["m_Value"] = "root" }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, darkThemeTss))
            {
                return new OrderedDictionary
                {
                    ["m_Imports"] = new object[]
                    {
                        new OrderedDictionary { ["styleSheet"] = PPtrDict(baseVarsUss.m_PathID) }
                    },
                    ["colors"] = new object[] { new Color(0.08f, 0.09f, 0.12f, 1f) },
                    ["m_Rules"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Properties"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_Name"] = "background-color",
                                    ["m_Values"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_ValueType"] = 4, ["valueIndex"] = 0 }
                                    }
                                }
                            }
                        }
                    },
                    ["m_ComplexSelectors"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["ruleIndex"] = 0,
                            ["m_Selectors"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_PreviousRelationship"] = 0,
                                    ["m_Parts"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_Type"] = 1, ["m_Value"] = "VisualElement" }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, hudUss))
            {
                // Exercises ALL Unity StyleValueType values 1..13 + @import!
                return new OrderedDictionary
                {
                    ["m_Imports"] = new object[]
                    {
                        new OrderedDictionary { ["styleSheet"] = PPtrDict(baseVarsUss.m_PathID) }
                    },
                    ["floats"] = new[] { 0.85f, 2f, 1f, 3f },
                    ["dimensions"] = new object[]
                    {
                        new OrderedDictionary { ["value"] = 240f, ["unit"] = 1 }, // px
                        new OrderedDictionary { ["value"] = 50f, ["unit"] = 2 },  // %
                        new OrderedDictionary { ["value"] = 250f, ["unit"] = 4 }, // ms
                        new OrderedDictionary { ["value"] = 45f, ["unit"] = 5 },  // deg
                        new OrderedDictionary { ["value"] = 0.5f, ["unit"] = 8 }  // turn
                    },
                    ["colors"] = new object[]
                    {
                        new Color(0.1f, 0.2f, 0.3f, 0.75f),
                        new Color(1f, 0.5f, 0f, 1f)
                    },
                    ["strings"] = new[]
                    {
                        "Icons/Fallback",    // [0] ResourcePath
                        "middle-center",     // [1] Enum
                        "--accent-color",    // [2] Variable
                        "bold",              // [3] String
                        "--panel-tint",      // [4] Variable
                        "safe-area-top"      // [5] env arg
                    },
                    ["assets"] = new object[]
                    {
                        PPtrDict(bgTex.m_PathID),
                        PPtrDict(uiFont.m_PathID)
                    },
                    ["scalableImages"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["normalImage"] = PPtrDict(bgTex.m_PathID),
                            ["highResolutionImage"] = PPtrDict(hiDpiTex.m_PathID)
                        }
                    },
                    ["m_Rules"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Properties"] = new object[]
                            {
                                // Keyword (1): flex-direction: row; display: flex;
                                new OrderedDictionary { ["m_Name"] = "display", ["m_Values"] = new object[] { Val(1, 0) } }, // initial/auto/flex etc.
                                // Float (2)
                                new OrderedDictionary { ["m_Name"] = "opacity", ["m_Values"] = new object[] { Val(2, 0) } },
                                // Dimension (3): px, %, ms, deg, turn
                                new OrderedDictionary { ["m_Name"] = "width", ["m_Values"] = new object[] { Val(3, 0) } },
                                new OrderedDictionary { ["m_Name"] = "height", ["m_Values"] = new object[] { Val(3, 1) } },
                                new OrderedDictionary { ["m_Name"] = "transition-duration", ["m_Values"] = new object[] { Val(3, 2) } },
                                new OrderedDictionary { ["m_Name"] = "rotate", ["m_Values"] = new object[] { Val(3, 3) } },
                                // Color (4)
                                new OrderedDictionary { ["m_Name"] = "border-color", ["m_Values"] = new object[] { Val(4, 0) } },
                                // ResourcePath (5)
                                new OrderedDictionary { ["m_Name"] = "-unity-icon-fallback", ["m_Values"] = new object[] { Val(5, 0) } },
                                // AssetReference (6)
                                new OrderedDictionary { ["m_Name"] = "background-image", ["m_Values"] = new object[] { Val(6, 0) } },
                                // Enum (7)
                                new OrderedDictionary { ["m_Name"] = "-unity-text-align", ["m_Values"] = new object[] { Val(7, 1) } },
                                // Variable via var() Function (10) with arg count (2) + CommaSeparator (11)
                                new OrderedDictionary
                                {
                                    ["m_Name"] = "color",
                                    ["m_Values"] = new object[]
                                    {
                                        Val(10, 1), // var
                                        Val(2, 1),  // argCount = 2
                                        Val(8, 2),  // --accent-color
                                        Val(11, 0), // comma
                                        Val(4, 1)   // fallback #ff8000
                                    }
                                },
                                // env() Function (10)
                                new OrderedDictionary
                                {
                                    ["m_Name"] = "padding-top",
                                    ["m_Values"] = new object[]
                                    {
                                        Val(10, 2), // env
                                        Val(2, 2),  // argCount = 1
                                        Val(9, 5)   // "safe-area-top"
                                    }
                                },
                                // String (9)
                                new OrderedDictionary { ["m_Name"] = "-unity-font-style", ["m_Values"] = new object[] { Val(9, 3) } },
                                // ScalableImage (12)
                                new OrderedDictionary { ["m_Name"] = "cursor", ["m_Values"] = new object[] { Val(12, 0) } },
                                // MissingAssetReference (13)
                                new OrderedDictionary { ["m_Name"] = "-unity-font-definition", ["m_Values"] = new object[] { Val(13, 0) } }
                            }
                        }
                    },
                    ["m_ComplexSelectors"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["ruleIndex"] = 0,
                            ["m_Selectors"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_PreviousRelationship"] = 0,
                                    ["m_Parts"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_Type"] = 3, ["m_Value"] = "hud-card" },
                                        new OrderedDictionary { ["m_Type"] = 4, ["m_Value"] = "hover" }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, itemRowTemplate))
            {
                return new OrderedDictionary
                {
                    ["m_VisualElementAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 1, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.Label",
                            ["m_Properties"] = new[] { "name", "RowLabel", "text", "DefaultItem" }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, mainVta))
            {
                return new OrderedDictionary
                {
                    ["m_UsingEntries"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["alias"] = "ItemRow",
                            ["asset"] = PPtrDict(itemRowTemplate.m_PathID)
                        }
                    },
                    ["stylesheets"] = new object[] { PPtrDict(hudUss.m_PathID) },
                    ["m_StylesheetPaths"] = new[] { "Assets/UI/ExtraOverrides.uss" },
                    ["m_InlineSheet"] = new OrderedDictionary
                    {
                        ["dimensions"] = new object[] { new OrderedDictionary { ["value"] = 16f, ["unit"] = 1 } },
                        ["colors"] = new object[] { new Color(0.15f, 0.25f, 0.35f, 1f) },
                        ["m_Rules"] = new object[]
                        {
                            new OrderedDictionary
                            {
                                ["m_Properties"] = new object[]
                                {
                                    new OrderedDictionary { ["m_Name"] = "padding-left", ["m_Values"] = new object[] { Val(3, 0) } },
                                    new OrderedDictionary { ["m_Name"] = "background-color", ["m_Values"] = new object[] { Val(4, 0) } }
                                }
                            }
                        }
                    },
                    ["m_VisualElementAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 10, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.VisualElement",
                            ["m_RuleIndex"] = 0,
                            ["m_Classes"] = new[] { "hud-card" },
                            ["m_Properties"] = new[] { "name", "RootPanel" },
                            ["m_Stylesheets"] = new object[] { PPtrDict(baseVarsUss.m_PathID) },
                            ["m_StylesheetPaths"] = new[] { "Assets/UI/ElementLocal.uss" }
                        },
                        new OrderedDictionary
                        {
                            ["m_Id"] = 11, ["m_ParentId"] = 10, ["m_OrderInDocument"] = 1,
                            ["m_FullTypeName"] = "StudioUi.Widgets.HealthMeter",
                            ["m_Properties"] = new[] { "name", "PlayerHealth", "max-value", "100" }
                        },
                        new OrderedDictionary
                        {
                            ["m_Id"] = 12, ["m_ParentId"] = 10, ["m_OrderInDocument"] = 2,
                            ["m_FullTypeName"] = "UnityEditor.UIElements.ColorField",
                            ["m_Properties"] = new[] { "name", "TintPicker" }
                        },
                        // Child inside template instance slot!
                        new OrderedDictionary
                        {
                            ["m_Id"] = 14, ["m_ParentId"] = 13, ["m_OrderInDocument"] = 4,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.Label",
                            ["m_Properties"] = new[] { "name", "SlotBadge", "text", "NEW" }
                        }
                    },
                    ["m_TemplateAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 13, ["m_ParentId"] = 10, ["m_OrderInDocument"] = 3,
                            ["m_TemplateAlias"] = "ItemRow",
                            ["m_Properties"] = new[] { "name", "RowSlot0" },
                            ["m_AttributeOverrides"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_ElementName"] = "RowLabel",
                                    ["m_AttributeName"] = "text",
                                    ["m_Value"] = "Equipped Sword"
                                }
                            }
                        }
                    },
                    ["m_UxmlObjectEntries"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["parentId"] = 11,
                            ["uxmlObjectAssets"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_FullTypeName"] = "StudioUi.Widgets.MeterThreshold",
                                    ["m_Properties"] = new[] { "name", "Critical", "value", "0.2" }
                                }
                            }
                        }
                    },
                    ["m_SerializedData"] = new OrderedDictionary
                    {
                        ["rid"] = 101L,
                        ["type"] = new OrderedDictionary { ["class"] = "HudRootData", ["ns"] = "StudioUi.Widgets" }
                    }
                };
            }
            if (ReferenceEquals(mb, strippedVta))
            {
                return new OrderedDictionary
                {
                    ["m_VisualElementAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 1, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.VisualElement",
                            ["m_Properties"] = new[] { "name", "StrippedRoot" },
                            ["m_SerializedData"] = new OrderedDictionary()
                        }
                    }
                };
            }
            return null;
        }

        _ = strippedVta;
        _ = iconSprite;

        var outDir = Path.Combine(_tempRoot, "uitoolkit_full");
        var exporter = new UnityProjectExporterService();
        var result = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "UiToolkitScene",
            UnityVersion = "6000.0.45f1",
            WriteManifest = true,
            MonoBehaviourFieldProvider = MbFields
        });

        Assert.True(result.Success, result.ErrorMessage);

        string uxmlPath = Path.Combine(outDir, "Assets", "UI", "HudRoot.uxml");
        string templatePath = Path.Combine(outDir, "Assets", "UI", "ItemRowTemplate.uxml");
        string ussPath = Path.Combine(outDir, "Assets", "UI", "HudStyles.uss");
        string tssPath = Path.Combine(outDir, "Assets", "UI", "DarkTheme.tss");
        string panelPath = Path.Combine(outDir, "Assets", "UI", "MainPanelSettings.asset");

        Assert.True(File.Exists(uxmlPath));
        Assert.True(File.Exists(templatePath));
        Assert.True(File.Exists(ussPath));
        Assert.True(File.Exists(tssPath));
        Assert.True(File.Exists(tssPath + ".meta"));
        Assert.True(File.Exists(panelPath));

        // Verify ThemeStyleSheet uses TSSImporter
        Assert.Contains("TSSImporter:", File.ReadAllText(tssPath + ".meta"), StringComparison.Ordinal);

        // Verify UXML parses strictly via XDocument.Parse and UiMultiResolutionValidator
        string uxmlText = File.ReadAllText(uxmlPath);
        var xdoc = XDocument.Parse(uxmlText);
        Assert.Equal("UXML", xdoc.Root!.Name.LocalName);
        var uxmlValidation = UiMultiResolutionValidator.ValidateUxmlFile(uxmlPath);
        Assert.True(uxmlValidation.IsValid, string.Join("; ", uxmlValidation.Errors));

        // Templates, Instances, AttributeOverrides, Child Slot, Inline Style, Dynamic Namespace, Stylesheets, UxmlObject
        Assert.Contains("<ui:Template name=\"ItemRow\" src=\"project://database/Assets/UI/ItemRowTemplate.uxml", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<ui:Instance template=\"ItemRow\" name=\"RowSlot0\">", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<AttributeOverrides element-name=\"RowLabel\" text=\"Equipped Sword\" />", uxmlText, StringComparison.Ordinal);
        Assert.Contains("name=\"SlotBadge\"", uxmlText, StringComparison.Ordinal);
        Assert.Contains("style=\"padding-left: 16px; background-color:", uxmlText, StringComparison.Ordinal);
        Assert.Contains("xmlns:ns0=\"StudioUi.Widgets\"", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<ns0:HealthMeter", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<ns0:MeterThreshold", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<uie:ColorField", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<Style src=\"project://database/Assets/UI/HudStyles.uss", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<Style src=\"Assets/UI/ExtraOverrides.uss\" />", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<Style src=\"project://database/Assets/UI/BaseVars.uss", uxmlText, StringComparison.Ordinal);
        Assert.Contains("<Style src=\"Assets/UI/ElementLocal.uss\" />", uxmlText, StringComparison.Ordinal);

        // Verify stripped Unity 6 serialized data diagnostic was recorded without dropping elements
        Assert.Contains(result.Manifest!.Diagnostics, d => d.Code == "UiToolkitSerializedDataStripped");

        // Verify USS + TSS reconstruction & structural validation
        string ussText = File.ReadAllText(ussPath);
        string tssText = File.ReadAllText(tssPath);
        var ussValidation = UiMultiResolutionValidator.ValidateUssFile(ussPath);
        var tssValidation = UiMultiResolutionValidator.ValidateUssFile(tssPath);
        Assert.True(ussValidation.IsValid, string.Join("; ", ussValidation.Errors));
        Assert.True(tssValidation.IsValid, string.Join("; ", tssValidation.Errors));

        Assert.Contains("@import url(\"project://database/Assets/UI/BaseVars.uss", ussText, StringComparison.Ordinal);
        Assert.Contains("@import url(\"project://database/Assets/UI/BaseVars.uss", tssText, StringComparison.Ordinal);
        Assert.Contains("opacity: 0.85;", ussText, StringComparison.Ordinal);
        Assert.Contains("width: 240px;", ussText, StringComparison.Ordinal);
        Assert.Contains("height: 50%;", ussText, StringComparison.Ordinal);
        Assert.Contains("transition-duration: 250ms;", ussText, StringComparison.Ordinal);
        Assert.Contains("rotate: 45deg;", ussText, StringComparison.Ordinal);
        Assert.Contains("resource(\"Icons/Fallback\")", ussText, StringComparison.Ordinal);
        Assert.Contains("url(\"project://database/Assets/Textures/T_UiBg.png", ussText, StringComparison.Ordinal);
        Assert.Contains("-unity-text-align: middle-center;", ussText, StringComparison.Ordinal);
        Assert.Contains("var(--accent-color, rgba(255, 128, 0, 1))", ussText, StringComparison.Ordinal);
        Assert.Contains("env(\"safe-area-top\")", ussText, StringComparison.Ordinal);
        Assert.Contains("-unity-font-definition: none;", ussText, StringComparison.Ordinal);
        Assert.Contains(result.Manifest.Diagnostics, d => d.Code == "StyleSheetMissingAssetReference");
    }

    // =========================================================================
    // 2. Multi-Resolution Canvas + TextMeshPro Preservation & Layout Validation
    // =========================================================================

    [Fact]
    public void MultiResolutionCanvasAndTextMeshPro_PreservesAllComponentsAndDetectsCleanVsBrokenLayouts()
    {
        // Part A: CanvasScaler math exactness across all 3 scale modes
        Assert.Equal(1.5f, UiMultiResolutionValidator.ComputeCanvasScalerFactor(
            new UiCanvasScalerConfig { ScaleMode = UiScaleMode.ConstantPixelSize, ScaleFactor = 1.5f },
            new UiViewportResolution("FHD", 1920, 1080)), 4);

        Assert.Equal(2.0f, UiMultiResolutionValidator.ComputeCanvasScalerFactor(
            new UiCanvasScalerConfig { ScaleMode = UiScaleMode.ScaleWithScreenSize, ReferenceResolutionX = 1920, ReferenceResolutionY = 1080, ScreenMatchMode = UiScreenMatchMode.MatchWidthOrHeight, MatchWidthOrHeight = 0.5f },
            new UiViewportResolution("UHD", 3840, 2160)), 4);

        Assert.Equal(1080f / 1920f, UiMultiResolutionValidator.ComputeCanvasScalerFactor(
            new UiCanvasScalerConfig { ScaleMode = UiScaleMode.ScaleWithScreenSize, ReferenceResolutionX = 1920, ReferenceResolutionY = 1080, ScreenMatchMode = UiScreenMatchMode.Expand },
            new UiViewportResolution("Portrait", 1080, 1920)), 4);

        Assert.Equal(1920f / 1080f, UiMultiResolutionValidator.ComputeCanvasScalerFactor(
            new UiCanvasScalerConfig { ScaleMode = UiScaleMode.ScaleWithScreenSize, ReferenceResolutionX = 1920, ReferenceResolutionY = 1080, ScreenMatchMode = UiScreenMatchMode.Shrink },
            new UiViewportResolution("Portrait", 1080, 1920)), 4);

        Assert.Equal(96f / 72f, UiMultiResolutionValidator.ComputeCanvasScalerFactor(
            new UiCanvasScalerConfig { ScaleMode = UiScaleMode.ConstantPhysicalSize, PhysicalUnit = UiPhysicalUnit.Points, FallbackScreenDpi = 96f },
            new UiViewportResolution("DPI96", 1920, 1080, Dpi: 96f)), 4);

        // Part B: Full Canvas + LayoutGroups + Fitters + Masks + TMP export & 8-resolution validation
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-canvas-tmp", "2022.3.62f3");

        var scalerScript = CreateSyntheticMonoScript(sf, 10, "UnityEngine.UI", "CanvasScaler", "UnityEngine.UI");
        var vLayoutScript = CreateSyntheticMonoScript(sf, 11, "UnityEngine.UI", "VerticalLayoutGroup", "UnityEngine.UI");
        var hLayoutScript = CreateSyntheticMonoScript(sf, 12, "UnityEngine.UI", "HorizontalLayoutGroup", "UnityEngine.UI");
        var gridScript = CreateSyntheticMonoScript(sf, 13, "UnityEngine.UI", "GridLayoutGroup", "UnityEngine.UI");
        var fitterScript = CreateSyntheticMonoScript(sf, 14, "UnityEngine.UI", "ContentSizeFitter", "UnityEngine.UI");
        var aspectScript = CreateSyntheticMonoScript(sf, 15, "UnityEngine.UI", "AspectRatioFitter", "UnityEngine.UI");
        var rectMaskScript = CreateSyntheticMonoScript(sf, 16, "UnityEngine.UI", "RectMask2D", "UnityEngine.UI");
        var tmpTextScript = CreateSyntheticMonoScript(sf, 17, "TMPro", "TextMeshProUGUI", "Unity.TextMeshPro");
        var tmpSubMeshScript = CreateSyntheticMonoScript(sf, 18, "TMPro", "TMP_SubMeshUI", "Unity.TextMeshPro");
        var tmpFontScript = CreateSyntheticMonoScript(sf, 19, "TMPro", "TMP_FontAsset", "Unity.TextMeshPro");
        var tmpSpriteScript = CreateSyntheticMonoScript(sf, 20, "TMPro", "TMP_SpriteAsset", "Unity.TextMeshPro");
        var tmpStyleScript = CreateSyntheticMonoScript(sf, 21, "TMPro", "TMP_StyleSheet", "Unity.TextMeshPro");

        var atlasTex = CreateSolidRgbaTexture2D(sf, 30, "LiberationSans_Atlas", 255, 255, 255, 255);
        var atlasMat = CreateSyntheticMaterial(sf, 31, "LiberationSans_Mat", "TextMeshPro/Distance Field", atlasTex);
        var tmpFontAsset = CreateSyntheticMonoBehaviour(sf, 32, null, tmpFontScript, "LiberationSans_SDF");
        var tmpSpriteAsset = CreateSyntheticMonoBehaviour(sf, 33, null, tmpSpriteScript, "EmojiSprites");
        var tmpStyleSheet = CreateSyntheticMonoBehaviour(sf, 34, null, tmpStyleScript, "DefaultTmpStyles");

        var canvasGo = CreateSyntheticGameObject(sf, 100, "HudCanvas", true, 5);
        var canvasRt = CreateSyntheticRectTransform(sf, 101, canvasGo, null, Vector2.Zero, Vector2.Zero, Vector2.Zero, new Vector2(1920f, 1080f), new Vector2(0.5f, 0.5f));
        var canvasComp = CreateSyntheticObject<AssetStudio.Object>(sf, 102, ClassIDType.Canvas);
        var scalerMb = CreateSyntheticMonoBehaviour(sf, 103, canvasGo, scalerScript);
        AttachComponents(canvasGo, canvasRt, canvasComp, scalerMb);

        var panelGo = CreateSyntheticGameObject(sf, 200, "SafePanel", true, 5);
        var panelRt = CreateSyntheticRectTransform(sf, 201, panelGo, canvasRt, new Vector2(0.05f, 0.05f), new Vector2(0.95f, 0.95f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var vLayoutMb = CreateSyntheticMonoBehaviour(sf, 202, panelGo, vLayoutScript);
        var rectMaskMb = CreateSyntheticMonoBehaviour(sf, 203, panelGo, rectMaskScript);
        var fitterMb = CreateSyntheticMonoBehaviour(sf, 204, panelGo, fitterScript);
        AttachComponents(panelGo, panelRt, vLayoutMb, rectMaskMb, fitterMb);

        var barGo = CreateSyntheticGameObject(sf, 210, "HeaderBar", true, 5);
        var barRt = CreateSyntheticRectTransform(sf, 211, barGo, panelRt, new Vector2(0f, 0.85f), new Vector2(1f, 1f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var hLayoutMb = CreateSyntheticMonoBehaviour(sf, 212, barGo, hLayoutScript);
        var aspectMb = CreateSyntheticMonoBehaviour(sf, 213, barGo, aspectScript);
        AttachComponents(barGo, barRt, hLayoutMb, aspectMb);

        var gridGo = CreateSyntheticGameObject(sf, 220, "InventoryGrid", true, 5);
        var gridRt = CreateSyntheticRectTransform(sf, 221, gridGo, panelRt, new Vector2(0.05f, 0.1f), new Vector2(0.95f, 0.8f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var gridMb = CreateSyntheticMonoBehaviour(sf, 222, gridGo, gridScript);
        AttachComponents(gridGo, gridRt, gridMb);

        var titleGo = CreateSyntheticGameObject(sf, 230, "TitleText", true, 5);
        var titleRt = CreateSyntheticRectTransform(sf, 231, titleGo, barRt, new Vector2(0.05f, 0.1f), new Vector2(0.95f, 0.9f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var titleTmp = CreateSyntheticMonoBehaviour(sf, 232, titleGo, tmpTextScript);
        var titleSubMesh = CreateSyntheticMonoBehaviour(sf, 233, titleGo, tmpSubMeshScript);
        AttachComponents(titleGo, titleRt, titleTmp, titleSubMesh);

        canvasRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, panelRt.m_PathID) };
        panelRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, barRt.m_PathID), CreatePPtr<Transform>(sf, 0, gridRt.m_PathID) };
        barRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, titleRt.m_PathID) };

        OrderedDictionary? NativeFields(AssetStudio.Object o)
        {
            if (ReferenceEquals(o, canvasComp))
            {
                return new OrderedDictionary { ["m_RenderMode"] = 0, ["m_SortingOrder"] = 1 };
            }
            return null;
        }

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, scalerMb))
            {
                return new OrderedDictionary
                {
                    ["m_UiScaleMode"] = 1,
                    ["m_ScaleFactor"] = 1f,
                    ["m_ReferenceResolution"] = new Vector2(1920f, 1080f),
                    ["m_ScreenMatchMode"] = 0,
                    ["m_MatchWidthOrHeight"] = 0.5f,
                    ["m_PhysicalUnit"] = 3,
                    ["m_FallbackScreenDPI"] = 96f,
                    ["m_DefaultSpriteDPI"] = 96f,
                    ["m_ReferencePixelsPerUnit"] = 100f
                };
            }
            if (ReferenceEquals(mb, vLayoutMb))
            {
                return new OrderedDictionary
                {
                    ["m_Padding"] = new OrderedDictionary { ["m_Left"] = 8, ["m_Right"] = 8, ["m_Top"] = 8, ["m_Bottom"] = 8 },
                    ["m_Spacing"] = 6f,
                    ["m_ChildControlWidth"] = true,
                    ["m_ChildControlHeight"] = false
                };
            }
            if (ReferenceEquals(mb, hLayoutMb))
            {
                return new OrderedDictionary { ["m_Spacing"] = 4f, ["m_ChildForceExpandWidth"] = true };
            }
            if (ReferenceEquals(mb, gridMb))
            {
                return new OrderedDictionary
                {
                    ["m_CellSize"] = new Vector2(80f, 80f),
                    ["m_Spacing"] = new Vector2(8f, 8f),
                    ["m_Constraint"] = 1,
                    ["m_ConstraintCount"] = 4
                };
            }
            if (ReferenceEquals(mb, aspectMb))
            {
                return new OrderedDictionary { ["m_AspectMode"] = 0, ["m_AspectRatio"] = 1.7777f };
            }
            if (ReferenceEquals(mb, titleTmp))
            {
                return new OrderedDictionary
                {
                    ["m_text"] = "Inventory",
                    ["m_fontSize"] = 32f,
                    ["m_fontAsset"] = PPtrDict(tmpFontAsset.m_PathID),
                    ["m_spriteAsset"] = PPtrDict(tmpSpriteAsset.m_PathID),
                    ["m_styleSheet"] = PPtrDict(tmpStyleSheet.m_PathID)
                };
            }
            if (ReferenceEquals(mb, titleSubMesh))
            {
                return new OrderedDictionary
                {
                    ["m_fontAsset"] = PPtrDict(tmpFontAsset.m_PathID),
                    ["m_spriteAsset"] = PPtrDict(tmpSpriteAsset.m_PathID),
                    ["m_material"] = PPtrDict(atlasMat.m_PathID)
                };
            }
            if (ReferenceEquals(mb, tmpFontAsset))
            {
                return new OrderedDictionary
                {
                    ["material"] = PPtrDict(atlasMat.m_PathID),
                    ["atlas"] = PPtrDict(atlasTex.m_PathID),
                    ["m_AtlasWidth"] = 1024,
                    ["m_AtlasHeight"] = 1024,
                    ["m_GlyphTable"] = new object[]
                    {
                        new OrderedDictionary { ["m_Index"] = 65, ["m_Scale"] = 1f }
                    }
                };
            }
            if (ReferenceEquals(mb, tmpSpriteAsset))
            {
                return new OrderedDictionary { ["spriteSheet"] = PPtrDict(atlasTex.m_PathID) };
            }
            if (ReferenceEquals(mb, tmpStyleSheet))
            {
                return new OrderedDictionary { ["m_StyleList"] = new object[] { new OrderedDictionary { ["m_Name"] = "H1" } } };
            }
            return null;
        }

        // Standard 6 + 2 custom caller resolutions = 8 resolutions (no cap!)
        var resolutions = UiMultiResolutionValidator.StandardResolutions
            .Concat(new[]
            {
                new UiViewportResolution("Classic_4_3", 800, 600, 96f),
                new UiViewportResolution("UWQHD_21_9", 3440, 1440, 109f)
            })
            .ToArray();

        var outDir = Path.Combine(_tempRoot, "canvas_tmp_multires");
        var exporter = new UnityProjectExporterService();
        var res = exporter.ExportSceneToUnityProject(new[] { canvasGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "HudMultiResScene",
            ValidateMultiResolutionUi = true,
            UiValidationResolutions = resolutions,
            WriteManifest = true,
            NativeObjectFieldProvider = NativeFields,
            MonoBehaviourFieldProvider = MbFields
        });

        Assert.True(res.Success, res.ErrorMessage);
        Assert.NotNull(res.Manifest);
        Assert.Equal(3, res.Manifest!.Statistics.TmpAssets);
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "UI", "TMP", "LiberationSans_SDF.asset")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "UI", "TMP", "EmojiSprites.asset")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "UI", "TMP", "DefaultTmpStyles.asset")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Textures", "LiberationSans_Atlas.png")));
        Assert.True(File.Exists(Path.Combine(outDir, "Assets", "Materials", "LiberationSans_Mat.mat")));

        var uiReport = res.Manifest.UiValidationReport;
        Assert.NotNull(uiReport);
        Assert.Equal(8, uiReport!.ResolutionsEvaluated);
        Assert.Equal(1, uiReport.TotalCanvases);
        Assert.True(uiReport.TotalTextMeshProComponents >= 1);
        Assert.Equal(0, uiReport.ErrorCount);
        Assert.True(uiReport.Passed);

        // Part C: Broken layout validation catches ALL 7 UiLayoutIssueKind defects!
        var brokenCanvas = new UiValidationNode
        {
            Name = "BrokenCanvas",
            HierarchyPath = "BrokenCanvas",
            HasCanvas = true,
            CanvasScaler = new UiCanvasScalerConfig
            {
                ScaleMode = UiScaleMode.ScaleWithScreenSize,
                ReferenceResolutionX = 1920f,
                ReferenceResolutionY = 1080f,
                ScreenMatchMode = UiScreenMatchMode.MatchWidthOrHeight,
                MatchWidthOrHeight = 0.5f
            },
            AnchorMin = Vector2.Zero,
            AnchorMax = new Vector2(1f, 1f),
            SizeDelta = Vector2.Zero
        };
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "NanWidget",
            HierarchyPath = "BrokenCanvas/NanWidget",
            SizeDelta = new Vector2(float.NaN, 50f),
            HasGraphic = true
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "ZeroWidget",
            HierarchyPath = "BrokenCanvas/ZeroWidget",
            SizeDelta = new Vector2(0f, -10f),
            HasGraphic = true
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "OffscreenWidget",
            HierarchyPath = "BrokenCanvas/OffscreenWidget",
            AnchoredPosition = new Vector2(6000f, 0f),
            SizeDelta = new Vector2(300f, 100f),
            HasGraphic = true
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "AspectClippedWidget",
            HierarchyPath = "BrokenCanvas/AspectClippedWidget",
            AnchorMin = Vector2.Zero,
            AnchorMax = new Vector2(1f, 1f),
            SizeDelta = Vector2.Zero,
            AspectRatioFitter = new UiAspectRatioFitterConfig
            {
                AspectMode = UiAspectRatioMode.EnvelopeParent,
                AspectRatio = 4.0f
            },
            HasGraphic = true
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "MissingFontTmp",
            HierarchyPath = "BrokenCanvas/MissingFontTmp",
            SizeDelta = new Vector2(200f, 60f),
            HasTextMeshPro = true,
            HasGraphic = true,
            MissingFontOrAtlasReference = true,
            MissingReferenceDetail = "m_fontAsset is null"
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "MissingSpriteImg",
            HierarchyPath = "BrokenCanvas/MissingSpriteImg",
            SizeDelta = new Vector2(120f, 120f),
            HasGraphic = true,
            MissingSpriteReference = true,
            MissingReferenceDetail = "m_Sprite is missing"
        });
        brokenCanvas.Children.Add(new UiValidationNode
        {
            Name = "InvertedAnchorWidget",
            HierarchyPath = "BrokenCanvas/InvertedAnchorWidget",
            AnchorMin = new Vector2(0.8f, 0.2f),
            AnchorMax = new Vector2(0.2f, 0.8f),
            SizeDelta = new Vector2(100f, 100f),
            HasGraphic = true
        });

        var brokenReport = UiMultiResolutionValidator.ValidateCanvasNodes(new[] { brokenCanvas });
        Assert.False(brokenReport.Passed);
        var detectedKinds = brokenReport.Issues.Select(static i => i.Kind).Distinct().ToHashSet();
        Assert.Contains(UiLayoutIssueKind.NaNOrInfiniteRect, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.ZeroOrNegativeArea, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.SevereViewportOverflow, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.AspectRatioClipping, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.MissingFontOrAtlasReference, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.MissingSpriteReference, detectedKinds);
        Assert.Contains(UiLayoutIssueKind.InvalidAnchorRange, detectedKinds);
    }

    // =========================================================================
    // 3. Mono & IL2CPP Structural Stubs Differentiated from Recovered Code + Real Compilation
    // =========================================================================

    [Fact]
    public void MonoAndIl2CppScriptRecovery_DifferentiatesProvenanceMatchesGuidsAndCompilesStubs()
    {
        // Build real synthetic Mono and IL2CPP DummyDll assemblies on the fly (never executed, only inspected!)
        string monoDir = BuildSyntheticManagedAssembly(_tempRoot, "mono_managed", isIl2CppDummy: false);
        string il2CppDir = BuildSyntheticManagedAssembly(_tempRoot, "il2cpp_dummy", isIl2CppDummy: true);

        string monoDllPath = Path.Combine(monoDir, "SyntheticGame.dll");
        string il2CppDllPath = Path.Combine(il2CppDir, "SyntheticIl2Cpp.dll");

        // Verify metadata-only Mono.Cecil schema extraction classifies origin accurately
        var monoSchemas = MonoBehaviourStubGenerator.BuildSchemasFromAssemblyFile(monoDllPath);
        var il2CppSchemas = MonoBehaviourStubGenerator.BuildSchemasFromAssemblyFile(il2CppDllPath);

        var monoSchema = Assert.Single(monoSchemas, s => s.ClassName == "HeroController");
        Assert.Equal(ScriptSourceOrigin.MonoAssembly, monoSchema.SourceOrigin);
        Assert.Contains(monoSchema.Fields, f => f.Name == "maxHealth");
        Assert.Contains(monoSchema.Fields, f => f.Name == "_secretArmor" && !f.IsPublic);
        Assert.Contains(monoSchema.Fields, f => f.Name == "baseId"); // inherited serialized field flattened!
        Assert.Contains(monoSchema.Fields, f => f.Name == "onDamaged" && f.IsUnityEvent);
        Assert.Contains(monoSchema.Fields, f => f.Name == "polyEffect" && f.IsSerializeReference);
        Assert.Contains(monoSchema.NestedTypes!, n => n.TypeName == "LoadoutSlot" && n.IsStruct);
        Assert.Contains(monoSchema.NestedTypes!, n => n.TypeName == "AbilityData" && !n.IsStruct);
        Assert.Contains(monoSchema.NestedEnums!, e => e.EnumName == "DamageKind");

        var il2CppSchema = Assert.Single(il2CppSchemas, s => s.ClassName == "BossEncounter");
        Assert.Equal(ScriptSourceOrigin.Il2CppDummyDll, il2CppSchema.SourceOrigin);
        Assert.Contains(il2CppSchema.Fields, f => f.Name == "stageThresholds");
        Assert.Contains(il2CppSchema.Fields, f => f.Name == "_enrageTimer" && !f.IsPublic);

        // Verify provenance header parsing
        var il2CppStub = MonoBehaviourStubGenerator.GeneratePreview(il2CppSchema);
        Assert.Equal(ScriptRecoveryKind.StructuralStub, il2CppStub.RecoveryKind);
        Assert.Equal(ScriptSourceOrigin.Il2CppDummyDll, il2CppStub.SourceOrigin);
        Assert.Contains("// RecoveryKind: StructuralStub", il2CppStub.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("// SourceOrigin: Il2CppDummyDll", il2CppStub.CSharpSource, StringComparison.Ordinal);
        Assert.Contains("original runtime behavior is not recovered", il2CppStub.CSharpSource, StringComparison.Ordinal);
        var parsedHeader = MonoBehaviourStubGenerator.ParseScriptRecoveryHeader(il2CppStub.CSharpSource);
        Assert.Equal(ScriptRecoveryKind.StructuralStub, parsedHeader.RecoveryKind);
        Assert.Equal(ScriptSourceOrigin.Il2CppDummyDll, parsedHeader.SourceOrigin);

        // Export a Unity scene referencing IL2CPP MonoBehaviour + Mono MonoBehaviour + TypeTree-only MonoBehaviour
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-scripts-scene", "2022.3.62f3");

        var il2CppScript = CreateSyntheticMonoScript(sf, 10, "Demo.Combat", "BossEncounter", "SyntheticIl2Cpp.dll");
        var monoScript = CreateSyntheticMonoScript(sf, 11, "Demo.Player", "HeroController", "SyntheticGame.dll");
        var dumpedOnlyScript = CreateSyntheticMonoScript(sf, 12, "Demo.World", "DoorTrigger", "Assembly-CSharp.dll");

        var rootGo = CreateSyntheticGameObject(sf, 100, "EncounterRoot", true, 0);
        var rootTr = CreateSyntheticTransform(sf, 101, rootGo, null, Vector3.Zero);
        var bossMb = CreateSyntheticMonoBehaviour(sf, 102, rootGo, il2CppScript);
        var heroMb = CreateSyntheticMonoBehaviour(sf, 103, rootGo, monoScript);
        var doorMb = CreateSyntheticMonoBehaviour(sf, 104, rootGo, dumpedOnlyScript);
        AttachComponents(rootGo, rootTr, bossMb, heroMb, doorMb);

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, doorMb))
            {
                return new OrderedDictionary
                {
                    ["doorId"] = "Gate_A",
                    ["openSpeed"] = 2.5f,
                    ["isLocked"] = true
                };
            }
            return new OrderedDictionary { ["m_Enabled"] = (byte)1 };
        }

        string projectDir = Path.Combine(_tempRoot, "unity_project_with_stubs");
        var exporter = new UnityProjectExporterService();
        var exportRes = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = projectDir,
            SceneName = "ScriptRecoveryScene",
            UnityVersion = "2022.3.62f3",
            ScriptRecoveryMode = UnityProjectScriptRecoveryMode.StubsForMissing,
            GenerateMonoBehaviourStubs = true,
            Il2CppDummyDllDirectory = il2CppDir,
            ManagedAssembliesDirectory = monoDir,
            WriteManifest = true,
            MonoBehaviourFieldProvider = MbFields
        });

        Assert.True(exportRes.Success, exportRes.ErrorMessage);
        Assert.NotNull(exportRes.Manifest);

        var summary = exportRes.Manifest!.ScriptRecoverySummary;
        Assert.Equal(3, summary.StructuralStubCount);
        Assert.Equal(0, summary.RecoveredSourceCount);
        Assert.Equal(0, summary.UnavailableCount);

        // Verify deterministic GUIDs in .cs.meta match scene YAML m_Script references!
        string sceneYaml = File.ReadAllText(exportRes.SceneFilePath);
        string expectedBossGuid = UnityProjectGuidUtility.ComputeScriptGuid("SyntheticIl2Cpp.dll", "Demo.Combat", "BossEncounter");
        string expectedHeroGuid = UnityProjectGuidUtility.ComputeScriptGuid("SyntheticGame.dll", "Demo.Player", "HeroController");
        string expectedDoorGuid = UnityProjectGuidUtility.ComputeScriptGuid("Assembly-CSharp.dll", "Demo.World", "DoorTrigger");
        Assert.Contains($"guid: {expectedBossGuid}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"guid: {expectedHeroGuid}", sceneYaml, StringComparison.Ordinal);
        Assert.Contains($"guid: {expectedDoorGuid}", sceneYaml, StringComparison.Ordinal);

        Assert.Contains(exportRes.Manifest.ScriptsReferenced, s => s.ClassName == "BossEncounter" && s.RecoveryKind == ScriptRecoveryKind.StructuralStub && s.SourceOrigin == ScriptSourceOrigin.Il2CppDummyDll && s.DeterministicGuid == expectedBossGuid);
        Assert.Contains(exportRes.Manifest.ScriptsReferenced, s => s.ClassName == "HeroController" && s.RecoveryKind == ScriptRecoveryKind.StructuralStub && s.SourceOrigin == ScriptSourceOrigin.MonoAssembly && s.DeterministicGuid == expectedHeroGuid);
        Assert.Contains(exportRes.Manifest.ScriptsReferenced, s => s.ClassName == "DoorTrigger" && s.RecoveryKind == ScriptRecoveryKind.StructuralStub && s.SourceOrigin == ScriptSourceOrigin.DumpedFields && s.DeterministicGuid == expectedDoorGuid);

        // Real C# compiler check: verify all generated stubs compile cleanly via dotnet build with ZERO CS* errors!
        var roundtripSvc = new UnityEditorRoundtripAutomationService();
        var compileReport = roundtripSvc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = projectDir,
            SkipAutoDiscovery = true,
            AllowOfflineValidationWhenEditorUnavailable = true,
            ValidateCSharpStubCompilation = true,
            ValidateMultiResolutionUi = false
        });

        Assert.True(compileReport.ScriptCompilationChecked);
        Assert.True(compileReport.ScriptCompilationPassed, string.Join(Environment.NewLine, compileReport.ScriptCompilationErrors));
        Assert.Empty(compileReport.ScriptCompilationErrors);
        Assert.Equal(3, compileReport.Counts.ScriptsStructuralStub);
        Assert.Equal(0, compileReport.Counts.ScriptsRecoveredSource);
        Assert.True(compileReport.Passed, compileReport.SummaryMessage);

        // Verify CSharpProjectExporterService differentiates Mono RecoveredSource vs IL2CPP StructuralStub!
        var csExporter = new CSharpProjectExporterService();

        var monoCsOut = Path.Combine(_tempRoot, "cs_mono_export");
        var monoCsRes = csExporter.Export(new CSharpProjectExportOptions
        {
            OutputDirectory = monoCsOut,
            ProjectName = "MonoRecovered",
            ManagedDirectories = new[] { monoDir },
            SelectedAssemblyNames = new[] { "SyntheticGame" },
            CopyReferenceDlls = false
        });
        Assert.True(monoCsRes.Success, monoCsRes.ErrorMessage);
        Assert.True(monoCsRes.RecoveredSourceCount > 0);
        Assert.Equal(0, monoCsRes.StructuralStubCount);
        Assert.Equal(ScriptRecoveryKind.RecoveredSource, monoCsRes.PrimaryRecoveryKind);
        Assert.True(File.Exists(monoCsRes.ReportPath));
        string monoReportJson = File.ReadAllText(monoCsRes.ReportPath);
        Assert.Contains("\"RecoveredSource\"", monoReportJson, StringComparison.Ordinal);

        var il2CppCsOut = Path.Combine(_tempRoot, "cs_il2cpp_export");
        var il2CppCsRes = csExporter.Export(new CSharpProjectExportOptions
        {
            OutputDirectory = il2CppCsOut,
            ProjectName = "Il2CppStubs",
            DummyDllDirectories = new[] { il2CppDir },
            SelectedAssemblyNames = new[] { "SyntheticIl2Cpp" },
            EmitCompilableMonoBehaviourStubsForIl2Cpp = true,
            CopyReferenceDlls = false
        });
        Assert.True(il2CppCsRes.Success, il2CppCsRes.ErrorMessage);
        Assert.Equal(0, il2CppCsRes.RecoveredSourceCount);
        Assert.True(il2CppCsRes.StructuralStubCount > 0);
        Assert.Equal(ScriptRecoveryKind.StructuralStub, il2CppCsRes.PrimaryRecoveryKind);
        string il2CppReportJson = File.ReadAllText(il2CppCsRes.ReportPath);
        Assert.Contains("\"StructuralStub\"", il2CppReportJson, StringComparison.Ordinal);
    }

    // =========================================================================
    // 4. Built-in / URP / HDRP Roundtrip Automation (Offline Honest + Simulated Batchmode)
    // =========================================================================

    [Theory]
    [InlineData(UnityProjectRenderPipelineMode.BuiltIn, "BuiltIn", "Standard")]
    [InlineData(UnityProjectRenderPipelineMode.Urp, "URP", "Universal Render Pipeline/Lit")]
    [InlineData(UnityProjectRenderPipelineMode.Hdrp, "HDRP", "HDRP/Lit")]
    public void UnityEditorRoundtripAutomation_VerifiesBuiltInUrpHdrpOfflineAndSimulatedBatchmode(
        UnityProjectRenderPipelineMode pipelineMode,
        string expectedPipelineLabel,
        string sourceShaderName)
    {
        string projDir = ExportFullSyntheticPipelineProject(pipelineMode, sourceShaderName, $"pipe_{expectedPipelineLabel}");
        string reportOutPath = Path.Combine(_tempRoot, $"report_{expectedPipelineLabel}.json");

        var svc = new UnityEditorRoundtripAutomationService();

        // A) Honest Offline Verification (no Unity Editor installed / discovery skipped)
        var offlineReport = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = projDir,
            ReportOutputPath = reportOutPath,
            SkipAutoDiscovery = true,
            AllowOfflineValidationWhenEditorUnavailable = true,
            ValidateCSharpStubCompilation = true,
            ValidateMultiResolutionUi = true
        });

        Assert.Equal(UnityEditorExecutionStatus.OfflineValidatedEditorNotInstalled, offlineReport.EditorExecutionStatus);
        Assert.True(offlineReport.Passed, offlineReport.SummaryMessage);
        Assert.Equal(expectedPipelineLabel, offlineReport.Counts.VerifiedPipeline);
        Assert.Equal(0, offlineReport.Counts.PinkErrorMaterials);
        Assert.Equal(0, offlineReport.Counts.NullShaderMaterials);
        Assert.Equal(0, offlineReport.UnresolvedGuidReferences);
        Assert.True(offlineReport.YamlFilesChecked > 0);
        Assert.True(offlineReport.MetaFilesChecked > 0);
        Assert.True(offlineReport.UxmlFilesValidated >= 1);
        Assert.True(offlineReport.UssFilesValidated >= 1);
        Assert.True(offlineReport.ScriptCompilationChecked);
        Assert.True(offlineReport.ScriptCompilationPassed, string.Join("; ", offlineReport.ScriptCompilationErrors));
        Assert.True(File.Exists(reportOutPath));

        using (var parsed = JsonDocument.Parse(File.ReadAllText(reportOutPath)))
        {
            Assert.Equal("OfflineValidatedEditorNotInstalled", parsed.RootElement.GetProperty("editorExecutionStatus").GetString());
            Assert.True(parsed.RootElement.GetProperty("passed").GetBoolean());
        }

        // B) --require-editor honesty test: must fail honestly instead of faking success
        var requireEditorReport = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = projDir,
            SkipAutoDiscovery = true,
            AllowOfflineValidationWhenEditorUnavailable = false,
            ValidateCSharpStubCompilation = false,
            ValidateMultiResolutionUi = false
        });
        Assert.Equal(UnityEditorExecutionStatus.UnityEditorFailed, requireEditorReport.EditorExecutionStatus);
        Assert.False(requireEditorReport.Passed);
        Assert.Contains(requireEditorReport.LossRegister, l => l.Code == "UnityEditorNotInstalled");

        // C) Simulated Real Unity Editor Batchmode (Success path)
        string fakeEditorExe = Path.Combine(_tempRoot, $"FakeUnity_{expectedPipelineLabel}.exe");
        File.WriteAllText(fakeEditorExe, "placeholder");

        UnityEditorProcessInvocation? capturedInvocation = null;
        var simSuccessReport = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = projDir,
            ExplicitUnityEditorPath = fakeEditorExe,
            ValidateCSharpStubCompilation = false,
            ValidateMultiResolutionUi = true,
            ProcessRunnerOverride = (inv, _) =>
            {
                capturedInvocation = inv;
                File.WriteAllText(inv.LogFilePath, "Batchmode import completed.\nRefresh completed in 0.42s.\n");
                string activeRp = expectedPipelineLabel switch
                {
                    "URP" => "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset:ExportedURPAsset",
                    "HDRP" => "UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset:ExportedHDRPAsset",
                    _ => ""
                };
                string verifierJson = JsonSerializer.Serialize(new
                {
                    unityVersion = "2022.3.62f3",
                    effectiveRenderPipeline = expectedPipelineLabel,
                    activeRenderPipelineAsset = activeRp,
                    totalMaterials = 1,
                    pinkErrorMaterials = 0,
                    nullShaderMaterials = 0,
                    totalTextures = 1,
                    srgbTextures = 1,
                    totalMeshes = 1,
                    missingFbxMeshes = 0,
                    sceneGameObjects = 3,
                    missingScripts = 0,
                    uiCanvasCount = 1,
                    tmpComponentCount = 1,
                    uiToolkitAssetCount = 2,
                    recoveredScriptsCount = 0,
                    approximateScriptsCount = 0,
                    structuralStubScriptsCount = 1,
                    verifierErrorCount = 0,
                    verifierErrors = Array.Empty<string>()
                });
                File.WriteAllText(Path.Combine(inv.ProjectDirectory, "srp_roundtrip_report.json"), verifierJson);
                return new UnityEditorProcessResult(0, "ok", "");
            }
        });

        Assert.NotNull(capturedInvocation);
        Assert.Contains("-batchmode -nographics -quit", capturedInvocation!.Arguments, StringComparison.Ordinal);
        Assert.Contains("-executeMethod UnitySrpRoundtripVerifier.Run", capturedInvocation.Arguments, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(projDir, "Assets", "Editor", "UnitySrpRoundtripVerifier.cs")));
        Assert.Equal(UnityEditorExecutionStatus.ExecutedInUnityEditor, simSuccessReport.EditorExecutionStatus);
        Assert.True(simSuccessReport.Passed, simSuccessReport.SummaryMessage);
        Assert.Equal(expectedPipelineLabel, simSuccessReport.Counts.VerifiedPipeline);
        Assert.Equal(1, simSuccessReport.Counts.VerifiedUiCanvases);
        Assert.Equal(1, simSuccessReport.Counts.VerifiedTmpComponents);
        Assert.Equal(2, simSuccessReport.Counts.VerifiedUiToolkitAssets);

        // D) Simulated Real Unity Editor Batchmode (Failure path: CS compile error + FBX error + pink material)
        var simFailReport = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = projDir,
            ExplicitUnityEditorPath = fakeEditorExe,
            ValidateCSharpStubCompilation = false,
            ValidateMultiResolutionUi = false,
            ProcessRunnerOverride = (inv, _) =>
            {
                File.WriteAllText(inv.LogFilePath,
                    "Assets/Scripts/Broken.cs(10,5): error CS1002: ; expected\nImportFBX Errors: corrupt mesh\n");
                string verifierJson = JsonSerializer.Serialize(new
                {
                    effectiveRenderPipeline = expectedPipelineLabel,
                    totalMaterials = 1,
                    pinkErrorMaterials = 1,
                    nullShaderMaterials = 0,
                    totalMeshes = 1,
                    missingFbxMeshes = 1,
                    sceneGameObjects = 3,
                    missingScripts = 1,
                    verifierErrorCount = 0,
                    verifierErrors = Array.Empty<string>()
                });
                File.WriteAllText(Path.Combine(inv.ProjectDirectory, "srp_roundtrip_report.json"), verifierJson);
                return new UnityEditorProcessResult(1, "", "failed");
            }
        });

        Assert.Equal(UnityEditorExecutionStatus.UnityEditorFailed, simFailReport.EditorExecutionStatus);
        Assert.False(simFailReport.Passed);
        Assert.Contains(simFailReport.LossRegister, l => l.LossCategory == UnityReconstructionLossCategory.CompilationError && l.Code == "UnityEditorCompileError");
        Assert.Contains(simFailReport.LossRegister, l => l.LossCategory == UnityReconstructionLossCategory.ImportError && l.Code == "UnityEditorImportError");
        Assert.Contains(simFailReport.LossRegister, l => l.LossCategory == UnityReconstructionLossCategory.ImportError && l.Code == "PinkErrorMaterials");
        Assert.Contains(simFailReport.LossRegister, l => l.LossCategory == UnityReconstructionLossCategory.MissingReference && l.Code == "MissingMonoBehaviourScripts");

        // E) Negative offline corruption detection (broken UXML + dangling GUID)
        string brokenProjDir = ExportFullSyntheticPipelineProject(pipelineMode, sourceShaderName, $"pipe_corrupt_{expectedPipelineLabel}");
        File.WriteAllText(Path.Combine(brokenProjDir, "Assets", "UI", "HudView.uxml"), "<ui:UXML><broken></ui:UXML>");
        string sceneFile = Directory.GetFiles(Path.Combine(brokenProjDir, "Assets", "Scenes"), "*.unity").First();
        File.AppendAllText(sceneFile, "\n  m_ExtraBrokenRef: {fileID: 2100000, guid: deadbeefdeadbeefdeadbeefdeadbeef, type: 2}\n");

        var corruptReport = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = brokenProjDir,
            SkipAutoDiscovery = true,
            AllowOfflineValidationWhenEditorUnavailable = true,
            ValidateCSharpStubCompilation = false,
            ValidateMultiResolutionUi = false
        });
        Assert.Equal(UnityEditorExecutionStatus.OfflineValidationFailed, corruptReport.EditorExecutionStatus);
        Assert.False(corruptReport.Passed);
        Assert.True(corruptReport.UnresolvedGuidReferences >= 1);
        Assert.Contains(corruptReport.LossRegister, l => l.Code == "InvalidUxmlDocument");
        Assert.Contains(corruptReport.LossRegister, l => l.Code == "UnresolvedExternalGuid");
    }

    // =========================================================================
    // 5. CLI Integration (`unity-roundtrip` command & `export-scene` new flags)
    // =========================================================================

    [Fact]
    public void CliSceneExportAndUnityRoundtrip_IntegratesNewFlagsAndCommandCleanly()
    {
        // Verify help documentation exposes new options & command
        using (var helpOut = new StringWriter())
        using (var helpErr = new StringWriter())
        {
            Assert.Equal(0, CliRunner.Run(new[] { "export-scene", "--help" }, helpOut, helpErr));
            string help = helpOut.ToString();
            Assert.Contains("--script-recovery-mode", help, StringComparison.Ordinal);
            Assert.Contains("--generate-stubs", help, StringComparison.Ordinal);
            Assert.Contains("--il2cpp-dummy-dir", help, StringComparison.Ordinal);
            Assert.Contains("--validate-ui-resolutions", help, StringComparison.Ordinal);
            Assert.Contains("--verify-unity-editor", help, StringComparison.Ordinal);
            Assert.Contains("--roundtrip-report", help, StringComparison.Ordinal);
        }

        using (var rtHelpOut = new StringWriter())
        using (var rtHelpErr = new StringWriter())
        {
            Assert.Equal(0, CliRunner.Run(new[] { "unity-roundtrip", "--help" }, rtHelpOut, rtHelpErr));
            Assert.Contains("--require-editor", rtHelpOut.ToString(), StringComparison.Ordinal);
        }

        string projDir = ExportFullSyntheticPipelineProject(UnityProjectRenderPipelineMode.Urp, "Universal Render Pipeline/Lit", "cli_roundtrip_urp");
        string reportFile = Path.Combine(_tempRoot, "cli_rt_report.json");

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            int exit = CliRunner.Run(new[]
            {
                "unity-roundtrip", projDir,
                "--skip-auto-discovery",
                "--report", reportFile,
                "--json"
            }, stdout, stderr);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(reportFile));
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("OfflineValidatedEditorNotInstalled", doc.RootElement.GetProperty("editorExecutionStatus").GetString());
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal("URP", doc.RootElement.GetProperty("counts").GetProperty("verifiedPipeline").GetString());
        }

        // Verify --require-editor returns exit code 1 when Unity Editor is not available
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            int exit = CliRunner.Run(new[]
            {
                "unity-roundtrip", projDir,
                "--skip-auto-discovery",
                "--require-editor",
                "--no-stub-compile-check"
            }, stdout, stderr);

            Assert.Equal(1, exit);
            Assert.Contains("UnityEditorNotInstalled", stdout.ToString(), StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // 6. Real Memory-Less Streaming Benchmarks -> scratch/benchmarks/unity-reconstruction/benchmarks.json
    // =========================================================================

    [Fact]
    public void Benchmarks_MemoryLessStreamingThroughputAndAllocationAudit()
    {
        // 1) Large UI Toolkit UXML/USS streaming export (500 elements + 200 USS rules)
        var (uiToolkitMs, uiToolkitAlloc, uiToolkitElements, uiToolkitRules) = BenchmarkLargeUiToolkitExport();

        // 2) Multi-Resolution UI validation throughput (600 UI elements x 6 standard resolutions = 3,600 rect evaluations)
        var (uiValMs, uiValAlloc, uiValEvals) = BenchmarkMultiResolutionUiValidation();

        // 3) Bulk 200 MonoBehaviour structural stub generation throughput & allocation
        var (stubMs, stubAlloc, stubCount) = BenchmarkBulkStubGeneration();

        // 4) Built-in / URP / HDRP offline integrity audit throughput & allocation
        var (auditMs, auditAlloc, auditedProjects) = BenchmarkPipelineIntegrityAudit();

        Assert.Equal(500, uiToolkitElements);
        Assert.Equal(200, uiToolkitRules);
        Assert.Equal(3600, uiValEvals);
        Assert.Equal(200, stubCount);
        Assert.Equal(3, auditedProjects);

        // Persist real benchmark JSON to gitignored scratch/benchmarks/unity-reconstruction/benchmarks.json
        string? repoRoot = LocateRepositoryRoot();
        if (!string.IsNullOrEmpty(repoRoot))
        {
            string benchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "unity-reconstruction");
            Directory.CreateDirectory(benchDir);
            string benchPath = Path.Combine(benchDir, "benchmarks.json");

            var payload = new
            {
                generatedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                uiToolkitStreamingExport = new
                {
                    elementCount = uiToolkitElements,
                    ussRuleCount = uiToolkitRules,
                    elapsedMs = Math.Round(uiToolkitMs, 3),
                    allocatedBytes = uiToolkitAlloc,
                    elementsPerSecond = Math.Round(uiToolkitElements / Math.Max(0.001, uiToolkitMs / 1000.0), 1),
                    bytesPerElement = Math.Round((double)uiToolkitAlloc / uiToolkitElements, 1)
                },
                multiResolutionUiValidation = new
                {
                    elementsPerResolution = 600,
                    resolutionCount = 6,
                    totalRectEvaluations = uiValEvals,
                    elapsedMs = Math.Round(uiValMs, 3),
                    allocatedBytes = uiValAlloc,
                    evaluationsPerSecond = Math.Round(uiValEvals / Math.Max(0.001, uiValMs / 1000.0), 1),
                    bytesPerEvaluation = Math.Round((double)uiValAlloc / uiValEvals, 1)
                },
                bulkMonoBehaviourStubGeneration = new
                {
                    stubCount,
                    elapsedMs = Math.Round(stubMs, 3),
                    allocatedBytes = stubAlloc,
                    stubsPerSecond = Math.Round(stubCount / Math.Max(0.001, stubMs / 1000.0), 1),
                    bytesPerStub = Math.Round((double)stubAlloc / stubCount, 1)
                },
                pipelineIntegrityAudit = new
                {
                    pipelines = new[] { "BuiltIn", "URP", "HDRP" },
                    projectCount = auditedProjects,
                    elapsedMs = Math.Round(auditMs, 3),
                    allocatedBytes = auditAlloc,
                    projectsPerSecond = Math.Round(auditedProjects / Math.Max(0.001, auditMs / 1000.0), 1)
                }
            };

            File.WriteAllText(
                benchPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            Assert.True(File.Exists(benchPath));
        }
    }

    // =========================================================================
    // Benchmark Helpers
    // =========================================================================

    private (double ElapsedMs, long AllocatedBytes, int Elements, int Rules) BenchmarkLargeUiToolkitExport()
    {
        const int elementCount = 500;
        const int ruleCount = 200;

        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-bench-uitk", "6000.0.45f1");
        var uiDocScript = CreateSyntheticMonoScript(sf, 10, "UnityEngine.UIElements", "UIDocument", "UnityEngine.UIElementsModule");
        var vtaScript = CreateSyntheticMonoScript(sf, 11, "UnityEngine.UIElements", "VisualTreeAsset", "UnityEngine.UIElementsModule");
        var ussScript = CreateSyntheticMonoScript(sf, 12, "UnityEngine.UIElements", "StyleSheet", "UnityEngine.UIElementsModule");

        var ussMb = CreateSyntheticMonoBehaviour(sf, 20, null, ussScript, "BenchStyles");
        var vtaMb = CreateSyntheticMonoBehaviour(sf, 21, null, vtaScript, "BenchLayout");
        var hostGo = CreateSyntheticGameObject(sf, 30, "BenchDoc", true, 5);
        var hostTr = CreateSyntheticTransform(sf, 31, hostGo, null, Vector3.Zero);
        var uiDoc = CreateSyntheticMonoBehaviour(sf, 32, hostGo, uiDocScript);
        AttachComponents(hostGo, hostTr, uiDoc);

        var elements = new object[elementCount];
        elements[0] = new OrderedDictionary
        {
            ["m_Id"] = 1, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
            ["m_FullTypeName"] = "UnityEngine.UIElements.VisualElement",
            ["m_Properties"] = new[] { "name", "BenchRoot" }
        };
        for (int i = 1; i < elementCount; i++)
        {
            elements[i] = new OrderedDictionary
            {
                ["m_Id"] = i + 1,
                ["m_ParentId"] = 1,
                ["m_OrderInDocument"] = i,
                ["m_FullTypeName"] = (i % 5 == 0) ? "Bench.Ui.CustomTile" : "UnityEngine.UIElements.Label",
                ["m_Classes"] = new[] { $"rule-{i % ruleCount}" },
                ["m_Properties"] = new[] { "name", $"Elem_{i}", "text", $"Item {i}" }
            };
        }

        var rules = new object[ruleCount];
        var selectors = new object[ruleCount];
        for (int r = 0; r < ruleCount; r++)
        {
            rules[r] = new OrderedDictionary
            {
                ["m_Properties"] = new object[]
                {
                    new OrderedDictionary { ["m_Name"] = "width", ["m_Values"] = new object[] { Val(3, 0) } },
                    new OrderedDictionary { ["m_Name"] = "color", ["m_Values"] = new object[] { Val(4, 0) } },
                    new OrderedDictionary { ["m_Name"] = "opacity", ["m_Values"] = new object[] { Val(2, 0) } }
                }
            };
            selectors[r] = new OrderedDictionary
            {
                ["ruleIndex"] = r,
                ["m_Selectors"] = new object[]
                {
                    new OrderedDictionary
                    {
                        ["m_PreviousRelationship"] = 0,
                        ["m_Parts"] = new object[]
                        {
                            new OrderedDictionary { ["m_Type"] = 3, ["m_Value"] = $"rule-{r}" }
                        }
                    }
                }
            };
        }

        var vtaFields = new OrderedDictionary
        {
            ["stylesheets"] = new object[] { PPtrDict(ussMb.m_PathID) },
            ["m_VisualElementAssets"] = elements
        };
        var ussFields = new OrderedDictionary
        {
            ["floats"] = new[] { 0.9f },
            ["dimensions"] = new object[] { new OrderedDictionary { ["value"] = 120f, ["unit"] = 1 } },
            ["colors"] = new object[] { new Color(0.25f, 0.5f, 0.75f, 1f) },
            ["m_Rules"] = rules,
            ["m_ComplexSelectors"] = selectors
        };
        var docFields = new OrderedDictionary { ["sourceAsset"] = PPtrDict(vtaMb.m_PathID) };

        OrderedDictionary? Provider(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, uiDoc)) return docFields;
            if (ReferenceEquals(mb, vtaMb)) return vtaFields;
            if (ReferenceEquals(mb, ussMb)) return ussFields;
            return null;
        }

        var exporter = new UnityProjectExporterService();
        // Warmup
        exporter.ExportSceneToUnityProject(new[] { hostGo }, new UnityProjectExportOptions
        {
            OutputDirectory = Path.Combine(_tempRoot, "bench_uitk_warm"),
            SceneName = "Warm",
            WriteManifest = false,
            MonoBehaviourFieldProvider = Provider
        });

        string outDir = Path.Combine(_tempRoot, "bench_uitk_run");
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var res = exporter.ExportSceneToUnityProject(new[] { hostGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = "BenchUiTk",
            WriteManifest = false,
            MonoBehaviourFieldProvider = Provider
        });
        sw.Stop();
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(res.Success, res.ErrorMessage);
        Assert.True(UiMultiResolutionValidator.ValidateUxmlFile(Path.Combine(outDir, "Assets", "UI", "BenchLayout.uxml")).IsValid);
        Assert.True(UiMultiResolutionValidator.ValidateUssFile(Path.Combine(outDir, "Assets", "UI", "BenchStyles.uss")).IsValid);
        return (sw.Elapsed.TotalMilliseconds, allocDelta, elementCount, ruleCount);
    }

    private static (double ElapsedMs, long AllocatedBytes, int Evaluations) BenchmarkMultiResolutionUiValidation()
    {
        var root = new UiValidationNode
        {
            Name = "BenchCanvas",
            HierarchyPath = "BenchCanvas",
            HasCanvas = true,
            CanvasScaler = new UiCanvasScalerConfig
            {
                ScaleMode = UiScaleMode.ScaleWithScreenSize,
                ReferenceResolutionX = 1920f,
                ReferenceResolutionY = 1080f,
                ScreenMatchMode = UiScreenMatchMode.MatchWidthOrHeight,
                MatchWidthOrHeight = 0.5f
            },
            AnchorMin = Vector2.Zero,
            AnchorMax = new Vector2(1f, 1f),
            SizeDelta = Vector2.Zero
        };

        // 599 child nodes + 1 canvas root = 600 UI elements
        for (int i = 0; i < 599; i++)
        {
            float col = (i % 10) * 0.09f + 0.05f;
            float row = ((i / 10) % 10) * 0.09f + 0.05f;
            root.Children.Add(new UiValidationNode
            {
                Name = $"Cell_{i}",
                HierarchyPath = $"BenchCanvas/Cell_{i}",
                AnchorMin = new Vector2(col, row),
                AnchorMax = new Vector2(col + 0.08f, row + 0.08f),
                SizeDelta = Vector2.Zero,
                HasGraphic = true
            });
        }

        // Warmup
        _ = UiMultiResolutionValidator.ValidateCanvasNodes(new[] { root });

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var report = UiMultiResolutionValidator.ValidateCanvasNodes(new[] { root });
        sw.Stop();
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.True(report.Passed);
        int evals = report.PerResolutionResults.Sum(static r => r.ElementsEvaluated);
        return (sw.Elapsed.TotalMilliseconds, allocDelta, evals);
    }

    private static (double ElapsedMs, long AllocatedBytes, int StubCount) BenchmarkBulkStubGeneration()
    {
        const int count = 200;
        var schemas = new MonoBehaviourStubSchema[count];
        for (int i = 0; i < count; i++)
        {
            schemas[i] = new MonoBehaviourStubSchema(
                ClassName: $"BenchComponent{i}",
                NamespaceName: "Bench.Gameplay",
                AssemblyName: "Assembly-CSharp.dll",
                Fields: new List<MonoBehaviourStubFieldDescriptor>
                {
                    new("health", "float"),
                    new("rank", "SInt32"),
                    new("_secretId", "string", IsPublic: false),
                    new("waypoints", "vector", IsCollection: true, UseListCollection: true, ElementUnityTypeName: "Vector3f"),
                    new("onReady", "UnityEvent", IsUnityEvent: true),
                    new("customData", $"Payload{i}")
                },
                NestedTypes: new List<MonoBehaviourStubNestedTypeDescriptor>
                {
                    new($"Payload{i}", new List<MonoBehaviourStubFieldDescriptor>
                    {
                        new("weight", "float"),
                        new("active", "bool")
                    }, IsStruct: (i % 2 == 0))
                },
                SourceOrigin: ScriptSourceOrigin.Il2CppDummyDll,
                NestedEnums: new List<MonoBehaviourStubEnumDescriptor>
                {
                    new($"State{i}", new List<(string Name, long Value)> { ("Idle", 0), ("Active", 1), ("Done", 2) })
                });
        }

        // Warmup
        _ = MonoBehaviourStubGenerator.GeneratePreview(schemas[0]);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            var res = MonoBehaviourStubGenerator.GeneratePreview(schemas[i]);
            Assert.True(res.CSharpSource.Length > 0);
        }
        sw.Stop();
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sw.Elapsed.TotalMilliseconds, allocDelta, count);
    }

    private (double ElapsedMs, long AllocatedBytes, int ProjectCount) BenchmarkPipelineIntegrityAudit()
    {
        var dirs = new[]
        {
            ExportFullSyntheticPipelineProject(UnityProjectRenderPipelineMode.BuiltIn, "Standard", "bench_audit_builtin"),
            ExportFullSyntheticPipelineProject(UnityProjectRenderPipelineMode.Urp, "Universal Render Pipeline/Lit", "bench_audit_urp"),
            ExportFullSyntheticPipelineProject(UnityProjectRenderPipelineMode.Hdrp, "HDRP/Lit", "bench_audit_hdrp")
        };

        var svc = new UnityEditorRoundtripAutomationService();
        // Warmup
        _ = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
        {
            ProjectDirectory = dirs[0],
            SkipAutoDiscovery = true,
            ValidateCSharpStubCompilation = false,
            ValidateMultiResolutionUi = true
        });

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        foreach (var dir in dirs)
        {
            var r = svc.RunRoundtripVerification(new UnityEditorRoundtripOptions
            {
                ProjectDirectory = dir,
                SkipAutoDiscovery = true,
                ValidateCSharpStubCompilation = false,
                ValidateMultiResolutionUi = true
            });
            Assert.True(r.Passed, r.SummaryMessage);
        }
        sw.Stop();
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sw.Elapsed.TotalMilliseconds, allocDelta, dirs.Length);
    }

    // =========================================================================
    // Synthetic Fixture & Assembly Builders
    // =========================================================================

    private string ExportFullSyntheticPipelineProject(
        UnityProjectRenderPipelineMode pipelineMode,
        string shaderName,
        string folderName)
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, $"CAB-{folderName}", "2022.3.62f3");

        var tex = CreateSolidRgbaTexture2D(sf, 10, "T_Surface_Albedo", 180, 170, 160, 255);
        var mat = CreateSyntheticMaterial(sf, 11, "Mat_Surface", shaderName, tex);
        var mesh = CreateSyntheticTriangleMesh(sf, 12, "M_UnitTri");

        var scalerScript = CreateSyntheticMonoScript(sf, 20, "UnityEngine.UI", "CanvasScaler", "UnityEngine.UI");
        var tmpScript = CreateSyntheticMonoScript(sf, 21, "TMPro", "TextMeshProUGUI", "Unity.TextMeshPro");
        var uiDocScript = CreateSyntheticMonoScript(sf, 22, "UnityEngine.UIElements", "UIDocument", "UnityEngine.UIElementsModule");
        var vtaScript = CreateSyntheticMonoScript(sf, 23, "UnityEngine.UIElements", "VisualTreeAsset", "UnityEngine.UIElementsModule");
        var ussScript = CreateSyntheticMonoScript(sf, 24, "UnityEngine.UIElements", "StyleSheet", "UnityEngine.UIElementsModule");
        var customScript = CreateSyntheticMonoScript(sf, 25, "Demo.Runtime", "SceneProbe", "Assembly-CSharp.dll");

        var ussMb = CreateSyntheticMonoBehaviour(sf, 30, null, ussScript, "HudStyles");
        var vtaMb = CreateSyntheticMonoBehaviour(sf, 31, null, vtaScript, "HudView");

        var propGo = CreateSyntheticGameObject(sf, 100, "PropMesh", true, 0);
        var propTr = CreateSyntheticTransform(sf, 101, propGo, null, Vector3.Zero);
        var propMf = CreateSyntheticObject<MeshFilter>(sf, 102, ClassIDType.MeshFilter);
        propMf.m_GameObject = CreatePPtr<GameObject>(sf, 0, propGo.m_PathID);
        propMf.m_Mesh = CreatePPtr<Mesh>(sf, 0, mesh.m_PathID);
        var propMr = CreateSyntheticObject<MeshRenderer>(sf, 103, ClassIDType.MeshRenderer);
        propMr.m_GameObject = CreatePPtr<GameObject>(sf, 0, propGo.m_PathID);
        propMr.m_Enabled = true;
        propMr.m_Materials = new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) };
        var probeMb = CreateSyntheticMonoBehaviour(sf, 104, propGo, customScript);
        propGo.m_MeshFilter = propMf;
        propGo.m_MeshRenderer = propMr;
        AttachComponents(propGo, propTr, propMf, propMr, probeMb);

        var canvasGo = CreateSyntheticGameObject(sf, 200, "UiCanvas", true, 5);
        var canvasRt = CreateSyntheticRectTransform(sf, 201, canvasGo, null, Vector2.Zero, Vector2.Zero, Vector2.Zero, new Vector2(1920f, 1080f), new Vector2(0.5f, 0.5f));
        var canvasComp = CreateSyntheticObject<AssetStudio.Object>(sf, 202, ClassIDType.Canvas);
        var scalerMb = CreateSyntheticMonoBehaviour(sf, 203, canvasGo, scalerScript);
        var uiDocMb = CreateSyntheticMonoBehaviour(sf, 204, canvasGo, uiDocScript);
        AttachComponents(canvasGo, canvasRt, canvasComp, scalerMb, uiDocMb);

        var labelGo = CreateSyntheticGameObject(sf, 210, "StatusLabel", true, 5);
        var labelRt = CreateSyntheticRectTransform(sf, 211, labelGo, canvasRt, new Vector2(0.1f, 0.8f), new Vector2(0.9f, 0.95f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var tmpMb = CreateSyntheticMonoBehaviour(sf, 212, labelGo, tmpScript);
        AttachComponents(labelGo, labelRt, tmpMb);
        canvasRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, labelRt.m_PathID) };

        OrderedDictionary? MbFields(MonoBehaviour mb)
        {
            if (ReferenceEquals(mb, probeMb))
            {
                return new OrderedDictionary { ["score"] = 42, ["label"] = "ready" };
            }
            if (ReferenceEquals(mb, scalerMb))
            {
                return new OrderedDictionary
                {
                    ["m_UiScaleMode"] = 1,
                    ["m_ReferenceResolution"] = new Vector2(1920f, 1080f),
                    ["m_MatchWidthOrHeight"] = 0.5f
                };
            }
            if (ReferenceEquals(mb, tmpMb))
            {
                return new OrderedDictionary { ["m_text"] = "Online", ["m_fontSize"] = 28f };
            }
            if (ReferenceEquals(mb, uiDocMb))
            {
                return new OrderedDictionary { ["sourceAsset"] = PPtrDict(vtaMb.m_PathID) };
            }
            if (ReferenceEquals(mb, vtaMb))
            {
                return new OrderedDictionary
                {
                    ["stylesheets"] = new object[] { PPtrDict(ussMb.m_PathID) },
                    ["m_VisualElementAssets"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Id"] = 1, ["m_ParentId"] = 0, ["m_OrderInDocument"] = 0,
                            ["m_FullTypeName"] = "UnityEngine.UIElements.Label",
                            ["m_Properties"] = new[] { "name", "HudBanner", "text", "HUD" }
                        }
                    }
                };
            }
            if (ReferenceEquals(mb, ussMb))
            {
                return new OrderedDictionary
                {
                    ["dimensions"] = new object[] { new OrderedDictionary { ["value"] = 18f, ["unit"] = 1 } },
                    ["m_Rules"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["m_Properties"] = new object[]
                            {
                                new OrderedDictionary { ["m_Name"] = "font-size", ["m_Values"] = new object[] { Val(3, 0) } }
                            }
                        }
                    },
                    ["m_ComplexSelectors"] = new object[]
                    {
                        new OrderedDictionary
                        {
                            ["ruleIndex"] = 0,
                            ["m_Selectors"] = new object[]
                            {
                                new OrderedDictionary
                                {
                                    ["m_PreviousRelationship"] = 0,
                                    ["m_Parts"] = new object[]
                                    {
                                        new OrderedDictionary { ["m_Type"] = 1, ["m_Value"] = "Label" }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            return null;
        }

        string outDir = Path.Combine(_tempRoot, folderName);
        var exporter = new UnityProjectExporterService();
        var res = exporter.ExportSceneToUnityProject(new[] { propGo, canvasGo }, new UnityProjectExportOptions
        {
            OutputDirectory = outDir,
            SceneName = $"Scene_{folderName}",
            UnityVersion = "2022.3.62f3",
            TargetRenderPipeline = pipelineMode,
            ScriptRecoveryMode = UnityProjectScriptRecoveryMode.StubsForMissing,
            GenerateMonoBehaviourStubs = true,
            ValidateMultiResolutionUi = true,
            WriteManifest = true,
            MonoBehaviourFieldProvider = MbFields
        });
        Assert.True(res.Success, res.ErrorMessage);
        return outDir;
    }

    private static string BuildSyntheticManagedAssembly(string tempRoot, string subDirName, bool isIl2CppDummy)
    {
        string buildRoot = Path.Combine(tempRoot, subDirName + "_src");
        string outDir = Path.Combine(tempRoot, subDirName);
        Directory.CreateDirectory(buildRoot);
        Directory.CreateDirectory(outDir);

        string assemblyName = isIl2CppDummy ? "SyntheticIl2Cpp" : "SyntheticGame";

        string unityShim = @"
using System;
namespace UnityEngine
{
    public class Object { public string name; }
    public class Component : Object {}
    public class Behaviour : Component { public bool enabled; }
    public class MonoBehaviour : Behaviour {}
    public class Transform : Component {}
    public class GameObject : Object {}
    public struct Vector3 { public float x, y, z; }
    public struct Color { public float r, g, b, a; }
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute {}
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeReference : Attribute {}
}
namespace UnityEngine.Events
{
    [Serializable] public class UnityEvent {}
    [Serializable] public class UnityEvent<T0> {}
}
";
        File.WriteAllText(Path.Combine(buildRoot, "UnityShim.cs"), unityShim);

        string code = isIl2CppDummy
            ? @"
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

namespace Il2CppDummyDll
{
    [AttributeUsage(AttributeTargets.All)]
    public sealed class FieldOffsetAttribute : Attribute { public string Offset; }
    [AttributeUsage(AttributeTargets.All)]
    public sealed class TokenAttribute : Attribute { public string Token; }
}

namespace Demo.Combat
{
    public class BossEncounter : MonoBehaviour
    {
        [Il2CppDummyDll.FieldOffset(Offset = ""0x18"")]
        public float[] stageThresholds;

        [Il2CppDummyDll.FieldOffset(Offset = ""0x20"")]
        [SerializeField]
        private float _enrageTimer;

        [Il2CppDummyDll.FieldOffset(Offset = ""0x28"")]
        public List<Vector3> spawnPoints;

        [Il2CppDummyDll.Token(Token = ""0x6000001"")]
        public void TriggerStage(int idx) { throw null; }
    }
}
"
            : @"
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

namespace Demo.Player
{
    public interface IEffectPayload {}

    public class EntityBase : MonoBehaviour
    {
        public int baseId;
    }

    public class HeroController : EntityBase
    {
        public enum DamageKind { Physical = 0, Fire = 1, Frost = 2 }

        [Serializable]
        public struct LoadoutSlot
        {
            public int itemId;
            public float cooldown;
        }

        [Serializable]
        public class AbilityData
        {
            public string label;
            public DamageKind damageKind;
        }

        public int maxHealth;

        [SerializeField]
        private float _secretArmor;

        public List<LoadoutSlot> slots;
        public AbilityData primaryAbility;
        public UnityEvent<int> onDamaged;

        [SerializeReference]
        public IEffectPayload polyEffect;

        public int ComputeEffectiveHealth(int bonus)
        {
            return maxHealth + bonus + (int)_secretArmor;
        }
    }
}
";
        File.WriteAllText(Path.Combine(buildRoot, assemblyName + ".cs"), code);

        string csproj = $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AssemblyName>{assemblyName}</AssemblyName>
    <OutputPath>{outDir}\</OutputPath>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <ImplicitUsings>disable</ImplicitUsings>
    <Nullable>disable</Nullable>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
</Project>";
        string csprojPath = Path.Combine(buildRoot, assemblyName + ".csproj");
        File.WriteAllText(csprojPath, csproj);

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{csprojPath}\" -c Release --nologo -v quiet --disable-build-servers",
            WorkingDirectory = buildRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);
        Assert.True(proc.ExitCode == 0, $"Synthetic assembly build failed ({proc.ExitCode}): {stdout}\n{stderr}");
        Assert.True(File.Exists(Path.Combine(outDir, assemblyName + ".dll")));
        return outDir;
    }

    private static string? LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static OrderedDictionary PPtrDict(long pathId, int fileId = 0) => new()
    {
        ["m_FileID"] = fileId,
        ["m_PathID"] = pathId
    };

    private static OrderedDictionary Val(int valueType, int valueIndex) => new()
    {
        ["m_ValueType"] = valueType,
        ["valueIndex"] = valueIndex
    };

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.fullName = fileName;
        sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>()));
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.m_Types = new List<SerializedType>();
        sf.m_RefTypes = new List<SerializedType>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        lock (manager.loadLock)
        {
            manager.assetsFileList.Add(sf);
        }
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType classId) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.AddObject(obj);
        sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)classId, typeID = (int)classId };
        return obj;
    }

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
        => new(fileId, pathId, sf);

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
    {
        var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = Array.Empty<PPtr<Component>>();
        return go;
    }

    private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go, Transform? father, Vector3 localPos)
    {
        var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
        tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        tr.m_LocalPosition = localPos;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new Vector3(1f, 1f, 1f);
        tr.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        return tr;
    }

    private static RectTransform CreateSyntheticRectTransform(
        SerializedFile sf, long pathId, GameObject go, Transform? father,
        Vector2 anchorMin, Vector2 anchorMax, Vector2 anchoredPos, Vector2 sizeDelta, Vector2 pivot)
    {
        var rt = CreateSyntheticObject<RectTransform>(sf, pathId, ClassIDType.RectTransform);
        rt.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        rt.m_LocalPosition = Vector3.Zero;
        rt.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        rt.m_LocalScale = new Vector3(1f, 1f, 1f);
        rt.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
        rt.m_Children = Array.Empty<PPtr<Transform>>();
        rt.m_AnchorMin = anchorMin;
        rt.m_AnchorMax = anchorMax;
        rt.m_AnchoredPosition = anchoredPos;
        rt.m_SizeDelta = sizeDelta;
        rt.m_Pivot = pivot;
        go.m_Transform = rt;
        return rt;
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string ns, string className, string assemblyName)
    {
        var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_Name = className;
        ms.m_Namespace = ns;
        ms.m_ClassName = className;
        ms.m_AssemblyName = assemblyName;
        return ms;
    }

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject? owner, MonoScript script, string name = "")
    {
        var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_GameObject = owner != null ? CreatePPtr<GameObject>(sf, 0, owner.m_PathID) : CreatePPtr<GameObject>(sf, 0, 0);
        mb.m_Enabled = 1;
        mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
        mb.m_Name = name;
        return mb;
    }

    private static void AttachComponents(GameObject go, params AssetStudio.Object[] components)
    {
        var ptrs = new PPtr<Component>[components.Length];
        for (int i = 0; i < components.Length; i++)
        {
            ptrs[i] = CreatePPtr<Component>(go.assetsFile, 0, components[i].m_PathID);
        }
        go.m_Components = ptrs;
    }

    private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a)
    {
        var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = 4;
        tex.m_Height = 4;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_ColorSpace = 1;
        tex.m_TextureSettings = new GLTextureSettings { m_FilterMode = 1, m_Aniso = 1, m_WrapMode = 0 };
        var data = new byte[4 * 4 * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = r; data[i + 1] = g; data[i + 2] = b; data[i + 3] = a;
        }
        tex.image_data = new ResourceReader(data);
        return tex;
    }

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, string shaderName, Texture2D? mainTex)
    {
        var shader = CreateSyntheticObject<Shader>(sf, pathId + 10000, ClassIDType.Shader);
        shader.m_Name = shaderName;
        var parsedShader = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        parsedShader.m_Name = shaderName;
        parsedShader.m_SubShaders = Array.Empty<SerializedSubShader>();
        shader.m_ParsedForm = parsedShader;

        var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = CreatePPtr<Shader>(sf, 0, shader.m_PathID);
        mat.m_Parent = CreatePPtr<Material>(sf, 0, 0);
        mat.m_CustomRenderQueue = 2000;
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = mainTex != null
                ? new[]
                {
                    new KeyValuePair<string, UnityTexEnv>("_MainTex", new UnityTexEnv(CreatePPtr<Texture>(sf, 0, mainTex.m_PathID), new Vector2(1f, 1f), Vector2.Zero)),
                    new KeyValuePair<string, UnityTexEnv>("_BaseMap", new UnityTexEnv(CreatePPtr<Texture>(sf, 0, mainTex.m_PathID), new Vector2(1f, 1f), Vector2.Zero)),
                    new KeyValuePair<string, UnityTexEnv>("_BaseColorMap", new UnityTexEnv(CreatePPtr<Texture>(sf, 0, mainTex.m_PathID), new Vector2(1f, 1f), Vector2.Zero))
                }
                : Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_Floats = new[] { new KeyValuePair<string, float>("_Smoothness", 0.5f) },
            m_Colors = new[] { new KeyValuePair<string, Color>("_Color", new Color(1f, 1f, 1f, 1f)) }
        };
        return mat;
    }

    private static Mesh CreateSyntheticTriangleMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
        mesh.m_Name = name;
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new float[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
        mesh.m_Normals = new float[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f };
        mesh.m_UV0 = new float[] { 0f, 0f, 1f, 0f, 0f, 1f };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };
        var sub = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        sub.firstByte = 0;
        sub.indexCount = 3;
        sub.topology = GfxPrimitiveType.Triangles;
        sub.firstVertex = 0;
        sub.vertexCount = 3;
        mesh.m_SubMeshes = new[] { sub };
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        return mesh;
    }
}
