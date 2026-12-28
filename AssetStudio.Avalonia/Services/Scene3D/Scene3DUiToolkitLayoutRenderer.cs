#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum UiToolkitScaleMode
{
    ConstantPixelSize = 0,
    ConstantPhysicalSize = 1,
    ScaleWithScreenSize = 2
}

public enum UiToolkitFlexDirection
{
    Column = 0,
    ColumnReverse = 1,
    Row = 2,
    RowReverse = 3
}

public enum UiToolkitFlexWrap
{
    NoWrap = 0,
    Wrap = 1,
    WrapReverse = 2
}

public enum UiToolkitJustify
{
    FlexStart = 0,
    Center = 1,
    FlexEnd = 2,
    SpaceBetween = 3,
    SpaceAround = 4,
    SpaceEvenly = 5
}

public enum UiToolkitAlign
{
    Auto = 0,
    FlexStart = 1,
    Center = 2,
    FlexEnd = 3,
    Stretch = 4
}

public enum UiToolkitLengthUnit
{
    Auto = 0,
    Px = 1,
    Percent = 2
}

public readonly record struct UiToolkitLength(float Value, UiToolkitLengthUnit Unit)
{
    public static UiToolkitLength Auto => new(0f, UiToolkitLengthUnit.Auto);
    public static UiToolkitLength Px(float px) => new(px, UiToolkitLengthUnit.Px);
    public static UiToolkitLength Percent(float pct) => new(pct, UiToolkitLengthUnit.Percent);
    public bool IsAuto => Unit == UiToolkitLengthUnit.Auto;

    public float Resolve(float referenceSize, float fallback) => Unit switch
    {
        UiToolkitLengthUnit.Px => Value,
        UiToolkitLengthUnit.Percent => referenceSize * (Value * 0.01f),
        _ => fallback
    };
}

public sealed class UiToolkitPanelSettingsData
{
    public string Name { get; set; } = string.Empty;
    public UiToolkitScaleMode ScaleMode { get; set; } = UiToolkitScaleMode.ConstantPixelSize;
    public float Scale { get; set; } = 1f;
    public Vector2 ReferenceResolution { get; set; } = new(1920f, 1080f);
    public int ScreenMatchMode { get; set; }
    public float Match { get; set; }
    public float ReferenceDpi { get; set; } = 96f;
    public float FallbackDpi { get; set; } = 96f;
    public float SortingOrder { get; set; }
    public int TargetDisplay { get; set; }
    public int TargetTextureFileId { get; set; }
    public long TargetTexturePathId { get; set; }
    public int ThemeStyleSheetFileId { get; set; }
    public long ThemeStyleSheetPathId { get; set; }
}

public sealed class UiToolkitResolvedStyle
{
    public bool DisplayNone { get; set; }
    public bool VisibilityHidden { get; set; }
    public bool PositionAbsolute { get; set; }
    public bool OverflowHidden { get; set; }
    public UiToolkitFlexDirection FlexDirection { get; set; } = UiToolkitFlexDirection.Column;
    public UiToolkitFlexWrap FlexWrap { get; set; } = UiToolkitFlexWrap.NoWrap;
    public UiToolkitJustify JustifyContent { get; set; } = UiToolkitJustify.FlexStart;
    public UiToolkitAlign AlignItems { get; set; } = UiToolkitAlign.Stretch;
    public UiToolkitAlign AlignSelf { get; set; } = UiToolkitAlign.Auto;
    public float FlexGrow { get; set; }
    public float FlexShrink { get; set; } = 1f;
    public UiToolkitLength FlexBasis { get; set; } = UiToolkitLength.Auto;

    public UiToolkitLength Width { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength Height { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength MinWidth { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength MinHeight { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength MaxWidth { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength MaxHeight { get; set; } = UiToolkitLength.Auto;

    public UiToolkitLength Left { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength Top { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength Right { get; set; } = UiToolkitLength.Auto;
    public UiToolkitLength Bottom { get; set; } = UiToolkitLength.Auto;

    public float MarginLeft { get; set; }
    public float MarginTop { get; set; }
    public float MarginRight { get; set; }
    public float MarginBottom { get; set; }

    public float PaddingLeft { get; set; }
    public float PaddingTop { get; set; }
    public float PaddingRight { get; set; }
    public float PaddingBottom { get; set; }

    public float BorderLeftWidth { get; set; }
    public float BorderTopWidth { get; set; }
    public float BorderRightWidth { get; set; }
    public float BorderBottomWidth { get; set; }

    public float BorderRadiusTopLeft { get; set; }
    public float BorderRadiusTopRight { get; set; }
    public float BorderRadiusBottomRight { get; set; }
    public float BorderRadiusBottomLeft { get; set; }

    public float Opacity { get; set; } = 1f;
    public Vector4 BackgroundColor { get; set; } = Vector4.Zero;
    public Vector4 BorderColor { get; set; } = Vector4.Zero;
    public Vector4 Color { get; set; } = new(0.92f, 0.94f, 0.97f, 1f);
    public float FontSize { get; set; } = 14f;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public int TextAlignH { get; set; }
    public int TextAlignV { get; set; }
}

public sealed class UiToolkitElementNode
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public int Order { get; set; }
    public string TypeName { get; set; } = "VisualElement";
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? TemplateAlias { get; set; }
    public List<string> Classes { get; } = new();
    public Dictionary<string, string> InlineStyles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<UiToolkitElementNode> Children { get; } = new();
    public UiToolkitElementNode? Parent { get; set; }
    public UiToolkitResolvedStyle Style { get; set; } = new();
    public SKRect LayoutRect { get; set; }
    public SKRect? ClipRect { get; set; }
    public float EffectiveOpacity { get; set; } = 1f;
}

public sealed record UiToolkitSelectorPart(int PartType, string Value);

public sealed record UiToolkitSimpleSelector(int PreviousRelationship, IReadOnlyList<UiToolkitSelectorPart> Parts);

public sealed class UiToolkitStyleRule
{
    public IReadOnlyList<UiToolkitSimpleSelector> Selectors { get; init; } = Array.Empty<UiToolkitSimpleSelector>();
    public IReadOnlyList<(string Property, string Value)> Declarations { get; init; } = Array.Empty<(string, string)>();
    public int Specificity { get; init; }
    public int SourceOrder { get; init; }
}

public sealed class UiToolkitStyleSheetData
{
    public string Name { get; init; } = string.Empty;
    public List<UiToolkitStyleRule> Rules { get; } = new();
}

public sealed class UiToolkitComputedDocument
{
    public string Title { get; init; } = string.Empty;
    public UiToolkitPanelSettingsData PanelSettings { get; init; } = new();
    public UiToolkitElementNode RootElement { get; init; } = new() { TypeName = "UXML" };
    public IReadOnlyList<UiToolkitStyleSheetData> StyleSheets { get; init; } = Array.Empty<UiToolkitStyleSheetData>();
    public float LogicalWidth { get; set; } = 1920f;
    public float LogicalHeight { get; set; } = 1080f;
    public float ScaleFactor { get; set; } = 1f;
    public int SortingOrder { get; init; }
    public long TargetTexturePathId { get; init; }
    public List<string> Diagnostics { get; } = new();
}

public static class Scene3DUiToolkitLayoutRenderer
{
    private static readonly Regex UssCommentRegex = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex UssRuleRegex = new(@"([^{}]+)\{([^{}]*)\}", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, Vector4> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["transparent"] = Vector4.Zero,
        ["black"] = new(0f, 0f, 0f, 1f),
        ["white"] = new(1f, 1f, 1f, 1f),
        ["red"] = new(1f, 0f, 0f, 1f),
        ["green"] = new(0f, 0.502f, 0f, 1f),
        ["lime"] = new(0f, 1f, 0f, 1f),
        ["blue"] = new(0f, 0f, 1f, 1f),
        ["yellow"] = new(1f, 1f, 0f, 1f),
        ["cyan"] = new(0f, 1f, 1f, 1f),
        ["magenta"] = new(1f, 0f, 1f, 1f),
        ["orange"] = new(1f, 0.647f, 0f, 1f),
        ["gray"] = new(0.502f, 0.502f, 0.502f, 1f),
        ["grey"] = new(0.502f, 0.502f, 0.502f, 1f),
        ["silver"] = new(0.753f, 0.753f, 0.753f, 1f),
        ["purple"] = new(0.502f, 0f, 0.502f, 1f)
    };

    public static UiToolkitComputedDocument LoadFromUiDocument(
        MonoBehaviour uiDocumentMb,
        Func<SerializedFile, int, long, AssetStudio.Object?>? resolver = null,
        Func<MonoBehaviour, OrderedDictionary?>? fieldReader = null,
        int viewportWidth = 1920,
        int viewportHeight = 1080)
    {
        ArgumentNullException.ThrowIfNull(uiDocumentMb);
        var docFields = ReadFields(uiDocumentMb, fieldReader);
        var panelSettings = new UiToolkitPanelSettingsData();
        var styles = new List<UiToolkitStyleSheetData>();
        int sortingOrder = (int)MathF.Round(ReadFloat(docFields, "m_SortingOrder", 0f));

        if (TryReadPPtr(docFields, "m_PanelSettings", out int psFileId, out long psPathId) && psPathId != 0)
        {
            if (ResolveObject(uiDocumentMb.assetsFile, psFileId, psPathId, resolver) is MonoBehaviour psMb)
            {
                panelSettings = ParsePanelSettings(psMb, fieldReader);
                if (sortingOrder == 0)
                {
                    sortingOrder = (int)MathF.Round(panelSettings.SortingOrder);
                }
                if (panelSettings.ThemeStyleSheetPathId != 0 &&
                    ResolveObject(psMb.assetsFile, panelSettings.ThemeStyleSheetFileId, panelSettings.ThemeStyleSheetPathId, resolver) is MonoBehaviour themeMb)
                {
                    styles.Add(ParseStyleSheet(themeMb, fieldReader));
                }
            }
        }

        UiToolkitElementNode root = new() { TypeName = "VisualElement", Name = uiDocumentMb.m_Name ?? "UIDocument" };
        if (TryReadPPtr(docFields, "sourceAsset", out int srcF, out long srcP) ||
            TryReadPPtr(docFields, "m_SourceAsset", out srcF, out srcP))
        {
            if (srcP != 0 && ResolveObject(uiDocumentMb.assetsFile, srcF, srcP, resolver) is MonoBehaviour vtaMb)
            {
                var doc = LoadFromVisualTreeAsset(vtaMb, styles, panelSettings, resolver, fieldReader, viewportWidth, viewportHeight);
                return new UiToolkitComputedDocument
                {
                    Title = doc.Title,
                    PanelSettings = panelSettings,
                    RootElement = doc.RootElement,
                    StyleSheets = doc.StyleSheets,
                    LogicalWidth = doc.LogicalWidth,
                    LogicalHeight = doc.LogicalHeight,
                    ScaleFactor = doc.ScaleFactor,
                    SortingOrder = sortingOrder,
                    TargetTexturePathId = panelSettings.TargetTexturePathId
                };
            }
        }

        var fallbackDoc = new UiToolkitComputedDocument
        {
            Title = uiDocumentMb.m_Name ?? "UIDocument",
            PanelSettings = panelSettings,
            RootElement = root,
            StyleSheets = styles,
            SortingOrder = sortingOrder,
            TargetTexturePathId = panelSettings.TargetTexturePathId
        };
        ComputeLayout(fallbackDoc, viewportWidth, viewportHeight);
        return fallbackDoc;
    }

    public static UiToolkitComputedDocument LoadFromVisualTreeAsset(
        MonoBehaviour vtaMb,
        IReadOnlyList<UiToolkitStyleSheetData>? extraStyles = null,
        UiToolkitPanelSettingsData? panelSettings = null,
        Func<SerializedFile, int, long, AssetStudio.Object?>? resolver = null,
        Func<MonoBehaviour, OrderedDictionary?>? fieldReader = null,
        int viewportWidth = 1920,
        int viewportHeight = 1080)
    {
        ArgumentNullException.ThrowIfNull(vtaMb);
        var fields = ReadFields(vtaMb, fieldReader);
        return LoadFromVisualTreeFields(vtaMb.m_Name ?? "VisualTreeAsset", fields, vtaMb.assetsFile, extraStyles, panelSettings, resolver, fieldReader, viewportWidth, viewportHeight);
    }

    public static UiToolkitComputedDocument LoadFromVisualTreeFields(
        string title,
        IDictionary? fields,
        SerializedFile? sourceFile = null,
        IReadOnlyList<UiToolkitStyleSheetData>? extraStyles = null,
        UiToolkitPanelSettingsData? panelSettings = null,
        Func<SerializedFile, int, long, AssetStudio.Object?>? resolver = null,
        Func<MonoBehaviour, OrderedDictionary?>? fieldReader = null,
        int viewportWidth = 1920,
        int viewportHeight = 1080)
    {
        var styles = new List<UiToolkitStyleSheetData>();
        if (extraStyles != null)
        {
            styles.AddRange(extraStyles);
        }

        var nodes = new List<UiToolkitElementNode>();
        var byId = new Dictionary<int, UiToolkitElementNode>();

        void ReadAssetList(string key, bool isTemplate)
        {
            foreach (var elemDict in EnumerateDicts(fields, key))
            {
                var node = new UiToolkitElementNode
                {
                    Id = ReadInt(elemDict, "m_Id", nodes.Count + 1),
                    ParentId = ReadInt(elemDict, "m_ParentId", 0),
                    Order = ReadInt(elemDict, "m_OrderInDocument", 0),
                    TypeName = StripNamespace(ReadString(elemDict, "m_FullTypeName", isTemplate ? "Instance" : "VisualElement")),
                    Name = ReadString(elemDict, "m_Name", string.Empty),
                    Text = ReadString(elemDict, "m_Text", string.Empty),
                    TemplateAlias = isTemplate ? ReadString(elemDict, "m_TemplateAlias", string.Empty) : null
                };

                foreach (var cls in EnumerateStrings(elemDict, "m_Classes"))
                {
                    if (!string.IsNullOrWhiteSpace(cls)) node.Classes.Add(cls.Trim());
                }

                var props = EnumerateStrings(elemDict, "m_Properties").ToList();
                for (int i = 0; i + 1 < props.Count; i += 2)
                {
                    var pk = props[i];
                    var pv = props[i + 1];
                    if (string.IsNullOrWhiteSpace(pk)) continue;
                    node.Attributes[pk] = pv;
                    if (pk.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        ParseInlineStyle(pv, node.InlineStyles);
                    }
                    else if (pk.Equals("text", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(node.Text))
                    {
                        node.Text = pv;
                    }
                    else if (pk.Equals("label", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(node.Text))
                    {
                        node.Text = pv;
                    }
                }

                if (sourceFile != null)
                {
                    foreach (var sheetDict in EnumerateDicts(elemDict, "m_Stylesheets"))
                    {
                        if (TryReadPPtr(sheetDict, out int sf, out long sp) && sp != 0 &&
                            ResolveObject(sourceFile, sf, sp, resolver) is MonoBehaviour ssMb)
                        {
                            styles.Add(ParseStyleSheet(ssMb, fieldReader));
                        }
                    }
                }

                nodes.Add(node);
                if (!byId.ContainsKey(node.Id))
                {
                    byId[node.Id] = node;
                }
            }
        }

        ReadAssetList("m_VisualElementAssets", isTemplate: false);
        ReadAssetList("m_TemplateAssets", isTemplate: true);

        var root = new UiToolkitElementNode { TypeName = "UXML", Name = title };
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.ParentId != 0 && n.ParentId != n.Id && byId.TryGetValue(n.ParentId, out var parent))
            {
                n.Parent = parent;
                parent.Children.Add(n);
            }
            else
            {
                n.Parent = root;
                root.Children.Add(n);
            }
        }

        static void SortChildren(UiToolkitElementNode node, HashSet<UiToolkitElementNode> seen)
        {
            if (!seen.Add(node)) return;
            node.Children.Sort(static (a, b) =>
            {
                int cmp = a.Order.CompareTo(b.Order);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
            for (int i = 0; i < node.Children.Count; i++)
            {
                SortChildren(node.Children[i], seen);
            }
        }

        SortChildren(root, new HashSet<UiToolkitElementNode>(ReferenceEqualityComparer.Instance));

        var effectivePanel = panelSettings ?? new UiToolkitPanelSettingsData();
        var doc = new UiToolkitComputedDocument
        {
            Title = title,
            PanelSettings = effectivePanel,
            RootElement = root,
            StyleSheets = styles,
            SortingOrder = (int)MathF.Round(effectivePanel.SortingOrder),
            TargetTexturePathId = effectivePanel.TargetTexturePathId
        };
        ComputeLayout(doc, viewportWidth, viewportHeight);
        return doc;
    }

    public static UiToolkitComputedDocument LoadFromRawUxml(
        string uxml,
        IReadOnlyList<UiToolkitStyleSheetData>? styles = null,
        UiToolkitPanelSettingsData? panelSettings = null,
        string title = "UXML",
        int viewportWidth = 1920,
        int viewportHeight = 1080)
    {
        var root = new UiToolkitElementNode { TypeName = "UXML", Name = title };
        if (!string.IsNullOrWhiteSpace(uxml))
        {
            try
            {
                var xdoc = XDocument.Parse(uxml);
                if (xdoc.Root != null)
                {
                    int nextId = 1;
                    UiToolkitElementNode Convert(XElement el, UiToolkitElementNode? parent)
                    {
                        var node = new UiToolkitElementNode
                        {
                            Id = nextId++,
                            ParentId = parent?.Id ?? 0,
                            Parent = parent,
                            TypeName = el.Name.LocalName,
                            Name = el.Attribute("name")?.Value ?? string.Empty,
                            Text = el.Attribute("text")?.Value ?? el.Attribute("label")?.Value ?? string.Empty
                        };

                        var clsAttr = el.Attribute("class")?.Value;
                        if (!string.IsNullOrWhiteSpace(clsAttr))
                        {
                            foreach (var c in clsAttr.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                node.Classes.Add(c);
                            }
                        }

                        var styleAttr = el.Attribute("style")?.Value;
                        if (!string.IsNullOrWhiteSpace(styleAttr))
                        {
                            ParseInlineStyle(styleAttr, node.InlineStyles);
                        }

                        foreach (var attr in el.Attributes())
                        {
                            node.Attributes[attr.Name.LocalName] = attr.Value;
                        }

                        int order = 0;
                        foreach (var child in el.Elements())
                        {
                            var ln = child.Name.LocalName;
                            if (ln.Equals("Template", StringComparison.OrdinalIgnoreCase) ||
                                ln.Equals("Style", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            var cn = Convert(child, node);
                            cn.Order = order++;
                            node.Children.Add(cn);
                        }

                        return node;
                    }

                    root = Convert(xdoc.Root, null);
                }
            }
            catch
            {
            }
        }

        var effectivePanel = panelSettings ?? new UiToolkitPanelSettingsData();
        var doc = new UiToolkitComputedDocument
        {
            Title = title,
            PanelSettings = effectivePanel,
            RootElement = root,
            StyleSheets = styles ?? Array.Empty<UiToolkitStyleSheetData>(),
            SortingOrder = (int)MathF.Round(effectivePanel.SortingOrder),
            TargetTexturePathId = effectivePanel.TargetTexturePathId
        };
        ComputeLayout(doc, viewportWidth, viewportHeight);
        return doc;
    }

    public static UiToolkitPanelSettingsData ParsePanelSettings(
        MonoBehaviour panelSettingsMb,
        Func<MonoBehaviour, OrderedDictionary?>? fieldReader = null)
    {
        ArgumentNullException.ThrowIfNull(panelSettingsMb);
        return ParsePanelSettingsFields(panelSettingsMb.m_Name ?? "PanelSettings", ReadFields(panelSettingsMb, fieldReader));
    }

    public static UiToolkitPanelSettingsData ParsePanelSettingsFields(string name, IDictionary? fields)
    {
        var data = new UiToolkitPanelSettingsData { Name = name };
        if (fields == null)
        {
            return data;
        }

        data.ScaleMode = ReadInt(fields, "m_ScaleMode", 0) switch
        {
            1 => UiToolkitScaleMode.ConstantPhysicalSize,
            2 => UiToolkitScaleMode.ScaleWithScreenSize,
            _ => UiToolkitScaleMode.ConstantPixelSize
        };
        float sc = ReadFloat(fields, "m_Scale", 1f);
        data.Scale = sc > 0f && float.IsFinite(sc) ? sc : 1f;

        if (TryGetDict(fields, "m_ReferenceResolution", out var res) && res != null)
        {
            float rx = ReadFloat(res, "x", 1920f);
            float ry = ReadFloat(res, "y", 1080f);
            if (rx > 0f && ry > 0f) data.ReferenceResolution = new Vector2(rx, ry);
        }

        data.ScreenMatchMode = ReadInt(fields, "m_ScreenMatchMode", 0);
        data.Match = Math.Clamp(ReadFloat(fields, "m_Match", 0f), 0f, 1f);
        float refDpi = ReadFloat(fields, "m_ReferenceDpi", 96f);
        data.ReferenceDpi = refDpi > 0f ? refDpi : 96f;
        float fbDpi = ReadFloat(fields, "m_FallbackDpi", 96f);
        data.FallbackDpi = fbDpi > 0f ? fbDpi : 96f;
        data.SortingOrder = ReadFloat(fields, "m_SortingOrder", 0f);
        data.TargetDisplay = ReadInt(fields, "m_TargetDisplay", 0);

        if (TryReadPPtr(fields, "m_TargetTexture", out int ttF, out long ttP))
        {
            data.TargetTextureFileId = ttF;
            data.TargetTexturePathId = ttP;
        }
        if (TryReadPPtr(fields, "themeUss", out int thF, out long thP) ||
            TryReadPPtr(fields, "m_ThemeStyleSheet", out thF, out thP))
        {
            data.ThemeStyleSheetFileId = thF;
            data.ThemeStyleSheetPathId = thP;
        }

        return data;
    }

    public static UiToolkitStyleSheetData ParseStyleSheet(
        MonoBehaviour styleSheetMb,
        Func<MonoBehaviour, OrderedDictionary?>? fieldReader = null)
    {
        ArgumentNullException.ThrowIfNull(styleSheetMb);
        return ParseStyleSheetFields(styleSheetMb.m_Name ?? "StyleSheet", ReadFields(styleSheetMb, fieldReader));
    }

    public static UiToolkitStyleSheetData ParseStyleSheetFields(string name, IDictionary? fields)
    {
        var sheet = new UiToolkitStyleSheetData { Name = name };
        if (fields == null)
        {
            return sheet;
        }

        var floats = ReadFloatList(fields, "m_Floats");
        var strings = EnumerateStrings(fields, "m_Strings").ToList();
        var dimensions = ReadDimensionList(fields, "m_Dimensions");
        var colors = ReadColorList(fields, "m_Colors");
        var rules = EnumerateDicts(fields, "m_Rules").ToList();
        var complexSelectors = EnumerateDicts(fields, "m_ComplexSelectors").ToList();

        var declsByRule = new List<(string, string)>[rules.Count];
        for (int r = 0; r < rules.Count; r++)
        {
            var decls = new List<(string, string)>();
            foreach (var prop in EnumerateDicts(rules[r], "m_Properties"))
            {
                string propName = ReadString(prop, "m_Name", string.Empty);
                if (string.IsNullOrWhiteSpace(propName)) continue;
                var parts = new List<string>();
                foreach (var vh in EnumerateDicts(prop, "m_Values"))
                {
                    int vt = ReadInt(vh, "m_ValueType", 0);
                    int vi = ReadInt(vh, "valueIndex", -1);
                    parts.Add(FormatSerializedValue(vt, vi, floats, dimensions, colors, strings));
                }
                if (parts.Count > 0)
                {
                    decls.Add((propName, string.Join(" ", parts)));
                }
            }
            declsByRule[r] = decls;
        }

        int order = 0;
        for (int i = 0; i < complexSelectors.Count; i++)
        {
            var cs = complexSelectors[i];
            int ruleIdx = ReadInt(cs, "ruleIndex", -1);
            if (ruleIdx < 0 || ruleIdx >= declsByRule.Length) continue;

            var sels = new List<UiToolkitSimpleSelector>();
            int spec = 0;
            foreach (var s in EnumerateDicts(cs, "m_Selectors"))
            {
                int rel = ReadInt(s, "m_PreviousRelationship", 0);
                var parts = new List<UiToolkitSelectorPart>();
                foreach (var p in EnumerateDicts(s, "m_Parts"))
                {
                    int pt = ReadInt(p, "m_Type", 0);
                    string pv = ReadString(p, "m_Value", string.Empty);
                    parts.Add(new UiToolkitSelectorPart(pt, pv));
                    spec += pt switch
                    {
                        6 => 10000,
                        3 or 4 or 5 => 100,
                        2 => 1,
                        _ => 0
                    };
                }
                sels.Add(new UiToolkitSimpleSelector(rel, parts));
            }

            if (sels.Count > 0 && declsByRule[ruleIdx].Count > 0)
            {
                sheet.Rules.Add(new UiToolkitStyleRule
                {
                    Selectors = sels,
                    Declarations = declsByRule[ruleIdx],
                    Specificity = spec,
                    SourceOrder = order++
                });
            }
        }

        return sheet;
    }

    public static UiToolkitStyleSheetData ParseRawUss(string ussText, string name = "USS")
    {
        var sheet = new UiToolkitStyleSheetData { Name = name };
        if (string.IsNullOrWhiteSpace(ussText))
        {
            return sheet;
        }

        string cleaned = UssCommentRegex.Replace(ussText, string.Empty);
        int order = 0;
        foreach (Match m in UssRuleRegex.Matches(cleaned))
        {
            string selGroup = m.Groups[1].Value.Trim();
            string body = m.Groups[2].Value.Trim();
            var decls = new List<(string, string)>();
            ParseInlineStyleList(body, decls);
            if (decls.Count == 0) continue;

            var selStrings = selGroup.Split(',');
            for (int si = 0; si < selStrings.Length; si++)
            {
                var parsed = ParseUssSelector(selStrings[si].Trim(), out int spec);
                if (parsed.Count > 0)
                {
                    sheet.Rules.Add(new UiToolkitStyleRule
                    {
                        Selectors = parsed,
                        Declarations = decls,
                        Specificity = spec,
                        SourceOrder = order++
                    });
                }
            }
        }

        return sheet;
    }

    public static void ComputeLayout(UiToolkitComputedDocument doc, int viewportWidth, int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(doc);
        float safeW = Math.Max(1, viewportWidth);
        float safeH = Math.Max(1, viewportHeight);
        float scale = ComputePanelScale(doc.PanelSettings, safeW, safeH);
        doc.ScaleFactor = scale;
        doc.LogicalWidth = safeW / scale;
        doc.LogicalHeight = safeH / scale;

        var matchedByNode = new HashSet<UiToolkitElementNode>(ReferenceEqualityComparer.Instance);
        ApplyStylesRecursive(doc.RootElement, doc.StyleSheets, matchedByNode);

        doc.RootElement.LayoutRect = SKRect.Create(0f, 0f, doc.LogicalWidth, doc.LogicalHeight);
        doc.RootElement.ClipRect = null;
        doc.RootElement.EffectiveOpacity = Math.Clamp(doc.RootElement.Style.Opacity, 0f, 1f);

        LayoutContainerChildren(doc.RootElement, doc.LogicalWidth, doc.LogicalHeight, doc.RootElement.ClipRect, doc.RootElement.EffectiveOpacity);
    }

    public static SKBitmap RenderToBitmap(UiToolkitComputedDocument doc, int viewportWidth, int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int vpW = Math.Max(1, viewportWidth);
        int vpH = Math.Max(1, viewportHeight);
        ComputeLayout(doc, vpW, vpH);

        var bmp = new SKBitmap(new SKImageInfo(vpW, vpH, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(new SKColor(0x18, 0x1B, 0x22, 0xFF));
            canvas.Scale(doc.ScaleFactor, doc.ScaleFactor);

            using var fill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
            RenderElementRecursive(canvas, doc.RootElement, fill, stroke);
            canvas.Flush();
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    public static Scene3DGpuUiBatchSet BuildGpuBatches(UiToolkitComputedDocument doc, int viewportWidth, int viewportHeight)
    {
        var set = new Scene3DGpuUiBatchSet();
        EmitGpuBatches(doc, viewportWidth, viewportHeight, set);
        return set;
    }

    public static void EmitGpuBatches(
        UiToolkitComputedDocument doc,
        int viewportWidth,
        int viewportHeight,
        Scene3DGpuUiBatchSet target)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(target);
        int vpW = Math.Max(1, viewportWidth);
        int vpH = Math.Max(1, viewportHeight);
        ComputeLayout(doc, vpW, vpH);

        var bucket = doc.TargetTexturePathId != 0
            ? Scene3DUiCanvasBucket.UiToolkitTargetTexture
            : Scene3DUiCanvasBucket.UiToolkitOverlay;
        var ortho = Scene3DGpuUiBatchBuilder.BuildOverlayOrthoMatrix(vpW, vpH);
        var worldMatrix = Matrix4x4.CreateScale(doc.ScaleFactor, doc.ScaleFactor, 1f);
        var worldViewProj = worldMatrix * ortho;
        var whiteBmp = Scene3DGpuUiBatchBuilder.EnsureWhiteTexture(target);

        EmitElementGpuRecursive(target, doc.RootElement, doc, bucket, worldMatrix, worldViewProj, whiteBmp);
    }

    private static float ComputePanelScale(UiToolkitPanelSettingsData ps, float safeW, float safeH)
    {
        float scale = ps.ScaleMode switch
        {
            UiToolkitScaleMode.ScaleWithScreenSize => ComputeMatchScale(safeW, safeH, ps.ReferenceResolution, ps.ScreenMatchMode, ps.Match),
            UiToolkitScaleMode.ConstantPhysicalSize => (ps.FallbackDpi > 0f ? ps.FallbackDpi : 96f) / MathF.Max(1f, ps.ReferenceDpi),
            _ => ps.Scale > 0f ? ps.Scale : 1f
        };
        return float.IsFinite(scale) && scale > 1e-6f ? scale : 1f;
    }

    private static float ComputeMatchScale(float w, float h, Vector2 refRes, int matchMode, float match)
    {
        float rw = refRes.X > 1e-3f ? refRes.X : 1920f;
        float rh = refRes.Y > 1e-3f ? refRes.Y : 1080f;
        return matchMode switch
        {
            1 => MathF.Min(w / rw, h / rh),
            2 => MathF.Max(w / rw, h / rh),
            _ => MathF.Pow(2f, MathF.Log2(w / rw) * (1f - Math.Clamp(match, 0f, 1f)) + MathF.Log2(h / rh) * Math.Clamp(match, 0f, 1f))
        };
    }

    private static void ApplyStylesRecursive(UiToolkitElementNode node, IReadOnlyList<UiToolkitStyleSheetData> sheets, HashSet<UiToolkitElementNode> visited)
    {
        if (!visited.Add(node)) return;
        var style = new UiToolkitResolvedStyle();
        ApplyControlDefaults(node, style);

        var matched = new List<(int Specificity, int SheetIdx, int RuleIdx, UiToolkitStyleRule Rule)>();
        for (int s = 0; s < sheets.Count; s++)
        {
            var rules = sheets[s].Rules;
            for (int r = 0; r < rules.Count; r++)
            {
                if (MatchesComplexSelector(node, rules[r].Selectors))
                {
                    matched.Add((rules[r].Specificity, s, rules[r].SourceOrder, rules[r]));
                }
            }
        }

        matched.Sort(static (a, b) =>
        {
            int cmp = a.Specificity.CompareTo(b.Specificity);
            if (cmp != 0) return cmp;
            cmp = a.SheetIdx.CompareTo(b.SheetIdx);
            return cmp != 0 ? cmp : a.RuleIdx.CompareTo(b.RuleIdx);
        });

        for (int i = 0; i < matched.Count; i++)
        {
            var decls = matched[i].Rule.Declarations;
            for (int d = 0; d < decls.Count; d++)
            {
                ApplyStyleProperty(style, decls[d].Property, decls[d].Value);
            }
        }

        foreach (var kv in node.InlineStyles)
        {
            ApplyStyleProperty(style, kv.Key, kv.Value);
        }

        node.Style = style;
        for (int i = 0; i < node.Children.Count; i++)
        {
            ApplyStylesRecursive(node.Children[i], sheets, visited);
        }
    }

    private static void ApplyControlDefaults(UiToolkitElementNode node, UiToolkitResolvedStyle style)
    {
        if (node.TypeName.Equals("Button", StringComparison.OrdinalIgnoreCase))
        {
            style.BackgroundColor = new Vector4(0.24f, 0.28f, 0.36f, 1f);
            style.BorderColor = new Vector4(0.40f, 0.46f, 0.56f, 1f);
            style.BorderLeftWidth = style.BorderTopWidth = style.BorderRightWidth = style.BorderBottomWidth = 1f;
            style.BorderRadiusTopLeft = style.BorderRadiusTopRight = style.BorderRadiusBottomRight = style.BorderRadiusBottomLeft = 4f;
            style.PaddingLeft = style.PaddingRight = 10f;
            style.PaddingTop = style.PaddingBottom = 5f;
            style.TextAlignH = 1;
            style.TextAlignV = 1;
        }
        else if (node.TypeName.Equals("TextField", StringComparison.OrdinalIgnoreCase))
        {
            style.BackgroundColor = new Vector4(0.12f, 0.14f, 0.18f, 1f);
            style.BorderColor = new Vector4(0.32f, 0.38f, 0.48f, 1f);
            style.BorderLeftWidth = style.BorderTopWidth = style.BorderRightWidth = style.BorderBottomWidth = 1f;
            style.BorderRadiusTopLeft = style.BorderRadiusTopRight = style.BorderRadiusBottomRight = style.BorderRadiusBottomLeft = 3f;
            style.PaddingLeft = style.PaddingRight = 6f;
            style.PaddingTop = style.PaddingBottom = 4f;
        }
        else if (node.TypeName.Equals("ScrollView", StringComparison.OrdinalIgnoreCase))
        {
            style.OverflowHidden = true;
        }
    }

    private static bool MatchesComplexSelector(UiToolkitElementNode node, IReadOnlyList<UiToolkitSimpleSelector> selectors)
    {
        if (selectors.Count == 0) return false;
        int idx = selectors.Count - 1;
        if (!MatchesSimpleSelector(node, selectors[idx])) return false;

        UiToolkitElementNode? current = node;
        while (idx > 0)
        {
            if (current == null) return false;
            int rel = selectors[idx].PreviousRelationship;
            idx--;
            if (rel == 1)
            {
                current = current.Parent;
                if (current == null || !MatchesSimpleSelector(current, selectors[idx])) return false;
            }
            else
            {
                bool found = false;
                current = current.Parent;
                while (current != null)
                {
                    if (MatchesSimpleSelector(current, selectors[idx]))
                    {
                        found = true;
                        break;
                    }
                    current = current.Parent;
                }
                if (!found) return false;
            }
        }

        return true;
    }

    private static bool MatchesSimpleSelector(UiToolkitElementNode node, UiToolkitSimpleSelector sel)
    {
        for (int i = 0; i < sel.Parts.Count; i++)
        {
            var part = sel.Parts[i];
            switch (part.PartType)
            {
                case 1:
                    break;
                case 2:
                    if (!node.TypeName.Equals(part.Value, StringComparison.OrdinalIgnoreCase)) return false;
                    break;
                case 3:
                    if (!node.Classes.Contains(part.Value, StringComparer.OrdinalIgnoreCase)) return false;
                    break;
                case 4:
                case 5:
                    if (!MatchesPseudoClass(node, part.Value)) return false;
                    break;
                case 6:
                    if (!node.Name.Equals(part.Value, StringComparison.Ordinal)) return false;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool MatchesPseudoClass(UiToolkitElementNode node, string pseudo)
    {
        string p = pseudo.Trim().TrimStart(':').ToLowerInvariant();
        return p switch
        {
            "root" => node.Parent == null,
            "disabled" => node.Attributes.TryGetValue("enabled", out var en) && en.Equals("false", StringComparison.OrdinalIgnoreCase),
            "enabled" => !node.Attributes.TryGetValue("enabled", out var en2) || !en2.Equals("false", StringComparison.OrdinalIgnoreCase),
            "checked" => node.Attributes.TryGetValue("value", out var cv) && cv.Equals("true", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static void LayoutContainerChildren(UiToolkitElementNode parent, float parentW, float parentH, SKRect? parentClip, float parentOpacity)
    {
        if (parent.Style.DisplayNone) return;

        var ps = parent.Style;
        float innerX = parent.LayoutRect.Left + ps.PaddingLeft + ps.BorderLeftWidth;
        float innerY = parent.LayoutRect.Top + ps.PaddingTop + ps.BorderTopWidth;
        float innerW = MathF.Max(0f, parentW - ps.PaddingLeft - ps.PaddingRight - ps.BorderLeftWidth - ps.BorderRightWidth);
        float innerH = MathF.Max(0f, parentH - ps.PaddingTop - ps.PaddingBottom - ps.BorderTopWidth - ps.BorderBottomWidth);

        SKRect? childClip = parentClip;
        if (ps.OverflowHidden)
        {
            var selfClip = SKRect.Create(innerX, innerY, innerW, innerH);
            childClip = parentClip.HasValue ? SKRect.Intersect(parentClip.Value, selfClip) : selfClip;
        }

        bool isRow = ps.FlexDirection is UiToolkitFlexDirection.Row or UiToolkitFlexDirection.RowReverse;
        bool isReverse = ps.FlexDirection is UiToolkitFlexDirection.RowReverse or UiToolkitFlexDirection.ColumnReverse;
        float mainAvail = isRow ? innerW : innerH;
        float crossAvail = isRow ? innerH : innerW;

        var flowChildren = new List<UiToolkitElementNode>();
        var absChildren = new List<UiToolkitElementNode>();
        for (int i = 0; i < parent.Children.Count; i++)
        {
            var c = parent.Children[i];
            if (c.Style.DisplayNone) continue;
            if (c.Style.PositionAbsolute) absChildren.Add(c);
            else flowChildren.Add(c);
        }

        if (isReverse) flowChildren.Reverse();

        var lines = new List<List<UiToolkitElementNode>>();
        var currentLine = new List<UiToolkitElementNode>();
        float lineUsed = 0f;
        bool allowWrap = ps.FlexWrap != UiToolkitFlexWrap.NoWrap;

        for (int i = 0; i < flowChildren.Count; i++)
        {
            var c = flowChildren[i];
            float basis = MeasureFlexBasis(c, isRow, mainAvail, crossAvail);
            float mMain = isRow ? (c.Style.MarginLeft + c.Style.MarginRight) : (c.Style.MarginTop + c.Style.MarginBottom);
            float itemSize = basis + mMain;
            if (allowWrap && currentLine.Count > 0 && lineUsed + itemSize > mainAvail + 0.5f)
            {
                lines.Add(currentLine);
                currentLine = new List<UiToolkitElementNode>();
                lineUsed = 0f;
            }
            currentLine.Add(c);
            lineUsed += itemSize;
        }
        if (currentLine.Count > 0) lines.Add(currentLine);

        if (ps.FlexWrap == UiToolkitFlexWrap.WrapReverse) lines.Reverse();

        float crossCursor = 0f;

        for (int li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            var mainSizes = new float[line.Count];
            var crossSizes = new float[line.Count];
            float totalMain = 0f;
            float totalGrow = 0f;
            float totalShrinkWeight = 0f;
            float maxCross = 0f;

            for (int i = 0; i < line.Count; i++)
            {
                var c = line[i];
                var cs = c.Style;
                float mMain = isRow ? (cs.MarginLeft + cs.MarginRight) : (cs.MarginTop + cs.MarginBottom);
                float mCross = isRow ? (cs.MarginTop + cs.MarginBottom) : (cs.MarginLeft + cs.MarginRight);
                float b = MeasureFlexBasis(c, isRow, mainAvail, crossAvail);
                mainSizes[i] = b;
                totalMain += b + mMain;
                totalGrow += MathF.Max(0f, cs.FlexGrow);
                totalShrinkWeight += MathF.Max(0f, cs.FlexShrink) * MathF.Max(1f, b);

                float cr = MeasureCrossSize(c, isRow, innerW, innerH);
                crossSizes[i] = cr;
                if (cr + mCross > maxCross) maxCross = cr + mCross;
            }

            float remaining = mainAvail - totalMain;
            if (remaining > 0f && totalGrow > 0f)
            {
                for (int i = 0; i < line.Count; i++)
                {
                    float g = MathF.Max(0f, line[i].Style.FlexGrow);
                    if (g > 0f) mainSizes[i] += remaining * (g / totalGrow);
                }
                remaining = 0f;
            }
            else if (remaining < 0f && totalShrinkWeight > 0f)
            {
                float deficit = -remaining;
                for (int i = 0; i < line.Count; i++)
                {
                    float sw = MathF.Max(0f, line[i].Style.FlexShrink) * MathF.Max(1f, mainSizes[i]);
                    mainSizes[i] = MathF.Max(0f, mainSizes[i] - deficit * (sw / totalShrinkWeight));
                }
                remaining = 0f;
            }

            float usedAfterClamp = 0f;
            for (int i = 0; i < line.Count; i++)
            {
                var cs = line[i].Style;
                float mMain = isRow ? (cs.MarginLeft + cs.MarginRight) : (cs.MarginTop + cs.MarginBottom);
                mainSizes[i] = ClampDimension(mainSizes[i], isRow ? cs.MinWidth : cs.MinHeight, isRow ? cs.MaxWidth : cs.MaxHeight, mainAvail);
                usedAfterClamp += mainSizes[i] + mMain;
            }

            remaining = MathF.Max(0f, mainAvail - usedAfterClamp);
            float lineCross = lines.Count == 1 ? crossAvail : maxCross;
            float mainOffset = 0f;
            float gap = 0f;
            if (remaining > 0f)
            {
                switch (ps.JustifyContent)
                {
                    case UiToolkitJustify.Center:
                        mainOffset = remaining * 0.5f;
                        break;
                    case UiToolkitJustify.FlexEnd:
                        mainOffset = remaining;
                        break;
                    case UiToolkitJustify.SpaceBetween:
                        if (line.Count > 1) gap = remaining / (line.Count - 1);
                        break;
                    case UiToolkitJustify.SpaceAround:
                        gap = remaining / line.Count;
                        mainOffset = gap * 0.5f;
                        break;
                    case UiToolkitJustify.SpaceEvenly:
                        gap = remaining / (line.Count + 1);
                        mainOffset = gap;
                        break;
                }
            }

            float mainCursor = mainOffset;
            for (int i = 0; i < line.Count; i++)
            {
                var c = line[i];
                var cs = c.Style;
                float mBefore = isRow ? cs.MarginLeft : cs.MarginTop;
                float mAfter = isRow ? cs.MarginRight : cs.MarginBottom;
                float cmBefore = isRow ? cs.MarginTop : cs.MarginLeft;
                float cmAfter = isRow ? cs.MarginBottom : cs.MarginRight;

                var align = cs.AlignSelf != UiToolkitAlign.Auto ? cs.AlignSelf : ps.AlignItems;
                float finalMain = mainSizes[i];
                float finalCross = crossSizes[i];
                float crossPos = crossCursor + cmBefore;

                if (align == UiToolkitAlign.Stretch && (isRow ? cs.Height.IsAuto : cs.Width.IsAuto))
                {
                    finalCross = MathF.Max(0f, lineCross - cmBefore - cmAfter);
                }
                else if (align == UiToolkitAlign.Center)
                {
                    crossPos = crossCursor + (lineCross - finalCross - cmBefore - cmAfter) * 0.5f + cmBefore;
                }
                else if (align == UiToolkitAlign.FlexEnd)
                {
                    crossPos = crossCursor + lineCross - finalCross - cmAfter;
                }

                finalCross = ClampDimension(finalCross, isRow ? cs.MinHeight : cs.MinWidth, isRow ? cs.MaxHeight : cs.MaxWidth, crossAvail);

                float x = isRow ? innerX + mainCursor + mBefore : innerX + crossPos;
                float y = isRow ? innerY + crossPos : innerY + mainCursor + mBefore;
                float w = isRow ? finalMain : finalCross;
                float h = isRow ? finalCross : finalMain;

                c.LayoutRect = SKRect.Create(x, y, w, h);
                c.ClipRect = childClip;
                c.EffectiveOpacity = parentOpacity * Math.Clamp(cs.Opacity, 0f, 1f);
                LayoutContainerChildren(c, w, h, childClip, c.EffectiveOpacity);

                mainCursor += mBefore + finalMain + mAfter + gap;
            }

            crossCursor += lineCross;
        }

        for (int i = 0; i < absChildren.Count; i++)
        {
            var c = absChildren[i];
            var cs = c.Style;
            float left = cs.Left.IsAuto ? 0f : cs.Left.Resolve(innerW, 0f);
            float top = cs.Top.IsAuto ? 0f : cs.Top.Resolve(innerH, 0f);
            float w = !cs.Width.IsAuto
                ? cs.Width.Resolve(innerW, 0f)
                : (!cs.Left.IsAuto && !cs.Right.IsAuto ? MathF.Max(0f, innerW - left - cs.Right.Resolve(innerW, 0f)) : MeasureIntrinsicWidth(c, innerW));
            float h = !cs.Height.IsAuto
                ? cs.Height.Resolve(innerH, 0f)
                : (!cs.Top.IsAuto && !cs.Bottom.IsAuto ? MathF.Max(0f, innerH - top - cs.Bottom.Resolve(innerH, 0f)) : MeasureIntrinsicHeight(c, innerH));
            if (cs.Left.IsAuto && !cs.Right.IsAuto)
            {
                left = innerW - w - cs.Right.Resolve(innerW, 0f);
            }
            if (cs.Top.IsAuto && !cs.Bottom.IsAuto)
            {
                top = innerH - h - cs.Bottom.Resolve(innerH, 0f);
            }

            w = ClampDimension(w, cs.MinWidth, cs.MaxWidth, innerW);
            h = ClampDimension(h, cs.MinHeight, cs.MaxHeight, innerH);
            c.LayoutRect = SKRect.Create(innerX + left + cs.MarginLeft, innerY + top + cs.MarginTop, w, h);
            c.ClipRect = childClip;
            c.EffectiveOpacity = parentOpacity * Math.Clamp(cs.Opacity, 0f, 1f);
            LayoutContainerChildren(c, w, h, childClip, c.EffectiveOpacity);
        }
    }

    private static float MeasureFlexBasis(UiToolkitElementNode node, bool isRow, float mainAvail, float crossAvail)
    {
        var s = node.Style;
        if (!s.FlexBasis.IsAuto) return MathF.Max(0f, s.FlexBasis.Resolve(mainAvail, 0f));
        var explicitDim = isRow ? s.Width : s.Height;
        if (!explicitDim.IsAuto) return MathF.Max(0f, explicitDim.Resolve(mainAvail, 0f));
        return isRow ? MeasureIntrinsicWidth(node, mainAvail) : MeasureIntrinsicHeight(node, crossAvail);
    }

    private static float MeasureCrossSize(UiToolkitElementNode node, bool isRow, float innerW, float innerH)
    {
        var s = node.Style;
        var explicitDim = isRow ? s.Height : s.Width;
        if (!explicitDim.IsAuto) return MathF.Max(0f, explicitDim.Resolve(isRow ? innerH : innerW, 0f));
        return isRow ? MeasureIntrinsicHeight(node, innerH) : MeasureIntrinsicWidth(node, innerW);
    }

    private static float MeasureIntrinsicWidth(UiToolkitElementNode node, float availW)
    {
        var s = node.Style;
        float pad = s.PaddingLeft + s.PaddingRight + s.BorderLeftWidth + s.BorderRightWidth;
        if (!string.IsNullOrEmpty(node.Text))
        {
            using var font = new SKFont(SKTypeface.Default, MathF.Max(1f, s.FontSize));
            return font.MeasureText(node.Text) + pad + (node.TypeName.Equals("Toggle", StringComparison.OrdinalIgnoreCase) ? 24f : 4f);
        }
        if (node.Children.Count > 0)
        {
            bool isRow = s.FlexDirection is UiToolkitFlexDirection.Row or UiToolkitFlexDirection.RowReverse;
            float acc = 0f;
            for (int i = 0; i < node.Children.Count; i++)
            {
                var c = node.Children[i];
                if (c.Style.DisplayNone || c.Style.PositionAbsolute) continue;
                float cw = c.Style.Width.IsAuto ? MeasureIntrinsicWidth(c, availW) : c.Style.Width.Resolve(availW, 0f);
                acc = isRow ? (acc + cw + c.Style.MarginLeft + c.Style.MarginRight) : MathF.Max(acc, cw + c.Style.MarginLeft + c.Style.MarginRight);
            }
            return acc + pad;
        }
        return node.TypeName.Equals("Slider", StringComparison.OrdinalIgnoreCase) ? 140f : MathF.Max(pad, availW * 0.0f);
    }

    private static float MeasureIntrinsicHeight(UiToolkitElementNode node, float availH)
    {
        var s = node.Style;
        float pad = s.PaddingTop + s.PaddingBottom + s.BorderTopWidth + s.BorderBottomWidth;
        if (!string.IsNullOrEmpty(node.Text))
        {
            return MathF.Max(16f, s.FontSize * 1.35f) + pad;
        }
        if (node.Children.Count > 0)
        {
            bool isRow = s.FlexDirection is UiToolkitFlexDirection.Row or UiToolkitFlexDirection.RowReverse;
            float acc = 0f;
            for (int i = 0; i < node.Children.Count; i++)
            {
                var c = node.Children[i];
                if (c.Style.DisplayNone || c.Style.PositionAbsolute) continue;
                float ch = c.Style.Height.IsAuto ? MeasureIntrinsicHeight(c, availH) : c.Style.Height.Resolve(availH, 0f);
                acc = isRow ? MathF.Max(acc, ch + c.Style.MarginTop + c.Style.MarginBottom) : (acc + ch + c.Style.MarginTop + c.Style.MarginBottom);
            }
            return acc + pad;
        }
        return node.TypeName.Equals("Slider", StringComparison.OrdinalIgnoreCase) ? 20f : MathF.Max(pad, 0f);
    }

    private static float ClampDimension(float value, UiToolkitLength minDim, UiToolkitLength maxDim, float refSize)
    {
        float v = MathF.Max(0f, value);
        if (!minDim.IsAuto) v = MathF.Max(v, minDim.Resolve(refSize, 0f));
        if (!maxDim.IsAuto) v = MathF.Min(v, MathF.Max(0f, maxDim.Resolve(refSize, v)));
        return v;
    }

    private static void RenderElementRecursive(SKCanvas canvas, UiToolkitElementNode node, SKPaint fill, SKPaint stroke)
    {
        if (node.Style.DisplayNone || node.EffectiveOpacity <= 0.001f) return;

        var s = node.Style;
        var rect = node.LayoutRect;
        bool pushedClip = false;
        if (node.ClipRect is { } clip && !node.Style.VisibilityHidden)
        {
            canvas.Save();
            canvas.ClipRect(clip, SKClipOperation.Intersect, antialias: true);
            pushedClip = true;
        }

        try
        {
            if (!s.VisibilityHidden && rect.Width > 0.1f && rect.Height > 0.1f)
            {
                float rMax = MathF.Min(rect.Width, rect.Height) * 0.5f;
                float r = Math.Clamp(MathF.Max(MathF.Max(s.BorderRadiusTopLeft, s.BorderRadiusTopRight), MathF.Max(s.BorderRadiusBottomRight, s.BorderRadiusBottomLeft)), 0f, rMax);

                if (s.BackgroundColor.W > 0.001f)
                {
                    fill.Color = ToSkColor(s.BackgroundColor, node.EffectiveOpacity);
                    if (r > 0.1f) canvas.DrawRoundRect(rect, r, r, fill);
                    else canvas.DrawRect(rect, fill);
                }

                float bw = MathF.Max(MathF.Max(s.BorderLeftWidth, s.BorderRightWidth), MathF.Max(s.BorderTopWidth, s.BorderBottomWidth));
                if (bw > 0.1f && s.BorderColor.W > 0.001f)
                {
                    stroke.Color = ToSkColor(s.BorderColor, node.EffectiveOpacity);
                    stroke.StrokeWidth = bw;
                    var inset = SKRect.Create(rect.Left + bw * 0.5f, rect.Top + bw * 0.5f, MathF.Max(0f, rect.Width - bw), MathF.Max(0f, rect.Height - bw));
                    if (r > 0.1f) canvas.DrawRoundRect(inset, r, r, stroke);
                    else canvas.DrawRect(inset, stroke);
                }

                if (node.TypeName.Equals("Toggle", StringComparison.OrdinalIgnoreCase))
                {
                    float boxSz = MathF.Min(16f, MathF.Max(10f, rect.Height - 4f));
                    var box = SKRect.Create(rect.Left + s.PaddingLeft, rect.MidY - boxSz * 0.5f, boxSz, boxSz);
                    fill.Color = new SKColor(0x1E, 0x22, 0x2A, (byte)Math.Clamp((int)(node.EffectiveOpacity * 255f), 0, 255));
                    canvas.DrawRoundRect(box, 2f, 2f, fill);
                    stroke.Color = new SKColor(0x6E, 0x7A, 0x90, (byte)Math.Clamp((int)(node.EffectiveOpacity * 255f), 0, 255));
                    stroke.StrokeWidth = 1f;
                    canvas.DrawRoundRect(box, 2f, 2f, stroke);
                }
                else if (node.TypeName.Equals("Slider", StringComparison.OrdinalIgnoreCase))
                {
                    float trackH = 4f;
                    var track = SKRect.Create(rect.Left + 4f, rect.MidY - trackH * 0.5f, MathF.Max(4f, rect.Width - 8f), trackH);
                    fill.Color = new SKColor(0x3A, 0x41, 0x50, (byte)Math.Clamp((int)(node.EffectiveOpacity * 255f), 0, 255));
                    canvas.DrawRoundRect(track, 2f, 2f, fill);
                    fill.Color = new SKColor(0x4E, 0x9A, 0xF1, (byte)Math.Clamp((int)(node.EffectiveOpacity * 255f), 0, 255));
                    canvas.DrawCircle(track.MidX, track.MidY, 6f, fill);
                }

                if (!string.IsNullOrEmpty(node.Text))
                {
                    var fontStyle = (s.Bold, s.Italic) switch
                    {
                        (true, true) => SKFontStyle.BoldItalic,
                        (true, false) => SKFontStyle.Bold,
                        (false, true) => SKFontStyle.Italic,
                        _ => SKFontStyle.Normal
                    };
                    SKTypeface? ownedTf = SKFontManager.Default.MatchFamily("Segoe UI", fontStyle);
                    if (ReferenceEquals(ownedTf, SKTypeface.Default)) ownedTf = null;
                    try
                    {
                        using var font = new SKFont(ownedTf ?? SKTypeface.Default, MathF.Max(1f, s.FontSize)) { Edging = SKFontEdging.Antialias };
                        fill.Color = ToSkColor(s.Color, node.EffectiveOpacity);
                        float leftPad = s.PaddingLeft + s.BorderLeftWidth + (node.TypeName.Equals("Toggle", StringComparison.OrdinalIgnoreCase) ? 22f : 0f);
                        float innerW = MathF.Max(0f, rect.Width - leftPad - s.PaddingRight - s.BorderRightWidth);
                        float tw = font.MeasureText(node.Text, fill);
                        float tx = s.TextAlignH switch
                        {
                            1 => rect.Left + leftPad + (innerW - tw) * 0.5f,
                            2 => rect.Right - s.PaddingRight - s.BorderRightWidth - tw,
                            _ => rect.Left + leftPad
                        };
                        float ty = s.TextAlignV switch
                        {
                            1 => rect.Top + (rect.Height - font.Metrics.Ascent - font.Metrics.Descent) * 0.5f,
                            2 => rect.Bottom - s.PaddingBottom - font.Metrics.Descent,
                            _ => rect.Top + s.PaddingTop - font.Metrics.Ascent
                        };
                        canvas.DrawText(node.Text, tx, ty, SKTextAlign.Left, font, fill);
                    }
                    finally
                    {
                        ownedTf?.Dispose();
                    }
                }
            }

            for (int i = 0; i < node.Children.Count; i++)
            {
                RenderElementRecursive(canvas, node.Children[i], fill, stroke);
            }
        }
        finally
        {
            if (pushedClip) canvas.Restore();
        }
    }

    private static void EmitElementGpuRecursive(
        Scene3DGpuUiBatchSet target,
        UiToolkitElementNode node,
        UiToolkitComputedDocument doc,
        Scene3DUiCanvasBucket bucket,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        SKBitmap whiteBmp)
    {
        if (node.Style.DisplayNone || node.EffectiveOpacity <= 0.001f) return;

        var s = node.Style;
        var rect = node.LayoutRect;
        if (!s.VisibilityHidden && rect.Width > 0.1f && rect.Height > 0.1f)
        {
            var clipVec = node.ClipRect is { } c ? new Vector4(c.Left, c.Top, c.Right, c.Bottom) : Vector4.Zero;
            float hasClip = node.ClipRect.HasValue ? 1f : 0f;
            bool uniformBorders = MathF.Abs(s.BorderLeftWidth - s.BorderRightWidth) <= 0.05f
                && MathF.Abs(s.BorderLeftWidth - s.BorderTopWidth) <= 0.05f
                && MathF.Abs(s.BorderLeftWidth - s.BorderBottomWidth) <= 0.05f;
            float maxBw = MathF.Max(MathF.Max(s.BorderLeftWidth, s.BorderRightWidth), MathF.Max(s.BorderTopWidth, s.BorderBottomWidth));

            var localWorldMatrix = worldMatrix;
            var localWorldViewProj = worldViewProj;

            void EmitRoundedBoxBatch(SKRect boxRect, Vector4 fillCol, Vector4 borderCol, float borderW, Vector4 radii)
            {
                int startIdx = target.Indices.Count;
                AppendPlainQuad(target, boxRect, fillCol, new Vector4(boxRect.Width, boxRect.Height, 0f, borderW));
                var constants = new Scene3DUiConstants
                {
                    WorldViewProj = localWorldViewProj,
                    ClipRect = clipVec,
                    MaskSoftness = new Vector4(0f, 0f, hasClip, 0f),
                    UiColor = Vector4.One,
                    ModeAndRounding = new Vector4(2f, radii.X, borderW, 0f),
                    BorderColor = borderCol,
                    CornerRadii = radii,
                    ElementRect = new Vector4(boxRect.Width, boxRect.Height, 0f, node.EffectiveOpacity)
                };
                target.Batches.Add(new Scene3DGpuUiBatch
                {
                    Bucket = bucket,
                    StartIndex = startIdx,
                    IndexCount = target.Indices.Count - startIdx,
                    ShaderMode = Scene3DUiShaderMode.RoundedRect,
                    SortingOrder = doc.SortingOrder,
                    TargetTexturePathId = doc.TargetTexturePathId,
                    DepthTestEnabled = false,
                    DepthWriteEnabled = false,
                    TextureKey = Scene3DGpuUiBatchBuilder.WhiteTextureKey,
                    Constants = constants,
                    WorldMatrix = localWorldMatrix,
                    SubmissionOrder = target.Batches.Count
                });
            }

            if (s.BackgroundColor.W > 0.001f || (maxBw > 0.1f && s.BorderColor.W > 0.001f))
            {
                var radii = new Vector4(s.BorderRadiusTopLeft, s.BorderRadiusTopRight, s.BorderRadiusBottomRight, s.BorderRadiusBottomLeft);
                if (uniformBorders)
                {
                    EmitRoundedBoxBatch(rect, s.BackgroundColor, s.BorderColor, s.BorderLeftWidth, radii);
                }
                else
                {
                    if (s.BackgroundColor.W > 0.001f)
                    {
                        EmitRoundedBoxBatch(rect, s.BackgroundColor, Vector4.Zero, 0f, radii);
                    }
                    if (s.BorderColor.W > 0.001f)
                    {
                        if (s.BorderLeftWidth > 0.1f) EmitRoundedBoxBatch(SKRect.Create(rect.Left, rect.Top, s.BorderLeftWidth, rect.Height), s.BorderColor, Vector4.Zero, 0f, Vector4.Zero);
                        if (s.BorderRightWidth > 0.1f) EmitRoundedBoxBatch(SKRect.Create(rect.Right - s.BorderRightWidth, rect.Top, s.BorderRightWidth, rect.Height), s.BorderColor, Vector4.Zero, 0f, Vector4.Zero);
                        if (s.BorderTopWidth > 0.1f) EmitRoundedBoxBatch(SKRect.Create(rect.Left, rect.Top, rect.Width, s.BorderTopWidth), s.BorderColor, Vector4.Zero, 0f, Vector4.Zero);
                        if (s.BorderBottomWidth > 0.1f) EmitRoundedBoxBatch(SKRect.Create(rect.Left, rect.Bottom - s.BorderBottomWidth, rect.Width, s.BorderBottomWidth), s.BorderColor, Vector4.Zero, 0f, Vector4.Zero);
                    }
                }
            }

            if (node.TypeName.Equals("Toggle", StringComparison.OrdinalIgnoreCase))
            {
                float boxSz = MathF.Min(16f, MathF.Max(10f, rect.Height - 4f));
                var box = SKRect.Create(rect.Left + s.PaddingLeft, rect.MidY - boxSz * 0.5f, boxSz, boxSz);
                EmitRoundedBoxBatch(box, new Vector4(0.118f, 0.133f, 0.165f, 1f), new Vector4(0.431f, 0.478f, 0.565f, 1f), 1f, new Vector4(2f));
            }
            else if (node.TypeName.Equals("Slider", StringComparison.OrdinalIgnoreCase))
            {
                float trackH = 4f;
                var track = SKRect.Create(rect.Left + 4f, rect.MidY - trackH * 0.5f, MathF.Max(4f, rect.Width - 8f), trackH);
                EmitRoundedBoxBatch(track, new Vector4(0.227f, 0.255f, 0.314f, 1f), Vector4.Zero, 0f, new Vector4(2f));
                var thumb = SKRect.Create(track.MidX - 6f, track.MidY - 6f, 12f, 12f);
                EmitRoundedBoxBatch(thumb, new Vector4(0.306f, 0.604f, 0.945f, 1f), Vector4.Zero, 0f, new Vector4(6f));
            }

            if (!string.IsNullOrEmpty(node.Text))
            {
                int tw = Math.Max(1, (int)MathF.Ceiling(rect.Width));
                int th = Math.Max(1, (int)MathF.Ceiling(rect.Height));
                var textBmp = new SKBitmap(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul));
                try
                {
                    using (var textCanvas = new SKCanvas(textBmp))
                    {
                        textCanvas.Clear(SKColors.Transparent);
                        var fontStyle = (s.Bold, s.Italic) switch
                        {
                            (true, true) => SKFontStyle.BoldItalic,
                            (true, false) => SKFontStyle.Bold,
                            (false, true) => SKFontStyle.Italic,
                            _ => SKFontStyle.Normal
                        };
                        SKTypeface? ownedTf = SKFontManager.Default.MatchFamily("Segoe UI", fontStyle);
                        if (ReferenceEquals(ownedTf, SKTypeface.Default)) ownedTf = null;
                        try
                        {
                            using var font = new SKFont(ownedTf ?? SKTypeface.Default, MathF.Max(1f, s.FontSize)) { Edging = SKFontEdging.Antialias };
                            using var paint = new SKPaint { Color = ToSkColor(s.Color, node.EffectiveOpacity), IsAntialias = true };
                            float leftPad = s.PaddingLeft + s.BorderLeftWidth + (node.TypeName.Equals("Toggle", StringComparison.OrdinalIgnoreCase) ? 22f : 0f);
                            float innerW = MathF.Max(0f, tw - leftPad - s.PaddingRight - s.BorderRightWidth);
                            float lw = font.MeasureText(node.Text, paint);
                            float tx = s.TextAlignH switch
                            {
                                1 => leftPad + (innerW - lw) * 0.5f,
                                2 => tw - s.PaddingRight - s.BorderRightWidth - lw,
                                _ => leftPad
                            };
                            float ty = s.TextAlignV switch
                            {
                                1 => (th - font.Metrics.Ascent - font.Metrics.Descent) * 0.5f,
                                2 => th - s.PaddingBottom - font.Metrics.Descent,
                                _ => s.PaddingTop - font.Metrics.Ascent
                            };
                            textCanvas.DrawText(node.Text, tx, ty, SKTextAlign.Left, font, paint);
                            textCanvas.Flush();
                        }
                        finally
                        {
                            ownedTf?.Dispose();
                        }
                    }
                }
                catch
                {
                    textBmp.Dispose();
                    throw;
                }

                string key = $"__uitoolkit_text_{node.Id}_{target.DynamicTextures.Count}";
                target.RegisterDynamicTexture(key, textBmp);
                int startIdx = target.Indices.Count;
                AppendPlainQuad(target, rect, Vector4.One, Vector4.Zero);
                var constants = new Scene3DUiConstants
                {
                    WorldViewProj = worldViewProj,
                    ClipRect = clipVec,
                    MaskSoftness = new Vector4(0f, 0f, hasClip, 0f),
                    UiColor = Vector4.One,
                    ModeAndRounding = Vector4.Zero,
                    ElementRect = new Vector4(rect.Width, rect.Height, 0f, 1f)
                };
                target.Batches.Add(new Scene3DGpuUiBatch
                {
                    Bucket = bucket,
                    StartIndex = startIdx,
                    IndexCount = target.Indices.Count - startIdx,
                    ShaderMode = Scene3DUiShaderMode.Standard,
                    SortingOrder = doc.SortingOrder,
                    TargetTexturePathId = doc.TargetTexturePathId,
                    DepthTestEnabled = false,
                    DepthWriteEnabled = false,
                    TextureKey = key,
                    Constants = constants,
                    WorldMatrix = worldMatrix,
                    SubmissionOrder = target.Batches.Count
                });
            }
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            EmitElementGpuRecursive(target, node.Children[i], doc, bucket, worldMatrix, worldViewProj, whiteBmp);
        }
    }

    private static void AppendPlainQuad(Scene3DGpuUiBatchSet target, SKRect r, Vector4 col, Vector4 extra)
    {
        int b = target.Vertices.Count;
        target.Vertices.Add(new Scene3DUiGpuVertex { Position = new Vector3(r.Left, r.Top, 0f), Uv0 = new Vector2(0f, 0f), ClipPos = new Vector2(r.Left, r.Top), Color = col, Extra = extra });
        target.Vertices.Add(new Scene3DUiGpuVertex { Position = new Vector3(r.Right, r.Top, 0f), Uv0 = new Vector2(1f, 0f), ClipPos = new Vector2(r.Right, r.Top), Color = col, Extra = extra });
        target.Vertices.Add(new Scene3DUiGpuVertex { Position = new Vector3(r.Right, r.Bottom, 0f), Uv0 = new Vector2(1f, 1f), ClipPos = new Vector2(r.Right, r.Bottom), Color = col, Extra = extra });
        target.Vertices.Add(new Scene3DUiGpuVertex { Position = new Vector3(r.Left, r.Bottom, 0f), Uv0 = new Vector2(0f, 1f), ClipPos = new Vector2(r.Left, r.Bottom), Color = col, Extra = extra });
        target.Indices.Add(b);
        target.Indices.Add(b + 1);
        target.Indices.Add(b + 2);
        target.Indices.Add(b);
        target.Indices.Add(b + 2);
        target.Indices.Add(b + 3);
    }

    private static List<UiToolkitSimpleSelector> ParseUssSelector(string raw, out int specificity)
    {
        specificity = 0;
        var result = new List<UiToolkitSimpleSelector>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var tokens = new List<(int Rel, string Token)>();
        var parts = raw.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        int nextRel = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == ">")
            {
                nextRel = 1;
                continue;
            }
            tokens.Add((tokens.Count == 0 ? 0 : (nextRel == 1 ? 1 : 2), parts[i]));
            nextRel = 0;
        }

        for (int t = 0; t < tokens.Count; t++)
        {
            var tok = tokens[t].Token;
            var selParts = new List<UiToolkitSelectorPart>();
            int pos = 0;
            while (pos < tok.Length)
            {
                char ch = tok[pos];
                if (ch == '*')
                {
                    selParts.Add(new UiToolkitSelectorPart(1, "*"));
                    pos++;
                    continue;
                }

                int partType = 2;
                if (ch == '.') { partType = 3; pos++; specificity += 100; }
                else if (ch == '#') { partType = 6; pos++; specificity += 10000; }
                else if (ch == ':') { partType = 4; pos++; specificity += 100; }
                else { specificity += 1; }

                int start = pos;
                while (pos < tok.Length && tok[pos] is not ('.' or '#' or ':' or '*')) pos++;
                string val = tok.Substring(start, pos - start);
                if (!string.IsNullOrEmpty(val))
                {
                    selParts.Add(new UiToolkitSelectorPart(partType, val));
                }
            }

            if (selParts.Count > 0)
            {
                result.Add(new UiToolkitSimpleSelector(tokens[t].Rel, selParts));
            }
        }

        return result;
    }

    private static void ParseInlineStyle(string raw, Dictionary<string, string> target)
    {
        var list = new List<(string, string)>();
        ParseInlineStyleList(raw, list);
        for (int i = 0; i < list.Count; i++) target[list[i].Item1] = list[i].Item2;
    }

    private static void ParseInlineStyleList(string raw, List<(string, string)> target)
    {
        var decls = raw.Split(';');
        for (int i = 0; i < decls.Length; i++)
        {
            int colon = decls[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = decls[i].Substring(0, colon).Trim();
            string v = decls[i].Substring(colon + 1).Trim();
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
            {
                target.Add((k, v));
            }
        }
    }

    private static void ApplyStyleProperty(UiToolkitResolvedStyle s, string rawName, string rawVal)
    {
        string prop = rawName.Trim().ToLowerInvariant();
        string val = rawVal.Trim();
        switch (prop)
        {
            case "display": s.DisplayNone = val.Equals("none", StringComparison.OrdinalIgnoreCase); break;
            case "visibility": s.VisibilityHidden = val.Equals("hidden", StringComparison.OrdinalIgnoreCase); break;
            case "position": s.PositionAbsolute = val.Equals("absolute", StringComparison.OrdinalIgnoreCase); break;
            case "overflow": s.OverflowHidden = val.Equals("hidden", StringComparison.OrdinalIgnoreCase); break;
            case "flex-direction":
                s.FlexDirection = val.ToLowerInvariant() switch
                {
                    "row" => UiToolkitFlexDirection.Row,
                    "row-reverse" => UiToolkitFlexDirection.RowReverse,
                    "column-reverse" => UiToolkitFlexDirection.ColumnReverse,
                    _ => UiToolkitFlexDirection.Column
                };
                break;
            case "flex-wrap":
                s.FlexWrap = val.ToLowerInvariant() switch
                {
                    "wrap" => UiToolkitFlexWrap.Wrap,
                    "wrap-reverse" => UiToolkitFlexWrap.WrapReverse,
                    _ => UiToolkitFlexWrap.NoWrap
                };
                break;
            case "justify-content":
                s.JustifyContent = val.ToLowerInvariant() switch
                {
                    "center" => UiToolkitJustify.Center,
                    "flex-end" => UiToolkitJustify.FlexEnd,
                    "space-between" => UiToolkitJustify.SpaceBetween,
                    "space-around" => UiToolkitJustify.SpaceAround,
                    "space-evenly" => UiToolkitJustify.SpaceEvenly,
                    _ => UiToolkitJustify.FlexStart
                };
                break;
            case "align-items": s.AlignItems = ParseAlign(val, UiToolkitAlign.Stretch); break;
            case "align-self": s.AlignSelf = ParseAlign(val, UiToolkitAlign.Auto); break;
            case "flex-grow": if (TryParseFloat(val, out float fg)) s.FlexGrow = MathF.Max(0f, fg); break;
            case "flex-shrink": if (TryParseFloat(val, out float fs)) s.FlexShrink = MathF.Max(0f, fs); break;
            case "flex-basis": s.FlexBasis = ParseLength(val); break;
            case "flex":
                var fp = val.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (fp.Length >= 1 && TryParseFloat(fp[0], out float g0)) s.FlexGrow = MathF.Max(0f, g0);
                if (fp.Length >= 2 && TryParseFloat(fp[1], out float s0)) s.FlexShrink = MathF.Max(0f, s0);
                if (fp.Length >= 3) s.FlexBasis = ParseLength(fp[2]);
                break;
            case "width": s.Width = ParseLength(val); break;
            case "height": s.Height = ParseLength(val); break;
            case "min-width": s.MinWidth = ParseLength(val); break;
            case "min-height": s.MinHeight = ParseLength(val); break;
            case "max-width": s.MaxWidth = ParseLength(val); break;
            case "max-height": s.MaxHeight = ParseLength(val); break;
            case "left": s.Left = ParseLength(val); break;
            case "top": s.Top = ParseLength(val); break;
            case "right": s.Right = ParseLength(val); break;
            case "bottom": s.Bottom = ParseLength(val); break;
            case "margin": ApplyBoxShorthand(val, (l, t, r, b) => { s.MarginLeft = l; s.MarginTop = t; s.MarginRight = r; s.MarginBottom = b; }); break;
            case "margin-left": s.MarginLeft = ParsePx(val); break;
            case "margin-top": s.MarginTop = ParsePx(val); break;
            case "margin-right": s.MarginRight = ParsePx(val); break;
            case "margin-bottom": s.MarginBottom = ParsePx(val); break;
            case "padding": ApplyBoxShorthand(val, (l, t, r, b) => { s.PaddingLeft = l; s.PaddingTop = t; s.PaddingRight = r; s.PaddingBottom = b; }); break;
            case "padding-left": s.PaddingLeft = ParsePx(val); break;
            case "padding-top": s.PaddingTop = ParsePx(val); break;
            case "padding-right": s.PaddingRight = ParsePx(val); break;
            case "padding-bottom": s.PaddingBottom = ParsePx(val); break;
            case "border-width": ApplyBoxShorthand(val, (l, t, r, b) => { s.BorderLeftWidth = l; s.BorderTopWidth = t; s.BorderRightWidth = r; s.BorderBottomWidth = b; }); break;
            case "border-left-width": s.BorderLeftWidth = ParsePx(val); break;
            case "border-top-width": s.BorderTopWidth = ParsePx(val); break;
            case "border-right-width": s.BorderRightWidth = ParsePx(val); break;
            case "border-bottom-width": s.BorderBottomWidth = ParsePx(val); break;
            case "border-radius": ApplyBoxShorthand(val, (tl, tr, br, bl) => { s.BorderRadiusTopLeft = tl; s.BorderRadiusTopRight = tr; s.BorderRadiusBottomRight = br; s.BorderRadiusBottomLeft = bl; }); break;
            case "border-top-left-radius": s.BorderRadiusTopLeft = ParsePx(val); break;
            case "border-top-right-radius": s.BorderRadiusTopRight = ParsePx(val); break;
            case "border-bottom-right-radius": s.BorderRadiusBottomRight = ParsePx(val); break;
            case "border-bottom-left-radius": s.BorderRadiusBottomLeft = ParsePx(val); break;
            case "opacity": if (TryParseFloat(val, out float op)) s.Opacity = Math.Clamp(op, 0f, 1f); break;
            case "background-color": if (TryParseColor(val, out var bg)) s.BackgroundColor = bg; break;
            case "border-color":
            case "border-left-color":
            case "border-top-color":
            case "border-right-color":
            case "border-bottom-color":
                if (TryParseColor(val, out var bc)) s.BorderColor = bc;
                break;
            case "color": if (TryParseColor(val, out var tc)) s.Color = tc; break;
            case "font-size": float fsz = ParsePx(val); if (fsz > 0f) s.FontSize = fsz; break;
            case "-unity-font-style":
                s.Bold = val.Contains("bold", StringComparison.OrdinalIgnoreCase);
                s.Italic = val.Contains("italic", StringComparison.OrdinalIgnoreCase);
                break;
            case "-unity-text-align":
                if (val.Contains("middle", StringComparison.OrdinalIgnoreCase)) s.TextAlignV = 1;
                else if (val.Contains("lower", StringComparison.OrdinalIgnoreCase)) s.TextAlignV = 2;
                else s.TextAlignV = 0;
                if (val.Contains("center", StringComparison.OrdinalIgnoreCase)) s.TextAlignH = 1;
                else if (val.Contains("right", StringComparison.OrdinalIgnoreCase)) s.TextAlignH = 2;
                else s.TextAlignH = 0;
                break;
        }
    }

    private static UiToolkitAlign ParseAlign(string val, UiToolkitAlign fallback) => val.ToLowerInvariant() switch
    {
        "flex-start" => UiToolkitAlign.FlexStart,
        "center" => UiToolkitAlign.Center,
        "flex-end" => UiToolkitAlign.FlexEnd,
        "stretch" => UiToolkitAlign.Stretch,
        "auto" => UiToolkitAlign.Auto,
        _ => fallback
    };

    private static void ApplyBoxShorthand(string raw, Action<float, float, float, float> assign)
    {
        var p = raw.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 1)
        {
            float v = ParsePx(p[0]);
            assign(v, v, v, v);
        }
        else if (p.Length == 2)
        {
            float v = ParsePx(p[0]);
            float h = ParsePx(p[1]);
            assign(h, v, h, v);
        }
        else if (p.Length == 3)
        {
            float t = ParsePx(p[0]);
            float h = ParsePx(p[1]);
            float b = ParsePx(p[2]);
            assign(h, t, h, b);
        }
        else if (p.Length >= 4)
        {
            assign(ParsePx(p[3]), ParsePx(p[0]), ParsePx(p[1]), ParsePx(p[2]));
        }
    }

    private static UiToolkitLength ParseLength(string raw)
    {
        string v = raw.Trim();
        if (v.Equals("auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(v)) return UiToolkitLength.Auto;
        if (v.EndsWith('%') && TryParseFloat(v.Substring(0, v.Length - 1), out float pct)) return UiToolkitLength.Percent(pct);
        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase) && TryParseFloat(v.Substring(0, v.Length - 2), out float px)) return UiToolkitLength.Px(px);
        return TryParseFloat(v, out float n) ? UiToolkitLength.Px(n) : UiToolkitLength.Auto;
    }

    private static float ParsePx(string raw)
    {
        string v = raw.Trim();
        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase)) v = v.Substring(0, v.Length - 2);
        return TryParseFloat(v, out float n) ? n : 0f;
    }

    private static bool TryParseFloat(string s, out float value) =>
        float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static bool TryParseColor(string raw, out Vector4 color)
    {
        color = Vector4.Zero;
        string v = raw.Trim();
        if (NamedColors.TryGetValue(v, out var named))
        {
            color = named;
            return true;
        }
        if (v.StartsWith('#'))
        {
            string hex = v.Substring(1);
            if (hex.Length == 3 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb3))
            {
                color = new Vector4((((rgb3 >> 8) & 0xF) * 17) / 255f, (((rgb3 >> 4) & 0xF) * 17) / 255f, ((rgb3 & 0xF) * 17) / 255f, 1f);
                return true;
            }
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb6))
            {
                color = new Vector4(((rgb6 >> 16) & 0xFF) / 255f, ((rgb6 >> 8) & 0xFF) / 255f, (rgb6 & 0xFF) / 255f, 1f);
                return true;
            }
            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba8))
            {
                color = new Vector4(((rgba8 >> 24) & 0xFF) / 255f, ((rgba8 >> 16) & 0xFF) / 255f, ((rgba8 >> 8) & 0xFF) / 255f, (rgba8 & 0xFF) / 255f);
                return true;
            }
        }
        if ((v.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase) || v.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase)) && v.EndsWith(')'))
        {
            int open = v.IndexOf('(');
            var nums = v.Substring(open + 1, v.Length - open - 2).Split(',');
            if (nums.Length >= 3 && TryParseFloat(nums[0], out float r) && TryParseFloat(nums[1], out float g) && TryParseFloat(nums[2], out float b))
            {
                float a = nums.Length >= 4 && TryParseFloat(nums[3], out float pa) ? pa : 1f;
                float div = (r > 1f || g > 1f || b > 1f) ? 255f : 1f;
                color = new Vector4(Math.Clamp(r / div, 0f, 1f), Math.Clamp(g / div, 0f, 1f), Math.Clamp(b / div, 0f, 1f), Math.Clamp(a, 0f, 1f));
                return true;
            }
        }
        return false;
    }

    private static string FormatSerializedValue(int valueType, int valueIndex, List<float> floats, List<(int Unit, float Value)> dims, List<Vector4> colors, List<string> strings) => valueType switch
    {
        1 => valueIndex switch { 0 => "inherit", 1 => "initial", 2 => "auto", 3 => "unset", 4 => "true", 5 => "false", 6 => "none", _ => string.Empty },
        2 when valueIndex >= 0 && valueIndex < floats.Count => floats[valueIndex].ToString("0.####", CultureInfo.InvariantCulture),
        3 when valueIndex >= 0 && valueIndex < dims.Count => dims[valueIndex].Value.ToString("0.####", CultureInfo.InvariantCulture) + (dims[valueIndex].Unit == 2 ? "%" : "px"),
        4 when valueIndex >= 0 && valueIndex < colors.Count => string.Create(CultureInfo.InvariantCulture, $"rgba({MathF.Round(colors[valueIndex].X * 255f)}, {MathF.Round(colors[valueIndex].Y * 255f)}, {MathF.Round(colors[valueIndex].Z * 255f)}, {colors[valueIndex].W:0.####})"),
        7 or 8 or 9 or 10 when valueIndex >= 0 && valueIndex < strings.Count => strings[valueIndex],
        _ => string.Empty
    };

    private static SKColor ToSkColor(Vector4 c, float alphaMult) => new(
        (byte)Math.Clamp((int)MathF.Round(c.X * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.Y * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.Z * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.W * alphaMult * 255f), 0, 255));

    private static string StripNamespace(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0 && dot + 1 < name.Length ? name.Substring(dot + 1) : name;
    }

    private static OrderedDictionary? ReadFields(MonoBehaviour mb, Func<MonoBehaviour, OrderedDictionary?>? fieldReader)
    {
        if (fieldReader != null)
        {
            var custom = fieldReader(mb);
            if (custom != null) return custom;
        }
        try { return mb.ToType(); }
        catch { return null; }
    }

    private static AssetStudio.Object? ResolveObject(SerializedFile? sf, int fileId, long pathId, Func<SerializedFile, int, long, AssetStudio.Object?>? resolver)
    {
        if (sf == null || pathId == 0) return null;
        if (resolver != null)
        {
            var r = resolver(sf, fileId, pathId);
            if (r != null) return r;
        }
        var ptr = new PPtr<AssetStudio.Object>(fileId, pathId, sf);
        return ptr.TryGet(out var obj) ? obj : null;
    }

    private static bool TryGetValue(IDictionary? dict, string key, out object? value)
    {
        value = null;
        if (dict == null) return false;
        if (dict.Contains(key)) { value = dict[key]; return true; }
        foreach (DictionaryEntry e in dict)
        {
            if (e.Key is string k && k.Equals(key, StringComparison.OrdinalIgnoreCase)) { value = e.Value; return true; }
        }
        return false;
    }

    private static bool TryGetDict(IDictionary? dict, string key, out IDictionary? nested)
    {
        nested = null;
        if (TryGetValue(dict, key, out var raw) && raw is IDictionary d) { nested = d; return true; }
        return false;
    }

    private static IEnumerable<IDictionary> EnumerateDicts(IDictionary? dict, string key)
    {
        var seq = Unwrap(dict, key);
        if (seq == null) yield break;
        foreach (var item in seq) { if (item is IDictionary d) yield return d; }
    }

    private static IEnumerable<string> EnumerateStrings(IDictionary? dict, string key)
    {
        var seq = Unwrap(dict, key);
        if (seq == null) yield break;
        foreach (var item in seq) { if (item is string s) yield return s; }
    }

    private static List<float> ReadFloatList(IDictionary? dict, string key)
    {
        var list = new List<float>();
        var seq = Unwrap(dict, key);
        if (seq == null) return list;
        foreach (var item in seq) list.Add(ConvertFloat(item, 0f));
        return list;
    }

    private static List<(int Unit, float Value)> ReadDimensionList(IDictionary? dict, string key)
    {
        var list = new List<(int, float)>();
        foreach (var d in EnumerateDicts(dict, key)) list.Add((ReadInt(d, "unit", 0), ReadFloat(d, "value", 0f)));
        return list;
    }

    private static List<Vector4> ReadColorList(IDictionary? dict, string key)
    {
        var list = new List<Vector4>();
        foreach (var c in EnumerateDicts(dict, key)) list.Add(new Vector4(ReadFloat(c, "r", 0f), ReadFloat(c, "g", 0f), ReadFloat(c, "b", 0f), ReadFloat(c, "a", 1f)));
        return list;
    }

    private static IEnumerable? Unwrap(IDictionary? dict, string key)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null || raw is string) return null;
        if (raw is IDictionary w && TryGetValue(w, "Array", out var inner) && inner is IEnumerable seq) return seq;
        return raw as IEnumerable;
    }

    private static string ReadString(IDictionary? d, string k, string fb) => TryGetValue(d, k, out var r) && r is string s ? s : fb;
    private static int ReadInt(IDictionary? d, string k, int fb) => TryGetValue(d, k, out var r) && r != null ? r switch { int i => i, uint u => unchecked((int)u), long l => (int)l, _ => fb } : fb;
    private static long ReadLong(IDictionary? d, string k, long fb) => TryGetValue(d, k, out var r) && r != null ? r switch { long l => l, int i => i, uint u => u, _ => fb } : fb;
    private static float ReadFloat(IDictionary? d, string k, float fb) => TryGetValue(d, k, out var r) ? ConvertFloat(r, fb) : fb;
    private static float ConvertFloat(object? r, float fb) => r switch { float f when float.IsFinite(f) => f, double d when double.IsFinite(d) => (float)d, int i => i, long l => l, _ => fb };

    private static bool TryReadPPtr(IDictionary? dict, string key, out int fileId, out long pathId)
    {
        fileId = 0; pathId = 0;
        return TryGetDict(dict, key, out var ptr) && TryReadPPtr(ptr, out fileId, out pathId);
    }

    private static bool TryReadPPtr(IDictionary? ptr, out int fileId, out long pathId)
    {
        fileId = 0; pathId = 0;
        if (ptr == null || !TryGetValue(ptr, "m_PathID", out _)) return false;
        fileId = ReadInt(ptr, "m_FileID", 0);
        pathId = ReadLong(ptr, "m_PathID", 0L);
        return pathId != 0;
    }
}
