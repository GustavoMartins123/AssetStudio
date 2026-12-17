#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace AssetStudio;

public readonly record struct UiViewportResolution(string Name, int Width, int Height, float Dpi = 96f);

public enum UiScreenMatchMode
{
    MatchWidthOrHeight = 0,
    Expand = 1,
    Shrink = 2
}

public enum UiPhysicalUnit
{
    Centimeters = 0,
    Millimeters = 1,
    Inches = 2,
    Points = 3,
    Picas = 4
}

public enum UiLayoutGroupKind
{
    None = 0,
    Horizontal = 1,
    Vertical = 2,
    Grid = 3
}

public enum UiAspectRatioMode
{
    None = 0,
    WidthControlsHeight = 1,
    HeightControlsWidth = 2,
    FitInParent = 3,
    EnvelopeParent = 4
}

public enum UiLayoutIssueKind
{
    NaNOrInfiniteRect = 0,
    ZeroOrNegativeArea = 1,
    SevereViewportOverflow = 2,
    AspectRatioClipping = 3,
    MissingFontOrAtlasReference = 4,
    MissingSpriteReference = 5,
    InvalidAnchorRange = 6
}

public enum UiLayoutIssueSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed class UiCanvasScalerConfig
{
    public UiScaleMode ScaleMode { get; set; } = UiScaleMode.ConstantPixelSize;
    public float ScaleFactor { get; set; } = 1f;
    public float ReferenceResolutionX { get; set; } = 1920f;
    public float ReferenceResolutionY { get; set; } = 1080f;
    public UiScreenMatchMode ScreenMatchMode { get; set; } = UiScreenMatchMode.MatchWidthOrHeight;
    public float MatchWidthOrHeight { get; set; } = 0.5f;
    public UiPhysicalUnit PhysicalUnit { get; set; } = UiPhysicalUnit.Points;
    public float FallbackScreenDpi { get; set; } = 96f;
    public float DefaultSpriteDpi { get; set; } = 96f;
    public float ReferencePixelsPerUnit { get; set; } = 100f;
}

public sealed class UiLayoutGroupConfig
{
    public UiLayoutGroupKind Kind { get; set; } = UiLayoutGroupKind.None;
    public float PaddingLeft { get; set; }
    public float PaddingRight { get; set; }
    public float PaddingTop { get; set; }
    public float PaddingBottom { get; set; }
    public float SpacingX { get; set; }
    public float SpacingY { get; set; }
    public float CellSizeX { get; set; } = 100f;
    public float CellSizeY { get; set; } = 100f;
    public int GridConstraint { get; set; }
    public int GridConstraintCount { get; set; } = 2;
    public bool ChildControlWidth { get; set; }
    public bool ChildControlHeight { get; set; }
    public bool ChildForceExpandWidth { get; set; } = true;
    public bool ChildForceExpandHeight { get; set; } = true;
}

public sealed class UiAspectRatioFitterConfig
{
    public UiAspectRatioMode AspectMode { get; set; } = UiAspectRatioMode.None;
    public float AspectRatio { get; set; } = 1f;
}

public sealed class UiValidationNode
{
    public string Name { get; set; } = string.Empty;
    public string HierarchyPath { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public bool HasCanvas { get; set; }
    public UiCanvasRenderMode RenderMode { get; set; } = UiCanvasRenderMode.ScreenSpaceOverlay;
    public UiCanvasScalerConfig? CanvasScaler { get; set; }
    public Vector2 AnchorMin { get; set; } = new(0.5f, 0.5f);
    public Vector2 AnchorMax { get; set; } = new(0.5f, 0.5f);
    public Vector2 AnchoredPosition { get; set; } = Vector2.Zero;
    public Vector2 SizeDelta { get; set; } = new(100f, 100f);
    public Vector2 Pivot { get; set; } = new(0.5f, 0.5f);
    public Vector2 LocalScale { get; set; } = new(1f, 1f);
    public float LocalRotationZ { get; set; }
    public UiLayoutGroupConfig? LayoutGroup { get; set; }
    public UiAspectRatioFitterConfig? AspectRatioFitter { get; set; }
    public bool HasContentSizeFitter { get; set; }
    public bool HasMaskOrRectMask2D { get; set; }
    public bool HasGraphic { get; set; }
    public bool HasTextMeshPro { get; set; }
    public bool HasLegacyText { get; set; }
    public bool MissingFontOrAtlasReference { get; set; }
    public bool MissingSpriteReference { get; set; }
    public string? MissingReferenceDetail { get; set; }
    public List<UiValidationNode> Children { get; } = new();
}

public sealed class UiLayoutValidationIssue
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UiLayoutIssueKind Kind { get; init; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UiLayoutIssueSeverity Severity { get; init; }

    public string ResolutionName { get; init; } = string.Empty;
    public string CanvasName { get; init; } = string.Empty;
    public string ElementName { get; init; } = string.Empty;
    public string ElementPath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public float RectX { get; init; }
    public float RectY { get; init; }
    public float RectWidth { get; init; }
    public float RectHeight { get; init; }
    public int ViewportWidth { get; init; }
    public int ViewportHeight { get; init; }
}

public sealed class UiResolutionValidationSummary
{
    public string ResolutionName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public float Dpi { get; init; }
    public int CanvasesEvaluated { get; init; }
    public int ElementsEvaluated { get; init; }
    public float PrimaryScaleFactor { get; init; }
    public int IssueCount { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public bool Passed { get; init; }
}

public sealed class UiMultiResolutionValidationReport
{
    public int TotalCanvases { get; init; }
    public int TotalUiElements { get; init; }
    public int TotalTextMeshProComponents { get; init; }
    public int ResolutionsEvaluated { get; init; }
    public bool Passed { get; init; }
    public int TotalIssues { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public List<UiResolutionValidationSummary> PerResolutionResults { get; init; } = new();
    public List<UiLayoutValidationIssue> Issues { get; init; } = new();
}

public sealed class UiToolkitDocumentValidationResult
{
    public bool IsValid { get; init; }
    public string DocumentKind { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public int ElementOrRuleCount { get; init; }
    public List<string> Errors { get; init; } = new();
}

/// <summary>
/// Evaluates Unity Canvas / CanvasScaler / RectTransform / LayoutGroup / TextMeshPro hierarchies across
/// arbitrary resolution matrices and validates UI Toolkit UXML/USS syntax without artificial limits.
/// </summary>
public static class UiMultiResolutionValidator
{
    private const float OverflowMarginToleranceFraction = 0.25f;
    private const float OverflowPixelEpsilon = 2.0f;

    public static IReadOnlyList<UiViewportResolution> StandardResolutions { get; } = new UiViewportResolution[]
    {
        new("HD_16_9", 1280, 720, 96f),
        new("FHD_16_9", 1920, 1080, 96f),
        new("QHD_16_9", 2560, 1440, 120f),
        new("UHD_4K_16_9", 3840, 2160, 192f),
        new("Portrait_9_16", 1080, 1920, 326f),
        new("Ultrawide_21_9", 2560, 1080, 96f)
    };

    /// <summary>
    /// Computes Unity's exact CanvasScaler scale factor for ConstantPixelSize, ScaleWithScreenSize
    /// (MatchWidthOrHeight, Expand, Shrink), and ConstantPhysicalSize.
    /// </summary>
    public static float ComputeCanvasScalerFactor(UiCanvasScalerConfig? config, UiViewportResolution resolution)
    {
        float safeW = resolution.Width > 0 ? resolution.Width : 1920f;
        float safeH = resolution.Height > 0 ? resolution.Height : 1080f;

        if (config == null)
        {
            return 1f;
        }

        switch (config.ScaleMode)
        {
            case UiScaleMode.ConstantPixelSize:
            {
                float sf = float.IsFinite(config.ScaleFactor) && config.ScaleFactor > 0.0001f
                    ? config.ScaleFactor
                    : 1f;
                return sf;
            }

            case UiScaleMode.ScaleWithScreenSize:
            {
                float refW = float.IsFinite(config.ReferenceResolutionX) && config.ReferenceResolutionX > 0.0001f
                    ? config.ReferenceResolutionX
                    : 800f;
                float refH = float.IsFinite(config.ReferenceResolutionY) && config.ReferenceResolutionY > 0.0001f
                    ? config.ReferenceResolutionY
                    : 600f;

                float factor = config.ScreenMatchMode switch
                {
                    UiScreenMatchMode.Expand => MathF.Min(safeW / refW, safeH / refH),
                    UiScreenMatchMode.Shrink => MathF.Max(safeW / refW, safeH / refH),
                    _ => ComputeMatchWidthOrHeightScale(safeW, safeH, refW, refH, config.MatchWidthOrHeight)
                };

                return float.IsFinite(factor) && factor > 0.0001f ? factor : 1f;
            }

            case UiScaleMode.ConstantPhysicalSize:
            {
                float currentDpi = float.IsFinite(resolution.Dpi) && resolution.Dpi > 0.0001f
                    ? resolution.Dpi
                    : (float.IsFinite(config.FallbackScreenDpi) && config.FallbackScreenDpi > 0.0001f
                        ? config.FallbackScreenDpi
                        : 96f);

                float targetDpi = config.PhysicalUnit switch
                {
                    UiPhysicalUnit.Centimeters => 2.54f,
                    UiPhysicalUnit.Millimeters => 25.4f,
                    UiPhysicalUnit.Inches => 1f,
                    UiPhysicalUnit.Points => 72f,
                    UiPhysicalUnit.Picas => 6f,
                    _ => 72f
                };

                float factor = currentDpi / targetDpi;
                return float.IsFinite(factor) && factor > 0.0001f ? factor : 1f;
            }

            default:
                return 1f;
        }
    }

    private static float ComputeMatchWidthOrHeightScale(float width, float height, float refWidth, float refHeight, float matchWidthOrHeight)
    {
        float match = float.IsFinite(matchWidthOrHeight) ? Math.Clamp(matchWidthOrHeight, 0f, 1f) : 0.5f;
        float logWidth = MathF.Log2(width / refWidth);
        float logHeight = MathF.Log2(height / refHeight);
        float logWeightedAverage = logWidth + (logHeight - logWidth) * match;
        return MathF.Pow(2f, logWeightedAverage);
    }

    /// <summary>
    /// Evaluates Canvas validation trees across all requested resolutions (defaults to StandardResolutions).
    /// Supports an unbounded number of resolutions and UI nodes.
    /// </summary>
    public static UiMultiResolutionValidationReport ValidateCanvasNodes(
        IReadOnlyList<UiValidationNode> canvasRoots,
        IReadOnlyList<UiViewportResolution>? resolutions = null)
    {
        var effectiveResolutions = resolutions is { Count: > 0 } ? resolutions : StandardResolutions;
        var issues = new List<UiLayoutValidationIssue>();
        var perResSummaries = new List<UiResolutionValidationSummary>(effectiveResolutions.Count);

        int totalElements = 0;
        int totalTmp = 0;
        for (int i = 0; i < canvasRoots.Count; i++)
        {
            CountHierarchyMetrics(canvasRoots[i], ref totalElements, ref totalTmp);
        }

        // Pre-compute reference-aspect overflow baselines per node to distinguish AspectRatioClipping
        // from permanent SevereViewportOverflow at all resolutions.
        var fitsAtReferenceByPath = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (int c = 0; c < canvasRoots.Count; c++)
        {
            var canvas = canvasRoots[c];
            if (canvas == null || !canvas.IsActive || canvas.RenderMode == UiCanvasRenderMode.WorldSpace)
            {
                continue;
            }

            var scaler = canvas.CanvasScaler;
            int refW = scaler != null && scaler.ReferenceResolutionX >= 1f ? (int)MathF.Round(scaler.ReferenceResolutionX) : 1920;
            int refH = scaler != null && scaler.ReferenceResolutionY >= 1f ? (int)MathF.Round(scaler.ReferenceResolutionY) : 1080;
            var refRes = new UiViewportResolution("Reference", refW, refH, 96f);
            float refScale = ComputeCanvasScalerFactor(scaler, refRes);
            float refCanvasW = refRes.Width / refScale;
            float refCanvasH = refRes.Height / refScale;
            var rootRect = new UiRect(0f, 0f, refCanvasW, refCanvasH);

            EvaluateCanvasForBaseline(canvas, rootRect, refCanvasW, refCanvasH, clippedByMask: false, fitsAtReferenceByPath);
        }

        // Track one-time reference diagnostics so MissingFont/MissingSprite/InvalidAnchor aren't duplicated N times across N resolutions.
        var reportedStaticIssues = new HashSet<(UiLayoutIssueKind Kind, string Path)>();

        for (int r = 0; r < effectiveResolutions.Count; r++)
        {
            var res = effectiveResolutions[r];
            int resIssueStart = issues.Count;
            int evaluatedElements = 0;
            float primaryScale = 1f;
            bool capturedPrimaryScale = false;

            for (int c = 0; c < canvasRoots.Count; c++)
            {
                var canvas = canvasRoots[c];
                if (canvas == null || !canvas.IsActive)
                {
                    continue;
                }

                float scaleFactor = ComputeCanvasScalerFactor(canvas.CanvasScaler, res);
                if (!capturedPrimaryScale)
                {
                    primaryScale = scaleFactor;
                    capturedPrimaryScale = true;
                }

                if (canvas.RenderMode == UiCanvasRenderMode.WorldSpace)
                {
                    // Still check static issues (NaN, invalid anchors, missing font/sprite) on WorldSpace canvases.
                    EvaluateStaticOnlyRecursive(canvas, canvas.Name, res, issues, reportedStaticIssues, ref evaluatedElements);
                    continue;
                }

                float canvasW = res.Width / scaleFactor;
                float canvasH = res.Height / scaleFactor;
                var canvasRect = new UiRect(0f, 0f, canvasW, canvasH);
                var refAspect = (canvas.CanvasScaler != null && canvas.CanvasScaler.ReferenceResolutionY > 0f)
                    ? canvas.CanvasScaler.ReferenceResolutionX / canvas.CanvasScaler.ReferenceResolutionY
                    : (16f / 9f);
                float curAspect = res.Height > 0 ? (float)res.Width / res.Height : (16f / 9f);
                bool aspectDiverges = MathF.Abs(curAspect - refAspect) > 0.25f;

                evaluatedElements++;
                CheckStaticNodeIntegrity(canvas, canvas.Name, res, canvasRect, scaleFactor, issues, reportedStaticIssues);

                EvaluateChildrenRecursive(
                    canvas,
                    canvasRect,
                    canvas.Name,
                    res,
                    canvasW,
                    canvasH,
                    scaleFactor,
                    clippedByMask: canvas.HasMaskOrRectMask2D,
                    aspectDiverges,
                    fitsAtReferenceByPath,
                    issues,
                    reportedStaticIssues,
                    ref evaluatedElements);
            }

            int resIssues = issues.Count - resIssueStart;
            int resErrors = 0;
            int resWarnings = 0;
            for (int i = resIssueStart; i < issues.Count; i++)
            {
                if (issues[i].Severity == UiLayoutIssueSeverity.Error) resErrors++;
                else if (issues[i].Severity == UiLayoutIssueSeverity.Warning) resWarnings++;
            }

            perResSummaries.Add(new UiResolutionValidationSummary
            {
                ResolutionName = res.Name,
                Width = res.Width,
                Height = res.Height,
                Dpi = res.Dpi,
                CanvasesEvaluated = canvasRoots.Count,
                ElementsEvaluated = evaluatedElements,
                PrimaryScaleFactor = primaryScale,
                IssueCount = resIssues,
                ErrorCount = resErrors,
                WarningCount = resWarnings,
                Passed = resErrors == 0
            });
        }

        int totalErrors = 0;
        int totalWarnings = 0;
        for (int i = 0; i < issues.Count; i++)
        {
            if (issues[i].Severity == UiLayoutIssueSeverity.Error) totalErrors++;
            else if (issues[i].Severity == UiLayoutIssueSeverity.Warning) totalWarnings++;
        }

        return new UiMultiResolutionValidationReport
        {
            TotalCanvases = canvasRoots.Count,
            TotalUiElements = totalElements,
            TotalTextMeshProComponents = totalTmp,
            ResolutionsEvaluated = effectiveResolutions.Count,
            Passed = totalErrors == 0,
            TotalIssues = issues.Count,
            ErrorCount = totalErrors,
            WarningCount = totalWarnings,
            PerResolutionResults = perResSummaries,
            Issues = issues
        };
    }

    /// <summary>
    /// Extracts Canvas hierarchies from live AssetStudio GameObject roots and runs multi-resolution validation.
    /// </summary>
    public static UiMultiResolutionValidationReport ValidateSceneHierarchy(
        IReadOnlyList<GameObject> rootGameObjects,
        IReadOnlyList<UiViewportResolution>? resolutions = null,
        Func<MonoBehaviour, OrderedDictionary?>? monoBehaviourFieldProvider = null,
        Func<AssetStudio.Object, OrderedDictionary?>? nativeObjectFieldProvider = null,
        Func<SerializedFile, int, long, AssetStudio.Object?>? objectResolver = null)
    {
        var canvasRoots = ExtractCanvasValidationNodes(
            rootGameObjects,
            monoBehaviourFieldProvider,
            nativeObjectFieldProvider,
            objectResolver);

        return ValidateCanvasNodes(canvasRoots, resolutions);
    }

    /// <summary>
    /// Validates Canvas/TMP hierarchies directly from an exported Unity project directory by streaming
    /// .unity and .prefab YAML files and cross-checking asset GUID references against .meta files.
    /// </summary>
    public static UiMultiResolutionValidationReport ValidateUnityProjectDirectory(
        string projectRootDirectory,
        IReadOnlyList<UiViewportResolution>? resolutions = null,
        IReadOnlySet<string>? knownProjectGuids = null)
    {
        if (string.IsNullOrWhiteSpace(projectRootDirectory) || !Directory.Exists(projectRootDirectory))
        {
            return ValidateCanvasNodes(Array.Empty<UiValidationNode>(), resolutions);
        }

        var assetsDir = Path.Combine(projectRootDirectory, "Assets");
        if (!Directory.Exists(assetsDir))
        {
            return ValidateCanvasNodes(Array.Empty<UiValidationNode>(), resolutions);
        }

        var guidSet = knownProjectGuids ?? CollectMetaGuidSet(assetsDir);
        var canvasRoots = new List<UiValidationNode>();

        foreach (var yamlPath in Directory.EnumerateFiles(assetsDir, "*.unity", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(assetsDir, "*.prefab", SearchOption.AllDirectories))
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            var extracted = ParseCanvasNodesFromUnityYaml(yamlPath, guidSet);
            if (extracted.Count > 0)
            {
                canvasRoots.AddRange(extracted);
            }
        }

        return ValidateCanvasNodes(canvasRoots, resolutions);
    }

    /// <summary>
    /// Validates a UI Toolkit .uxml file via strict XML parsing and structural root/element checks.
    /// </summary>
    public static UiToolkitDocumentValidationResult ValidateUxmlFile(string uxmlFilePath)
    {
        var errors = new List<string>();
        int elementCount = 0;

        if (!File.Exists(uxmlFilePath))
        {
            errors.Add($"UXML file not found: '{uxmlFilePath}'.");
            return new UiToolkitDocumentValidationResult
            {
                IsValid = false,
                DocumentKind = "UXML",
                FilePath = uxmlFilePath,
                Errors = errors
            };
        }

        try
        {
            using var stream = new FileStream(uxmlFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var reader = XmlReader.Create(stream, settings);
            var doc = XDocument.Load(reader, LoadOptions.SetLineInfo);
            if (doc.Root == null)
            {
                errors.Add("UXML document has no root element.");
            }
            else
            {
                if (!string.Equals(doc.Root.Name.LocalName, "UXML", StringComparison.Ordinal))
                {
                    errors.Add($"Unexpected UXML root element '<{doc.Root.Name.LocalName}>'; expected '<UXML>'.");
                }
                elementCount = doc.Root.Descendants().Count();
            }
        }
        catch (Exception ex)
        {
            errors.Add($"XML parse error: {ex.Message}");
        }

        return new UiToolkitDocumentValidationResult
        {
            IsValid = errors.Count == 0,
            DocumentKind = "UXML",
            FilePath = uxmlFilePath,
            ElementOrRuleCount = elementCount,
            Errors = errors
        };
    }

    /// <summary>
    /// Validates a UI Toolkit .uss or .tss file for balanced braces/parentheses/quotes, non-empty selectors,
    /// and syntactically valid property declarations (streaming line-by-line / char-by-char).
    /// </summary>
    public static UiToolkitDocumentValidationResult ValidateUssFile(string ussFilePath)
    {
        var errors = new List<string>();
        int ruleCount = 0;

        if (!File.Exists(ussFilePath))
        {
            errors.Add($"USS/TSS file not found: '{ussFilePath}'.");
            return new UiToolkitDocumentValidationResult
            {
                IsValid = false,
                DocumentKind = Path.GetExtension(ussFilePath).TrimStart('.').ToUpperInvariant(),
                FilePath = ussFilePath,
                Errors = errors
            };
        }

        try
        {
            using var reader = new StreamReader(ussFilePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            int braceDepth = 0;
            int parenDepth = 0;
            bool inBlockComment = false;
            bool inString = false;
            char stringQuote = '\0';
            int lineNumber = 0;
            var selectorBuf = new StringBuilder();
            var declarationBuf = new StringBuilder();

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                lineNumber++;
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];

                    if (inBlockComment)
                    {
                        if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                        {
                            inBlockComment = false;
                            i++;
                        }
                        continue;
                    }

                    if (inString)
                    {
                        if (c == '\\' && i + 1 < line.Length)
                        {
                            i++;
                            continue;
                        }
                        if (c == stringQuote)
                        {
                            inString = false;
                        }
                        if (braceDepth == 0) selectorBuf.Append(c);
                        else declarationBuf.Append(c);
                        continue;
                    }

                    if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i++;
                        continue;
                    }

                    if (c == '"' || c == '\'')
                    {
                        inString = true;
                        stringQuote = c;
                        if (braceDepth == 0) selectorBuf.Append(c);
                        else declarationBuf.Append(c);
                        continue;
                    }

                    if (c == '(')
                    {
                        parenDepth++;
                    }
                    else if (c == ')')
                    {
                        parenDepth--;
                        if (parenDepth < 0)
                        {
                            errors.Add($"Line {lineNumber}: unexpected closing ')'.");
                            parenDepth = 0;
                        }
                    }

                    if (c == '{')
                    {
                        if (braceDepth == 0)
                        {
                            var sel = selectorBuf.ToString().Trim();
                            if (string.IsNullOrEmpty(sel))
                            {
                                errors.Add($"Line {lineNumber}: rule block opened with an empty selector.");
                            }
                            selectorBuf.Clear();
                            declarationBuf.Clear();
                        }
                        braceDepth++;
                        continue;
                    }

                    if (c == '}')
                    {
                        braceDepth--;
                        if (braceDepth < 0)
                        {
                            errors.Add($"Line {lineNumber}: unexpected closing '}}'.");
                            braceDepth = 0;
                        }
                        else if (braceDepth == 0)
                        {
                            ValidateUssDeclarationTail(declarationBuf, lineNumber, errors);
                            declarationBuf.Clear();
                            ruleCount++;
                        }
                        continue;
                    }

                    if (braceDepth == 0)
                    {
                        if (c == ';')
                        {
                            // @import or at-rule statement
                            var stmt = selectorBuf.ToString().Trim();
                            if (stmt.Length > 0 && !stmt.StartsWith("@", StringComparison.Ordinal))
                            {
                                errors.Add($"Line {lineNumber}: unexpected top-level statement '{stmt}' outside a rule block.");
                            }
                            selectorBuf.Clear();
                        }
                        else
                        {
                            selectorBuf.Append(c);
                        }
                    }
                    else
                    {
                        if (c == ';' && parenDepth == 0)
                        {
                            ValidateUssDeclaration(declarationBuf.ToString(), lineNumber, errors);
                            declarationBuf.Clear();
                        }
                        else
                        {
                            declarationBuf.Append(c);
                        }
                    }
                }

                if (inString)
                {
                    errors.Add($"Line {lineNumber}: unterminated string literal.");
                    inString = false;
                }
            }

            if (inBlockComment)
            {
                errors.Add("Unterminated block comment '/* ... */'.");
            }
            if (braceDepth != 0)
            {
                errors.Add($"Unbalanced braces: {braceDepth} unclosed '{{'.");
            }
            if (parenDepth != 0)
            {
                errors.Add($"Unbalanced parentheses: {parenDepth} unclosed '('.");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"USS read error: {ex.Message}");
        }

        return new UiToolkitDocumentValidationResult
        {
            IsValid = errors.Count == 0,
            DocumentKind = string.Equals(Path.GetExtension(ussFilePath), ".tss", StringComparison.OrdinalIgnoreCase) ? "TSS" : "USS",
            FilePath = ussFilePath,
            ElementOrRuleCount = ruleCount,
            Errors = errors
        };
    }

    private static void ValidateUssDeclarationTail(StringBuilder buf, int lineNumber, List<string> errors)
    {
        var remaining = buf.ToString().Trim();
        if (!string.IsNullOrEmpty(remaining))
        {
            ValidateUssDeclaration(remaining, lineNumber, errors);
        }
    }

    private static void ValidateUssDeclaration(string rawDecl, int lineNumber, List<string> errors)
    {
        var trimmed = rawDecl.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        int colonIdx = trimmed.IndexOf(':');
        if (colonIdx <= 0)
        {
            errors.Add($"Line {lineNumber}: invalid USS property declaration '{trimmed}' (missing ':').");
            return;
        }

        var propName = trimmed[..colonIdx].Trim();
        var propVal = trimmed[(colonIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(propName))
        {
            errors.Add($"Line {lineNumber}: empty USS property name.");
        }
        if (string.IsNullOrEmpty(propVal))
        {
            errors.Add($"Line {lineNumber}: empty USS value for property '{propName}'.");
        }
    }

    // =========================================================================
    // Recursive Layout & Integrity Evaluator
    // =========================================================================

    private static void CountHierarchyMetrics(UiValidationNode? node, ref int totalElements, ref int totalTmp)
    {
        if (node == null) return;
        totalElements++;
        if (node.HasTextMeshPro) totalTmp++;
        for (int i = 0; i < node.Children.Count; i++)
        {
            CountHierarchyMetrics(node.Children[i], ref totalElements, ref totalTmp);
        }
    }

    private static bool IsNodeRectFinite(UiValidationNode node)
    {
        return float.IsFinite(node.AnchorMin.X) && float.IsFinite(node.AnchorMin.Y)
            && float.IsFinite(node.AnchorMax.X) && float.IsFinite(node.AnchorMax.Y)
            && float.IsFinite(node.AnchoredPosition.X) && float.IsFinite(node.AnchoredPosition.Y)
            && float.IsFinite(node.SizeDelta.X) && float.IsFinite(node.SizeDelta.Y)
            && float.IsFinite(node.Pivot.X) && float.IsFinite(node.Pivot.Y)
            && float.IsFinite(node.LocalScale.X) && float.IsFinite(node.LocalScale.Y);
    }

    private static UiRect ComputeRectInCanvasSpace(UiValidationNode node, UiRect parentRect)
    {
        float anchorMinX = parentRect.X + parentRect.Width * node.AnchorMin.X;
        float anchorMaxX = parentRect.X + parentRect.Width * node.AnchorMax.X;
        float anchorMinY = parentRect.Y + parentRect.Height * node.AnchorMin.Y;
        float anchorMaxY = parentRect.Y + parentRect.Height * node.AnchorMax.Y;

        float width = (anchorMaxX - anchorMinX) + node.SizeDelta.X;
        float height = (anchorMaxY - anchorMinY) + node.SizeDelta.Y;

        if (node.AspectRatioFitter != null && node.AspectRatioFitter.AspectRatio > 0.0001f && float.IsFinite(node.AspectRatioFitter.AspectRatio))
        {
            float ar = node.AspectRatioFitter.AspectRatio;
            switch (node.AspectRatioFitter.AspectMode)
            {
                case UiAspectRatioMode.WidthControlsHeight:
                    height = width / ar;
                    break;
                case UiAspectRatioMode.HeightControlsWidth:
                    width = height * ar;
                    break;
                case UiAspectRatioMode.FitInParent:
                    if (parentRect.Width > 0f && parentRect.Height > 0f)
                    {
                        float parentAr = parentRect.Width / parentRect.Height;
                        if (parentAr > ar)
                        {
                            height = parentRect.Height;
                            width = height * ar;
                        }
                        else
                        {
                            width = parentRect.Width;
                            height = width / ar;
                        }
                    }
                    break;
                case UiAspectRatioMode.EnvelopeParent:
                    if (parentRect.Width > 0f && parentRect.Height > 0f)
                    {
                        float parentAr = parentRect.Width / parentRect.Height;
                        if (parentAr < ar)
                        {
                            height = parentRect.Height;
                            width = height * ar;
                        }
                        else
                        {
                            width = parentRect.Width;
                            height = width / ar;
                        }
                    }
                    break;
            }
        }

        float anchorRefX = anchorMinX + (anchorMaxX - anchorMinX) * node.Pivot.X;
        float anchorRefY = anchorMinY + (anchorMaxY - anchorMinY) * node.Pivot.Y;

        float pivotX = anchorRefX + node.AnchoredPosition.X;
        float pivotY = anchorRefY + node.AnchoredPosition.Y;

        float scaledW = width * MathF.Abs(node.LocalScale.X);
        float scaledH = height * MathF.Abs(node.LocalScale.Y);

        float left = pivotX - scaledW * node.Pivot.X;
        float bottom = pivotY - scaledH * node.Pivot.Y;
        return new UiRect(left, bottom, scaledW, scaledH);
    }

    private static UiRect[]? ComputeLayoutGroupChildRects(UiValidationNode parent, UiRect parentRect)
    {
        var lg = parent.LayoutGroup;
        if (lg == null || lg.Kind == UiLayoutGroupKind.None || parent.Children.Count == 0)
        {
            return null;
        }

        int activeCount = 0;
        for (int i = 0; i < parent.Children.Count; i++)
        {
            if (parent.Children[i].IsActive) activeCount++;
        }
        if (activeCount == 0)
        {
            return null;
        }

        var rects = new UiRect[parent.Children.Count];
        float innerLeft = parentRect.X + lg.PaddingLeft;
        float innerTop = parentRect.Y + parentRect.Height - lg.PaddingTop;
        float innerWidth = MathF.Max(0f, parentRect.Width - lg.PaddingLeft - lg.PaddingRight);
        float innerHeight = MathF.Max(0f, parentRect.Height - lg.PaddingTop - lg.PaddingBottom);

        if (lg.Kind == UiLayoutGroupKind.Horizontal)
        {
            float totalSpacing = lg.SpacingX * Math.Max(0, activeCount - 1);
            float availW = MathF.Max(0f, innerWidth - totalSpacing);
            float cursorX = innerLeft;
            for (int i = 0; i < parent.Children.Count; i++)
            {
                var child = parent.Children[i];
                if (!child.IsActive) continue;
                float childW = (lg.ChildControlWidth || lg.ChildForceExpandWidth) && activeCount > 0
                    ? availW / activeCount
                    : MathF.Max(0f, child.SizeDelta.X * MathF.Abs(child.LocalScale.X));
                float childH = (lg.ChildControlHeight || lg.ChildForceExpandHeight)
                    ? innerHeight
                    : MathF.Max(0f, child.SizeDelta.Y * MathF.Abs(child.LocalScale.Y));
                rects[i] = new UiRect(cursorX, innerTop - childH, childW, childH);
                cursorX += childW + lg.SpacingX;
            }
            return rects;
        }

        if (lg.Kind == UiLayoutGroupKind.Vertical)
        {
            float totalSpacing = lg.SpacingY * Math.Max(0, activeCount - 1);
            float availH = MathF.Max(0f, innerHeight - totalSpacing);
            float cursorTop = innerTop;
            for (int i = 0; i < parent.Children.Count; i++)
            {
                var child = parent.Children[i];
                if (!child.IsActive) continue;
                float childW = (lg.ChildControlWidth || lg.ChildForceExpandWidth)
                    ? innerWidth
                    : MathF.Max(0f, child.SizeDelta.X * MathF.Abs(child.LocalScale.X));
                float childH = (lg.ChildControlHeight || lg.ChildForceExpandHeight) && activeCount > 0
                    ? availH / activeCount
                    : MathF.Max(0f, child.SizeDelta.Y * MathF.Abs(child.LocalScale.Y));
                rects[i] = new UiRect(innerLeft, cursorTop - childH, childW, childH);
                cursorTop -= childH + lg.SpacingY;
            }
            return rects;
        }

        // GridLayoutGroup
        float cellW = lg.CellSizeX > 0f ? lg.CellSizeX : 100f;
        float cellH = lg.CellSizeY > 0f ? lg.CellSizeY : 100f;
        int cols = lg.GridConstraint == 1 && lg.GridConstraintCount > 0
            ? lg.GridConstraintCount
            : Math.Max(1, (int)MathF.Floor((innerWidth + lg.SpacingX) / MathF.Max(1f, cellW + lg.SpacingX)));

        int activeIdx = 0;
        for (int i = 0; i < parent.Children.Count; i++)
        {
            var child = parent.Children[i];
            if (!child.IsActive) continue;
            int col = activeIdx % cols;
            int row = activeIdx / cols;
            float x = innerLeft + col * (cellW + lg.SpacingX);
            float bottom = innerTop - (row + 1) * cellH - row * lg.SpacingY;
            rects[i] = new UiRect(x, bottom, cellW, cellH);
            activeIdx++;
        }

        return rects;
    }

    private static bool IsSevereOverflow(UiRect rect, float canvasW, float canvasH)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return false;
        }

        float overflowLeft = MathF.Max(0f, -rect.X);
        float overflowRight = MathF.Max(0f, (rect.X + rect.Width) - canvasW);
        float overflowBottom = MathF.Max(0f, -rect.Y);
        float overflowTop = MathF.Max(0f, (rect.Y + rect.Height) - canvasH);

        float maxHorizOverflow = MathF.Max(overflowLeft, overflowRight);
        float maxVertOverflow = MathF.Max(overflowBottom, overflowTop);

        bool horizSevere = maxHorizOverflow > OverflowPixelEpsilon
            && (maxHorizOverflow > rect.Width * OverflowMarginToleranceFraction || rect.X + rect.Width <= 0f || rect.X >= canvasW);
        bool vertSevere = maxVertOverflow > OverflowPixelEpsilon
            && (maxVertOverflow > rect.Height * OverflowMarginToleranceFraction || rect.Y + rect.Height <= 0f || rect.Y >= canvasH);

        return horizSevere || vertSevere;
    }

    private static void EvaluateCanvasForBaseline(
        UiValidationNode parent,
        UiRect parentRect,
        float canvasW,
        float canvasH,
        bool clippedByMask,
        Dictionary<string, bool> fitsAtReferenceByPath)
    {
        bool nextClipped = clippedByMask || parent.HasMaskOrRectMask2D;
        var layoutRects = ComputeLayoutGroupChildRects(parent, parentRect);

        for (int i = 0; i < parent.Children.Count; i++)
        {
            var child = parent.Children[i];
            if (!child.IsActive || !IsNodeRectFinite(child))
            {
                continue;
            }

            UiRect rect = layoutRects != null ? layoutRects[i] : ComputeRectInCanvasSpace(child, parentRect);
            if (!nextClipped)
            {
                fitsAtReferenceByPath[GetNodeKey(child)] = !IsSevereOverflow(rect, canvasW, canvasH);
            }

            EvaluateCanvasForBaseline(child, rect, canvasW, canvasH, nextClipped, fitsAtReferenceByPath);
        }
    }

    private static void EvaluateChildrenRecursive(
        UiValidationNode parent,
        UiRect parentRect,
        string canvasName,
        UiViewportResolution res,
        float canvasW,
        float canvasH,
        float scaleFactor,
        bool clippedByMask,
        bool aspectDiverges,
        Dictionary<string, bool> fitsAtReferenceByPath,
        List<UiLayoutValidationIssue> issues,
        HashSet<(UiLayoutIssueKind Kind, string Path)> reportedStaticIssues,
        ref int evaluatedElements)
    {
        var layoutRects = ComputeLayoutGroupChildRects(parent, parentRect);
        bool nextClipped = clippedByMask || parent.HasMaskOrRectMask2D;

        for (int i = 0; i < parent.Children.Count; i++)
        {
            var child = parent.Children[i];
            if (!child.IsActive)
            {
                continue;
            }

            evaluatedElements++;
            string nodePath = GetNodeKey(child);

            if (!IsNodeRectFinite(child))
            {
                if (reportedStaticIssues.Add((UiLayoutIssueKind.NaNOrInfiniteRect, nodePath)))
                {
                    issues.Add(new UiLayoutValidationIssue
                    {
                        Kind = UiLayoutIssueKind.NaNOrInfiniteRect,
                        Severity = UiLayoutIssueSeverity.Error,
                        ResolutionName = res.Name,
                        CanvasName = canvasName,
                        ElementName = child.Name,
                        ElementPath = nodePath,
                        Message = $"RectTransform '{child.Name}' contains NaN or Infinite layout values.",
                        ViewportWidth = res.Width,
                        ViewportHeight = res.Height
                    });
                }
                continue;
            }

            UiRect rect = layoutRects != null ? layoutRects[i] : ComputeRectInCanvasSpace(child, parentRect);
            UiRect screenRect = new(
                rect.X * scaleFactor,
                (canvasH - (rect.Y + rect.Height)) * scaleFactor,
                rect.Width * scaleFactor,
                rect.Height * scaleFactor);

            CheckStaticNodeIntegrity(child, canvasName, res, screenRect, scaleFactor, issues, reportedStaticIssues);

            if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) || !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height))
            {
                issues.Add(new UiLayoutValidationIssue
                {
                    Kind = UiLayoutIssueKind.NaNOrInfiniteRect,
                    Severity = UiLayoutIssueSeverity.Error,
                    ResolutionName = res.Name,
                    CanvasName = canvasName,
                    ElementName = child.Name,
                    ElementPath = nodePath,
                    Message = $"Computed RectTransform bounds for '{child.Name}' are non-finite at {res.Width}x{res.Height}.",
                    ViewportWidth = res.Width,
                    ViewportHeight = res.Height
                });
                continue;
            }

            bool isVisibleLeafOrGraphic = child.HasGraphic || child.HasTextMeshPro || child.HasLegacyText || child.Children.Count == 0;
            if (isVisibleLeafOrGraphic && (rect.Width <= 0f || rect.Height <= 0f))
            {
                issues.Add(new UiLayoutValidationIssue
                {
                    Kind = UiLayoutIssueKind.ZeroOrNegativeArea,
                    Severity = UiLayoutIssueSeverity.Error,
                    ResolutionName = res.Name,
                    CanvasName = canvasName,
                    ElementName = child.Name,
                    ElementPath = nodePath,
                    Message = $"UI element '{child.Name}' collapses to non-positive dimensions ({rect.Width:0.##} x {rect.Height:0.##}) at {res.Name} ({res.Width}x{res.Height}).",
                    RectX = screenRect.X,
                    RectY = screenRect.Y,
                    RectWidth = screenRect.Width,
                    RectHeight = screenRect.Height,
                    ViewportWidth = res.Width,
                    ViewportHeight = res.Height
                });
            }

            if (!nextClipped && IsSevereOverflow(rect, canvasW, canvasH))
            {
                bool fitAtReference = fitsAtReferenceByPath.TryGetValue(nodePath, out bool fitRef) && fitRef;
                bool isAspectClipping = aspectDiverges && (fitAtReference || child.AspectRatioFitter != null);
                var kind = isAspectClipping ? UiLayoutIssueKind.AspectRatioClipping : UiLayoutIssueKind.SevereViewportOverflow;
                var severity = isAspectClipping ? UiLayoutIssueSeverity.Warning : UiLayoutIssueSeverity.Error;

                issues.Add(new UiLayoutValidationIssue
                {
                    Kind = kind,
                    Severity = severity,
                    ResolutionName = res.Name,
                    CanvasName = canvasName,
                    ElementName = child.Name,
                    ElementPath = nodePath,
                    Message = isAspectClipping
                        ? $"UI element '{child.Name}' clips outside viewport under aspect ratio {res.Name} ({res.Width}x{res.Height}): screen rect ({screenRect.X:0.#}, {screenRect.Y:0.#}, {screenRect.Width:0.#}x{screenRect.Height:0.#})."
                        : $"UI element '{child.Name}' severely overflows viewport at {res.Name} ({res.Width}x{res.Height}): screen rect ({screenRect.X:0.#}, {screenRect.Y:0.#}, {screenRect.Width:0.#}x{screenRect.Height:0.#}).",
                    RectX = screenRect.X,
                    RectY = screenRect.Y,
                    RectWidth = screenRect.Width,
                    RectHeight = screenRect.Height,
                    ViewportWidth = res.Width,
                    ViewportHeight = res.Height
                });
            }

            EvaluateChildrenRecursive(
                child,
                rect,
                canvasName,
                res,
                canvasW,
                canvasH,
                scaleFactor,
                nextClipped,
                aspectDiverges,
                fitsAtReferenceByPath,
                issues,
                reportedStaticIssues,
                ref evaluatedElements);
        }
    }

    private static void EvaluateStaticOnlyRecursive(
        UiValidationNode node,
        string canvasName,
        UiViewportResolution res,
        List<UiLayoutValidationIssue> issues,
        HashSet<(UiLayoutIssueKind Kind, string Path)> reportedStaticIssues,
        ref int evaluatedElements)
    {
        if (!node.IsActive) return;
        evaluatedElements++;
        CheckStaticNodeIntegrity(node, canvasName, res, default, 1f, issues, reportedStaticIssues);
        for (int i = 0; i < node.Children.Count; i++)
        {
            EvaluateStaticOnlyRecursive(node.Children[i], canvasName, res, issues, reportedStaticIssues, ref evaluatedElements);
        }
    }

    private static void CheckStaticNodeIntegrity(
        UiValidationNode node,
        string canvasName,
        UiViewportResolution res,
        UiRect screenRect,
        float scaleFactor,
        List<UiLayoutValidationIssue> issues,
        HashSet<(UiLayoutIssueKind Kind, string Path)> reportedStaticIssues)
    {
        _ = scaleFactor;
        string nodePath = GetNodeKey(node);

        if (!IsNodeRectFinite(node))
        {
            if (reportedStaticIssues.Add((UiLayoutIssueKind.NaNOrInfiniteRect, nodePath)))
            {
                issues.Add(new UiLayoutValidationIssue
                {
                    Kind = UiLayoutIssueKind.NaNOrInfiniteRect,
                    Severity = UiLayoutIssueSeverity.Error,
                    ResolutionName = res.Name,
                    CanvasName = canvasName,
                    ElementName = node.Name,
                    ElementPath = nodePath,
                    Message = $"RectTransform '{node.Name}' contains NaN or Infinite values.",
                    ViewportWidth = res.Width,
                    ViewportHeight = res.Height
                });
            }
        }
        else if (node.AnchorMin.X > node.AnchorMax.X + 1e-5f
            || node.AnchorMin.Y > node.AnchorMax.Y + 1e-5f
            || node.AnchorMin.X < -0.001f || node.AnchorMax.X > 1.001f
            || node.AnchorMin.Y < -0.001f || node.AnchorMax.Y > 1.001f)
        {
            if (reportedStaticIssues.Add((UiLayoutIssueKind.InvalidAnchorRange, nodePath)))
            {
                issues.Add(new UiLayoutValidationIssue
                {
                    Kind = UiLayoutIssueKind.InvalidAnchorRange,
                    Severity = UiLayoutIssueSeverity.Error,
                    ResolutionName = res.Name,
                    CanvasName = canvasName,
                    ElementName = node.Name,
                    ElementPath = nodePath,
                    Message = $"RectTransform '{node.Name}' has invalid anchor range min=({node.AnchorMin.X:0.###},{node.AnchorMin.Y:0.###}), max=({node.AnchorMax.X:0.###},{node.AnchorMax.Y:0.###}).",
                    RectX = screenRect.X,
                    RectY = screenRect.Y,
                    RectWidth = screenRect.Width,
                    RectHeight = screenRect.Height,
                    ViewportWidth = res.Width,
                    ViewportHeight = res.Height
                });
            }
        }

        if (node.MissingFontOrAtlasReference
            && reportedStaticIssues.Add((UiLayoutIssueKind.MissingFontOrAtlasReference, nodePath)))
        {
            issues.Add(new UiLayoutValidationIssue
            {
                Kind = UiLayoutIssueKind.MissingFontOrAtlasReference,
                Severity = UiLayoutIssueSeverity.Error,
                ResolutionName = res.Name,
                CanvasName = canvasName,
                ElementName = node.Name,
                ElementPath = nodePath,
                Message = string.IsNullOrWhiteSpace(node.MissingReferenceDetail)
                    ? $"Text component on '{node.Name}' has a missing Font/TMP_FontAsset or atlas reference."
                    : node.MissingReferenceDetail!,
                RectX = screenRect.X,
                RectY = screenRect.Y,
                RectWidth = screenRect.Width,
                RectHeight = screenRect.Height,
                ViewportWidth = res.Width,
                ViewportHeight = res.Height
            });
        }

        if (node.MissingSpriteReference
            && reportedStaticIssues.Add((UiLayoutIssueKind.MissingSpriteReference, nodePath)))
        {
            issues.Add(new UiLayoutValidationIssue
            {
                Kind = UiLayoutIssueKind.MissingSpriteReference,
                Severity = UiLayoutIssueSeverity.Warning,
                ResolutionName = res.Name,
                CanvasName = canvasName,
                ElementName = node.Name,
                ElementPath = nodePath,
                Message = string.IsNullOrWhiteSpace(node.MissingReferenceDetail)
                    ? $"UI Graphic on '{node.Name}' references a missing Sprite/Texture asset."
                    : node.MissingReferenceDetail!,
                RectX = screenRect.X,
                RectY = screenRect.Y,
                RectWidth = screenRect.Width,
                RectHeight = screenRect.Height,
                ViewportWidth = res.Width,
                ViewportHeight = res.Height
            });
        }
    }

    private static string GetNodeKey(UiValidationNode node)
        => string.IsNullOrWhiteSpace(node.HierarchyPath) ? node.Name : node.HierarchyPath;

    // =========================================================================
    // Live Scene Graph Extractor
    // =========================================================================

    private static List<UiValidationNode> ExtractCanvasValidationNodes(
        IReadOnlyList<GameObject> rootGameObjects,
        Func<MonoBehaviour, OrderedDictionary?>? mbFieldProvider,
        Func<AssetStudio.Object, OrderedDictionary?>? nativeFieldProvider,
        Func<SerializedFile, int, long, AssetStudio.Object?>? objectResolver)
    {
        var canvasRoots = new List<UiValidationNode>();
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(GameObject Go, string ParentPath, UiValidationNode? ParentUiNode)>();

        for (int i = rootGameObjects.Count - 1; i >= 0; i--)
        {
            if (rootGameObjects[i] != null)
            {
                stack.Push((rootGameObjects[i], string.Empty, null));
            }
        }

        while (stack.Count > 0)
        {
            var (go, parentPath, parentUiNode) = stack.Pop();
            if (go == null || !visited.Add(go))
            {
                continue;
            }

            string goName = string.IsNullOrWhiteSpace(go.m_Name) ? $"GameObject_{go.m_PathID}" : go.m_Name;
            string path = string.IsNullOrEmpty(parentPath) ? goName : $"{parentPath}/{goName}";

            bool hasCanvas = false;
            UiCanvasRenderMode renderMode = UiCanvasRenderMode.ScreenSpaceOverlay;
            UiCanvasScalerConfig? scaler = null;
            UiLayoutGroupConfig? layoutGroup = null;
            UiAspectRatioFitterConfig? aspectFitter = null;
            bool hasCsf = false;
            bool hasMask = false;
            bool hasGraphic = false;
            bool hasTmp = false;
            bool hasLegacyText = false;
            bool missingFont = false;
            bool missingSprite = false;
            string? missingDetail = null;

            Transform? tr = go.m_Transform;
            RectTransform? rt = tr as RectTransform;

            if (go.m_Components != null)
            {
                for (int c = 0; c < go.m_Components.Length; c++)
                {
                    var compPtr = go.m_Components[c];
                    if (compPtr == null || compPtr.IsNull) continue;
                    AssetStudio.Object? comp = ResolveObject(go.assetsFile, compPtr.m_FileID, compPtr.m_PathID, objectResolver);
                    if (comp == null && compPtr.TryGet<AssetStudio.Object>(out var directComp)) comp = directComp;
                    if (comp == null) continue;

                    if (comp is RectTransform rtr)
                    {
                        rt = rtr;
                        tr = rtr;
                    }
                    else if (comp is Transform ptr && tr == null)
                    {
                        tr = ptr;
                    }
                    else if (comp.type == ClassIDType.Canvas)
                    {
                        hasCanvas = true;
                        var fields = ReadObjectFields(comp, null, nativeFieldProvider);
                        if (fields != null)
                        {
                            int rm = ReadInt(fields, "m_RenderMode", 0);
                            renderMode = rm switch
                            {
                                1 => UiCanvasRenderMode.ScreenSpaceCamera,
                                2 => UiCanvasRenderMode.WorldSpace,
                                _ => UiCanvasRenderMode.ScreenSpaceOverlay
                            };
                        }
                    }
                    else if (comp is MonoBehaviour mb)
                    {
                        MonoScript? ms = null;
                        if (mb.m_Script != null && !mb.m_Script.IsNull)
                        {
                            ms = ResolveObject(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, objectResolver) as MonoScript;
                            if (ms == null) mb.m_Script.TryGet(out ms);
                        }

                        string cls = ms?.m_ClassName ?? string.Empty;
                        var fields = ReadObjectFields(mb, mbFieldProvider, nativeFieldProvider);

                        if (string.Equals(cls, "CanvasScaler", StringComparison.OrdinalIgnoreCase))
                        {
                            scaler = ReadCanvasScalerConfig(fields);
                        }
                        else if (string.Equals(cls, "HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase))
                        {
                            layoutGroup = ReadLayoutGroupConfig(UiLayoutGroupKind.Horizontal, fields);
                        }
                        else if (string.Equals(cls, "VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase))
                        {
                            layoutGroup = ReadLayoutGroupConfig(UiLayoutGroupKind.Vertical, fields);
                        }
                        else if (string.Equals(cls, "GridLayoutGroup", StringComparison.OrdinalIgnoreCase))
                        {
                            layoutGroup = ReadLayoutGroupConfig(UiLayoutGroupKind.Grid, fields);
                        }
                        else if (string.Equals(cls, "ContentSizeFitter", StringComparison.OrdinalIgnoreCase))
                        {
                            hasCsf = true;
                        }
                        else if (string.Equals(cls, "AspectRatioFitter", StringComparison.OrdinalIgnoreCase))
                        {
                            aspectFitter = ReadAspectRatioFitterConfig(fields);
                        }
                        else if (string.Equals(cls, "Mask", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cls, "RectMask2D", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cls, "ScrollRect", StringComparison.OrdinalIgnoreCase))
                        {
                            hasMask = true;
                        }
                        else if (string.Equals(cls, "TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cls, "TextMeshPro", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(cls, "TMP_SubMeshUI", StringComparison.OrdinalIgnoreCase))
                        {
                            hasTmp = true;
                            hasGraphic = true;
                            CheckTmpFontReference(mb, fields, objectResolver, mbFieldProvider, nativeFieldProvider, ref missingFont, ref missingDetail);
                        }
                        else if (string.Equals(cls, "Text", StringComparison.OrdinalIgnoreCase))
                        {
                            hasLegacyText = true;
                            hasGraphic = true;
                            if (fields != null && fields["m_FontData"] is IDictionary fd && fd["m_Font"] is IDictionary fontPtr)
                            {
                                if (TryReadPPtr(fontPtr, out int ffId, out long fpId) && fpId != 0)
                                {
                                    var resolvedFont = ResolveObject(mb.assetsFile, ffId, fpId, objectResolver);
                                    if (resolvedFont == null)
                                    {
                                        missingFont = true;
                                        missingDetail = $"Legacy Text on '{goName}' references unresolved Font (fileID={ffId}, pathID={fpId}).";
                                    }
                                }
                            }
                        }
                        else if (string.Equals(cls, "Image", StringComparison.OrdinalIgnoreCase))
                        {
                            hasGraphic = true;
                            if (fields != null && fields["m_Sprite"] is IDictionary spritePtr
                                && TryReadPPtr(spritePtr, out int sfId, out long spId) && spId != 0)
                            {
                                var resolvedSprite = ResolveObject(mb.assetsFile, sfId, spId, objectResolver);
                                if (resolvedSprite == null)
                                {
                                    missingSprite = true;
                                    missingDetail = $"Image on '{goName}' references unresolved Sprite (fileID={sfId}, pathID={spId}).";
                                }
                            }
                        }
                        else if (string.Equals(cls, "RawImage", StringComparison.OrdinalIgnoreCase))
                        {
                            hasGraphic = true;
                            if (fields != null && fields["m_Texture"] is IDictionary texPtr
                                && TryReadPPtr(texPtr, out int tfId, out long tpId) && tpId != 0)
                            {
                                var resolvedTex = ResolveObject(mb.assetsFile, tfId, tpId, objectResolver);
                                if (resolvedTex == null)
                                {
                                    missingSprite = true;
                                    missingDetail = $"RawImage on '{goName}' references unresolved Texture (fileID={tfId}, pathID={tpId}).";
                                }
                            }
                        }
                    }
                }
            }

            UiValidationNode? currentUiNode = null;
            if (hasCanvas || parentUiNode != null)
            {
                currentUiNode = new UiValidationNode
                {
                    Name = goName,
                    HierarchyPath = path,
                    IsActive = go.m_IsActive,
                    HasCanvas = hasCanvas,
                    RenderMode = renderMode,
                    CanvasScaler = scaler,
                    AnchorMin = rt?.m_AnchorMin ?? new Vector2(0.5f, 0.5f),
                    AnchorMax = rt?.m_AnchorMax ?? new Vector2(0.5f, 0.5f),
                    AnchoredPosition = rt?.m_AnchoredPosition ?? Vector2.Zero,
                    SizeDelta = rt?.m_SizeDelta ?? (tr != null ? Vector2.Zero : new Vector2(100f, 100f)),
                    Pivot = rt?.m_Pivot ?? new Vector2(0.5f, 0.5f),
                    LocalScale = tr != null ? new Vector2(tr.m_LocalScale.X, tr.m_LocalScale.Y) : new Vector2(1f, 1f),
                    LayoutGroup = layoutGroup,
                    AspectRatioFitter = aspectFitter,
                    HasContentSizeFitter = hasCsf,
                    HasMaskOrRectMask2D = hasMask,
                    HasGraphic = hasGraphic,
                    HasTextMeshPro = hasTmp,
                    HasLegacyText = hasLegacyText,
                    MissingFontOrAtlasReference = missingFont,
                    MissingSpriteReference = missingSprite,
                    MissingReferenceDetail = missingDetail
                };

                if (hasCanvas && parentUiNode == null)
                {
                    canvasRoots.Add(currentUiNode);
                }
                else if (parentUiNode != null)
                {
                    parentUiNode.Children.Add(currentUiNode);
                }
            }

            if (tr?.m_Children != null)
            {
                for (int i = tr.m_Children.Length - 1; i >= 0; i--)
                {
                    var childPtr = tr.m_Children[i];
                    if (childPtr == null || childPtr.IsNull) continue;
                    var childTr = ResolveObject(tr.assetsFile, childPtr.m_FileID, childPtr.m_PathID, objectResolver) as Transform;
                    if (childTr == null) childPtr.TryGet(out childTr);
                    if (childTr?.m_GameObject == null || childTr.m_GameObject.IsNull) continue;
                    var childGo = ResolveObject(childTr.assetsFile, childTr.m_GameObject.m_FileID, childTr.m_GameObject.m_PathID, objectResolver) as GameObject;
                    if (childGo == null) childTr.m_GameObject.TryGet(out childGo);
                    if (childGo != null)
                    {
                        stack.Push((childGo, path, currentUiNode));
                    }
                }
            }
        }

        return canvasRoots;
    }

    private static void CheckTmpFontReference(
        MonoBehaviour tmpMb,
        OrderedDictionary? fields,
        Func<SerializedFile, int, long, AssetStudio.Object?>? objectResolver,
        Func<MonoBehaviour, OrderedDictionary?>? mbFieldProvider,
        Func<AssetStudio.Object, OrderedDictionary?>? nativeFieldProvider,
        ref bool missingFont,
        ref string? missingDetail)
    {
        if (fields == null) return;
        if (fields["m_fontAsset"] is IDictionary fontPtr && TryReadPPtr(fontPtr, out int fId, out long pId))
        {
            if (pId == 0)
            {
                missingFont = true;
                missingDetail = $"TextMeshPro component '{tmpMb.m_Name}' has a null m_fontAsset reference.";
                return;
            }

            var resolved = ResolveObject(tmpMb.assetsFile, fId, pId, objectResolver);
            if (resolved == null)
            {
                missingFont = true;
                missingDetail = $"TextMeshPro component '{tmpMb.m_Name}' references unresolved TMP_FontAsset (fileID={fId}, pathID={pId}).";
                return;
            }

            // Verify atlas texture inside TMP_FontAsset when present.
            var fontFields = ReadObjectFields(resolved, mbFieldProvider, nativeFieldProvider);
            if (fontFields != null)
            {
                if (fontFields["atlas"] is IDictionary atlasPtr && TryReadPPtr(atlasPtr, out int afId, out long apId) && apId != 0)
                {
                    if (ResolveObject(resolved.assetsFile, afId, apId, objectResolver) == null)
                    {
                        missingFont = true;
                        missingDetail = $"TMP_FontAsset references unresolved atlas Texture2D (fileID={afId}, pathID={apId}).";
                    }
                }
                else if (fontFields["m_AtlasTextures"] is IEnumerable atlasList)
                {
                    int checkedCount = 0;
                    int resolvedCount = 0;
                    foreach (var item in atlasList)
                    {
                        if (item is IDictionary ad && TryReadPPtr(ad, out int alfId, out long alpId) && alpId != 0)
                        {
                            checkedCount++;
                            if (ResolveObject(resolved.assetsFile, alfId, alpId, objectResolver) != null)
                            {
                                resolvedCount++;
                            }
                        }
                    }
                    if (checkedCount > 0 && resolvedCount == 0)
                    {
                        missingFont = true;
                        missingDetail = "TMP_FontAsset m_AtlasTextures references could not be resolved.";
                    }
                }
            }
        }
    }

    private static UiCanvasScalerConfig ReadCanvasScalerConfig(OrderedDictionary? fields)
    {
        var cfg = new UiCanvasScalerConfig();
        if (fields == null) return cfg;

        cfg.ScaleMode = ReadInt(fields, "m_UiScaleMode", 0) switch
        {
            1 => UiScaleMode.ScaleWithScreenSize,
            2 => UiScaleMode.ConstantPhysicalSize,
            _ => UiScaleMode.ConstantPixelSize
        };
        cfg.ScaleFactor = ReadFloat(fields, "m_ScaleFactor", 1f);
        var refRes = ReadVector2(fields, "m_ReferenceResolution", new Vector2(800f, 600f));
        cfg.ReferenceResolutionX = refRes.X;
        cfg.ReferenceResolutionY = refRes.Y;
        cfg.ScreenMatchMode = ReadInt(fields, "m_ScreenMatchMode", 0) switch
        {
            1 => UiScreenMatchMode.Expand,
            2 => UiScreenMatchMode.Shrink,
            _ => UiScreenMatchMode.MatchWidthOrHeight
        };
        cfg.MatchWidthOrHeight = ReadFloat(fields, "m_MatchWidthOrHeight", 0f);
        cfg.PhysicalUnit = ReadInt(fields, "m_PhysicalUnit", 3) switch
        {
            0 => UiPhysicalUnit.Centimeters,
            1 => UiPhysicalUnit.Millimeters,
            2 => UiPhysicalUnit.Inches,
            4 => UiPhysicalUnit.Picas,
            _ => UiPhysicalUnit.Points
        };
        cfg.FallbackScreenDpi = ReadFloat(fields, "m_FallbackScreenDPI", 96f);
        cfg.DefaultSpriteDpi = ReadFloat(fields, "m_DefaultSpriteDPI", 96f);
        cfg.ReferencePixelsPerUnit = ReadFloat(fields, "m_ReferencePixelsPerUnit", 100f);
        return cfg;
    }

    private static UiLayoutGroupConfig ReadLayoutGroupConfig(UiLayoutGroupKind kind, OrderedDictionary? fields)
    {
        var cfg = new UiLayoutGroupConfig { Kind = kind };
        if (fields == null) return cfg;

        if (fields["m_Padding"] is IDictionary pad)
        {
            cfg.PaddingLeft = ReadFloat(pad, "m_Left", 0f);
            cfg.PaddingRight = ReadFloat(pad, "m_Right", 0f);
            cfg.PaddingTop = ReadFloat(pad, "m_Top", 0f);
            cfg.PaddingBottom = ReadFloat(pad, "m_Bottom", 0f);
        }

        if (kind == UiLayoutGroupKind.Grid)
        {
            var cell = ReadVector2(fields, "m_CellSize", new Vector2(100f, 100f));
            cfg.CellSizeX = cell.X;
            cfg.CellSizeY = cell.Y;
            var spacing = ReadVector2(fields, "m_Spacing", Vector2.Zero);
            cfg.SpacingX = spacing.X;
            cfg.SpacingY = spacing.Y;
            cfg.GridConstraint = ReadInt(fields, "m_Constraint", 0);
            cfg.GridConstraintCount = ReadInt(fields, "m_ConstraintCount", 2);
        }
        else
        {
            float sp = ReadFloat(fields, "m_Spacing", 0f);
            cfg.SpacingX = sp;
            cfg.SpacingY = sp;
            cfg.ChildControlWidth = ReadBool(fields, "m_ChildControlWidth", false);
            cfg.ChildControlHeight = ReadBool(fields, "m_ChildControlHeight", false);
            cfg.ChildForceExpandWidth = ReadBool(fields, "m_ChildForceExpandWidth", true);
            cfg.ChildForceExpandHeight = ReadBool(fields, "m_ChildForceExpandHeight", true);
        }

        return cfg;
    }

    private static UiAspectRatioFitterConfig ReadAspectRatioFitterConfig(OrderedDictionary? fields)
    {
        var cfg = new UiAspectRatioFitterConfig();
        if (fields == null) return cfg;

        cfg.AspectMode = ReadInt(fields, "m_AspectMode", 0) switch
        {
            1 => UiAspectRatioMode.WidthControlsHeight,
            2 => UiAspectRatioMode.HeightControlsWidth,
            3 => UiAspectRatioMode.FitInParent,
            4 => UiAspectRatioMode.EnvelopeParent,
            _ => UiAspectRatioMode.None
        };
        cfg.AspectRatio = ReadFloat(fields, "m_AspectRatio", 1f);
        return cfg;
    }

    // =========================================================================
    // Offline Unity YAML Streaming Parser for Exported .unity / .prefab Files
    // =========================================================================

    private sealed class YamlGoRec
    {
        public long FileId;
        public string Name = string.Empty;
        public bool IsActive = true;
        public long RectTransformFileId;
        public bool HasCanvas;
        public UiCanvasRenderMode RenderMode;
        public UiCanvasScalerConfig? Scaler;
        public UiLayoutGroupConfig? LayoutGroup;
        public UiAspectRatioFitterConfig? AspectFitter;
        public bool HasCsf;
        public bool HasMask;
        public bool HasGraphic;
        public bool HasTmp;
        public bool HasLegacyText;
        public bool MissingFont;
        public bool MissingSprite;
        public string? MissingDetail;
    }

    private sealed class YamlRtRec
    {
        public long FileId;
        public long GameObjectFileId;
        public long FatherFileId;
        public List<long> Children = new();
        public Vector2 AnchorMin = new(0.5f, 0.5f);
        public Vector2 AnchorMax = new(0.5f, 0.5f);
        public Vector2 AnchoredPosition = Vector2.Zero;
        public Vector2 SizeDelta = new(100f, 100f);
        public Vector2 Pivot = new(0.5f, 0.5f);
        public Vector2 LocalScale = new(1f, 1f);
    }

    private static List<UiValidationNode> ParseCanvasNodesFromUnityYaml(string yamlPath, IReadOnlySet<string> knownProjectGuids)
    {
        var gos = new Dictionary<long, YamlGoRec>();
        var rts = new Dictionary<long, YamlRtRec>();

        using var reader = new StreamReader(yamlPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        int currentClassId = 0;
        long currentFileId = 0;
        var currentBlockLines = new List<string>(64);

        void FlushBlock()
        {
            if (currentClassId == 0 || currentFileId == 0 || currentBlockLines.Count == 0)
            {
                currentBlockLines.Clear();
                return;
            }

            ProcessYamlBlock(currentClassId, currentFileId, currentBlockLines, gos, rts, knownProjectGuids);
            currentBlockLines.Clear();
        }

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                FlushBlock();
                ParseUnityDocHeader(line, out currentClassId, out currentFileId);
                continue;
            }

            if (currentClassId is 1 or 224 or 223 or 114)
            {
                currentBlockLines.Add(line);
            }
        }
        FlushBlock();

        var canvasRoots = new List<UiValidationNode>();
        var rtByGo = new Dictionary<long, YamlRtRec>();
        foreach (var rt in rts.Values)
        {
            if (rt.GameObjectFileId > 0)
            {
                rtByGo[rt.GameObjectFileId] = rt;
            }
        }

        UiValidationNode BuildTree(YamlGoRec goRec, string parentPath, HashSet<long> visited)
        {
            visited.Add(goRec.FileId);
            string path = string.IsNullOrEmpty(parentPath) ? goRec.Name : $"{parentPath}/{goRec.Name}";
            rtByGo.TryGetValue(goRec.FileId, out var rtRec);

            var node = new UiValidationNode
            {
                Name = goRec.Name,
                HierarchyPath = path,
                IsActive = goRec.IsActive,
                HasCanvas = goRec.HasCanvas,
                RenderMode = goRec.RenderMode,
                CanvasScaler = goRec.Scaler,
                AnchorMin = rtRec?.AnchorMin ?? new Vector2(0.5f, 0.5f),
                AnchorMax = rtRec?.AnchorMax ?? new Vector2(0.5f, 0.5f),
                AnchoredPosition = rtRec?.AnchoredPosition ?? Vector2.Zero,
                SizeDelta = rtRec?.SizeDelta ?? new Vector2(100f, 100f),
                Pivot = rtRec?.Pivot ?? new Vector2(0.5f, 0.5f),
                LocalScale = rtRec?.LocalScale ?? new Vector2(1f, 1f),
                LayoutGroup = goRec.LayoutGroup,
                AspectRatioFitter = goRec.AspectFitter,
                HasContentSizeFitter = goRec.HasCsf,
                HasMaskOrRectMask2D = goRec.HasMask,
                HasGraphic = goRec.HasGraphic,
                HasTextMeshPro = goRec.HasTmp,
                HasLegacyText = goRec.HasLegacyText,
                MissingFontOrAtlasReference = goRec.MissingFont,
                MissingSpriteReference = goRec.MissingSprite,
                MissingReferenceDetail = goRec.MissingDetail
            };

            if (rtRec != null)
            {
                for (int i = 0; i < rtRec.Children.Count; i++)
                {
                    if (rts.TryGetValue(rtRec.Children[i], out var childRt)
                        && gos.TryGetValue(childRt.GameObjectFileId, out var childGo)
                        && !visited.Contains(childGo.FileId))
                    {
                        node.Children.Add(BuildTree(childGo, path, visited));
                    }
                }
            }

            return node;
        }

        bool HasAncestorCanvas(YamlGoRec goRec)
        {
            if (!rtByGo.TryGetValue(goRec.FileId, out var curRt)) return false;
            var guard = new HashSet<long>();
            long father = curRt.FatherFileId;
            while (father > 0 && guard.Add(father) && rts.TryGetValue(father, out var parentRt))
            {
                if (gos.TryGetValue(parentRt.GameObjectFileId, out var parentGo) && parentGo.HasCanvas)
                {
                    return true;
                }
                father = parentRt.FatherFileId;
            }
            return false;
        }

        foreach (var goRec in gos.Values.OrderBy(static g => g.FileId))
        {
            if (goRec.HasCanvas && !HasAncestorCanvas(goRec))
            {
                canvasRoots.Add(BuildTree(goRec, string.Empty, new HashSet<long>()));
            }
        }

        return canvasRoots;
    }

    private static void ParseUnityDocHeader(string line, out int classId, out long fileId)
    {
        classId = 0;
        fileId = 0;
        // Format: --- !u!<classId> &<fileId>
        int ampIdx = line.IndexOf('&');
        if (ampIdx < 8) return;
        var classSpan = line.AsSpan(7, ampIdx - 7).Trim();
        var fileSpan = line.AsSpan(ampIdx + 1).Trim();
        int spaceAfterFile = fileSpan.IndexOf(' ');
        if (spaceAfterFile >= 0) fileSpan = fileSpan[..spaceAfterFile];
        int.TryParse(classSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out classId);
        long.TryParse(fileSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId);
    }

    private static void ProcessYamlBlock(
        int classId,
        long fileId,
        List<string> lines,
        Dictionary<long, YamlGoRec> gos,
        Dictionary<long, YamlRtRec> rts,
        IReadOnlySet<string> knownProjectGuids)
    {
        YamlGoRec GetOrAddGo(long goId)
        {
            if (!gos.TryGetValue(goId, out var rec))
            {
                rec = new YamlGoRec { FileId = goId, Name = $"GameObject_{goId}" };
                gos[goId] = rec;
            }
            return rec;
        }

        if (classId == 1) // GameObject
        {
            var go = GetOrAddGo(fileId);
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i].Trim();
                if (l.StartsWith("m_Name:", StringComparison.Ordinal))
                {
                    go.Name = UnquoteYamlScalar(l["m_Name:".Length..].Trim());
                }
                else if (l.StartsWith("m_IsActive:", StringComparison.Ordinal))
                {
                    go.IsActive = l["m_IsActive:".Length..].Trim() != "0";
                }
            }
            return;
        }

        if (classId == 224) // RectTransform
        {
            var rt = new YamlRtRec { FileId = fileId };
            bool inChildren = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var raw = lines[i];
                var l = raw.Trim();
                if (inChildren)
                {
                    if (l.StartsWith("- {fileID:", StringComparison.Ordinal))
                    {
                        long cid = ExtractInlineFileId(l);
                        if (cid > 0) rt.Children.Add(cid);
                        continue;
                    }
                    inChildren = false;
                }

                if (l.StartsWith("m_GameObject:", StringComparison.Ordinal))
                {
                    rt.GameObjectFileId = ExtractInlineFileId(l);
                }
                else if (l.StartsWith("m_Father:", StringComparison.Ordinal))
                {
                    rt.FatherFileId = ExtractInlineFileId(l);
                }
                else if (l.StartsWith("m_Children:", StringComparison.Ordinal))
                {
                    if (!l.EndsWith("[]", StringComparison.Ordinal))
                    {
                        inChildren = true;
                    }
                }
                else if (l.StartsWith("m_AnchorMin:", StringComparison.Ordinal))
                {
                    rt.AnchorMin = ParseInlineVector2(l, rt.AnchorMin);
                }
                else if (l.StartsWith("m_AnchorMax:", StringComparison.Ordinal))
                {
                    rt.AnchorMax = ParseInlineVector2(l, rt.AnchorMax);
                }
                else if (l.StartsWith("m_AnchoredPosition:", StringComparison.Ordinal))
                {
                    rt.AnchoredPosition = ParseInlineVector2(l, rt.AnchoredPosition);
                }
                else if (l.StartsWith("m_SizeDelta:", StringComparison.Ordinal))
                {
                    rt.SizeDelta = ParseInlineVector2(l, rt.SizeDelta);
                }
                else if (l.StartsWith("m_Pivot:", StringComparison.Ordinal))
                {
                    rt.Pivot = ParseInlineVector2(l, rt.Pivot);
                }
                else if (l.StartsWith("m_LocalScale:", StringComparison.Ordinal))
                {
                    rt.LocalScale = ParseInlineVector2(l, rt.LocalScale);
                }
            }

            rts[fileId] = rt;
            if (rt.GameObjectFileId > 0)
            {
                GetOrAddGo(rt.GameObjectFileId).RectTransformFileId = fileId;
            }
            return;
        }

        if (classId == 223) // Canvas
        {
            long goId = 0;
            int rm = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i].Trim();
                if (l.StartsWith("m_GameObject:", StringComparison.Ordinal)) goId = ExtractInlineFileId(l);
                else if (l.StartsWith("m_RenderMode:", StringComparison.Ordinal)) int.TryParse(l["m_RenderMode:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out rm);
            }
            if (goId > 0)
            {
                var go = GetOrAddGo(goId);
                go.HasCanvas = true;
                go.RenderMode = rm switch
                {
                    1 => UiCanvasRenderMode.ScreenSpaceCamera,
                    2 => UiCanvasRenderMode.WorldSpace,
                    _ => UiCanvasRenderMode.ScreenSpaceOverlay
                };
            }
            return;
        }

        if (classId == 114) // MonoBehaviour
        {
            long goId = 0;
            string scriptGuid = string.Empty;
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i].Trim();
                if (l.StartsWith("m_GameObject:", StringComparison.Ordinal)) goId = ExtractInlineFileId(l);
                else if (l.StartsWith("m_Script:", StringComparison.Ordinal)) scriptGuid = ExtractInlineGuid(l);
            }
            if (goId <= 0 || string.IsNullOrEmpty(scriptGuid)) return;

            var go = GetOrAddGo(goId);

            // Official Unity UI & TMP script GUIDs
            switch (scriptGuid)
            {
                case "0cd44c1031e13a943bb63640046fad76": // CanvasScaler
                {
                    var cfg = new UiCanvasScalerConfig();
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_UiScaleMode:", StringComparison.Ordinal) && int.TryParse(l["m_UiScaleMode:".Length..].Trim(), out int sm))
                            cfg.ScaleMode = sm switch { 1 => UiScaleMode.ScaleWithScreenSize, 2 => UiScaleMode.ConstantPhysicalSize, _ => UiScaleMode.ConstantPixelSize };
                        else if (l.StartsWith("m_ScaleFactor:", StringComparison.Ordinal) && float.TryParse(l["m_ScaleFactor:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sf))
                            cfg.ScaleFactor = sf;
                        else if (l.StartsWith("m_ReferenceResolution:", StringComparison.Ordinal))
                        {
                            var rr = ParseInlineVector2(l, new Vector2(800f, 600f));
                            cfg.ReferenceResolutionX = rr.X;
                            cfg.ReferenceResolutionY = rr.Y;
                        }
                        else if (l.StartsWith("m_ScreenMatchMode:", StringComparison.Ordinal) && int.TryParse(l["m_ScreenMatchMode:".Length..].Trim(), out int smm))
                            cfg.ScreenMatchMode = smm switch { 1 => UiScreenMatchMode.Expand, 2 => UiScreenMatchMode.Shrink, _ => UiScreenMatchMode.MatchWidthOrHeight };
                        else if (l.StartsWith("m_MatchWidthOrHeight:", StringComparison.Ordinal) && float.TryParse(l["m_MatchWidthOrHeight:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float mw))
                            cfg.MatchWidthOrHeight = mw;
                        else if (l.StartsWith("m_PhysicalUnit:", StringComparison.Ordinal) && int.TryParse(l["m_PhysicalUnit:".Length..].Trim(), out int pu))
                            cfg.PhysicalUnit = pu switch { 0 => UiPhysicalUnit.Centimeters, 1 => UiPhysicalUnit.Millimeters, 2 => UiPhysicalUnit.Inches, 4 => UiPhysicalUnit.Picas, _ => UiPhysicalUnit.Points };
                        else if (l.StartsWith("m_FallbackScreenDPI:", StringComparison.Ordinal) && float.TryParse(l["m_FallbackScreenDPI:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float dpi))
                            cfg.FallbackScreenDpi = dpi;
                    }
                    go.Scaler = cfg;
                    break;
                }

                case "30649d3a9faa99c48a7b1166b86bf2a0": // HorizontalLayoutGroup
                case "59f8146938fff824cb5fd77236b75775": // VerticalLayoutGroup
                case "8a8695521f0d02e499659fee002a26c2": // GridLayoutGroup
                {
                    var kind = scriptGuid switch
                    {
                        "30649d3a9faa99c48a7b1166b86bf2a0" => UiLayoutGroupKind.Horizontal,
                        "59f8146938fff824cb5fd77236b75775" => UiLayoutGroupKind.Vertical,
                        _ => UiLayoutGroupKind.Grid
                    };
                    var lg = new UiLayoutGroupConfig { Kind = kind };
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_Left:", StringComparison.Ordinal) && float.TryParse(l["m_Left:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float pl)) lg.PaddingLeft = pl;
                        else if (l.StartsWith("m_Right:", StringComparison.Ordinal) && float.TryParse(l["m_Right:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float pr)) lg.PaddingRight = pr;
                        else if (l.StartsWith("m_Top:", StringComparison.Ordinal) && float.TryParse(l["m_Top:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float pt)) lg.PaddingTop = pt;
                        else if (l.StartsWith("m_Bottom:", StringComparison.Ordinal) && float.TryParse(l["m_Bottom:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float pb)) lg.PaddingBottom = pb;
                        else if (l.StartsWith("m_Spacing:", StringComparison.Ordinal))
                        {
                            if (kind == UiLayoutGroupKind.Grid)
                            {
                                var sp = ParseInlineVector2(l, Vector2.Zero);
                                lg.SpacingX = sp.X; lg.SpacingY = sp.Y;
                            }
                            else if (float.TryParse(l["m_Spacing:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sf))
                            {
                                lg.SpacingX = sf; lg.SpacingY = sf;
                            }
                        }
                        else if (l.StartsWith("m_CellSize:", StringComparison.Ordinal))
                        {
                            var cs = ParseInlineVector2(l, new Vector2(100f, 100f));
                            lg.CellSizeX = cs.X; lg.CellSizeY = cs.Y;
                        }
                        else if (l.StartsWith("m_Constraint:", StringComparison.Ordinal) && int.TryParse(l["m_Constraint:".Length..].Trim(), out int gc)) lg.GridConstraint = gc;
                        else if (l.StartsWith("m_ConstraintCount:", StringComparison.Ordinal) && int.TryParse(l["m_ConstraintCount:".Length..].Trim(), out int gcc)) lg.GridConstraintCount = gcc;
                        else if (l.StartsWith("m_ChildControlWidth:", StringComparison.Ordinal)) lg.ChildControlWidth = l["m_ChildControlWidth:".Length..].Trim() != "0";
                        else if (l.StartsWith("m_ChildControlHeight:", StringComparison.Ordinal)) lg.ChildControlHeight = l["m_ChildControlHeight:".Length..].Trim() != "0";
                        else if (l.StartsWith("m_ChildForceExpandWidth:", StringComparison.Ordinal)) lg.ChildForceExpandWidth = l["m_ChildForceExpandWidth:".Length..].Trim() != "0";
                        else if (l.StartsWith("m_ChildForceExpandHeight:", StringComparison.Ordinal)) lg.ChildForceExpandHeight = l["m_ChildForceExpandHeight:".Length..].Trim() != "0";
                    }
                    go.LayoutGroup = lg;
                    break;
                }

                case "3245ec927659c4140ac4f8d17403cc18": // ContentSizeFitter
                    go.HasCsf = true;
                    break;

                case "86710e43de46f6f4bac7c8e50813a599": // AspectRatioFitter
                {
                    var af = new UiAspectRatioFitterConfig();
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_AspectMode:", StringComparison.Ordinal) && int.TryParse(l["m_AspectMode:".Length..].Trim(), out int am))
                            af.AspectMode = (UiAspectRatioMode)Math.Clamp(am, 0, 4);
                        else if (l.StartsWith("m_AspectRatio:", StringComparison.Ordinal) && float.TryParse(l["m_AspectRatio:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float ar))
                            af.AspectRatio = ar;
                    }
                    go.AspectFitter = af;
                    break;
                }

                case "31a19414c41e5ae4aae2af33fee712f6": // Mask
                case "3312d7739989d2b4e91e6319e9a96d76": // RectMask2D
                case "1aa08ab6e0800fa44ae55d278d1423e3": // ScrollRect
                    go.HasMask = true;
                    break;

                case "f4688fdb7df04437aeb418b961361dc5": // TextMeshProUGUI
                case "9541d86e2fd84c1d9990edf0852d74ab": // TextMeshPro
                case "058cba836c1846c3aa1c5fd2e28aea77": // TMP_SubMeshUI
                {
                    go.HasTmp = true;
                    go.HasGraphic = true;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_fontAsset:", StringComparison.Ordinal))
                        {
                            long fId = ExtractInlineFileId(l);
                            string fGuid = ExtractInlineGuid(l);
                            if (fId == 0 || (!string.IsNullOrEmpty(fGuid) && !knownProjectGuids.Contains(fGuid)))
                            {
                                go.MissingFont = true;
                                go.MissingDetail = fId == 0
                                    ? $"TextMeshPro '{go.Name}' has null m_fontAsset in exported YAML."
                                    : $"TextMeshPro '{go.Name}' references missing font GUID '{fGuid}'.";
                            }
                        }
                    }
                    break;
                }

                case "5f7201a12d95ffc409449d95f23cf332": // Legacy Text
                {
                    go.HasLegacyText = true;
                    go.HasGraphic = true;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_Font:", StringComparison.Ordinal))
                        {
                            string fGuid = ExtractInlineGuid(l);
                            if (!string.IsNullOrEmpty(fGuid) && !IsBuiltInGuid(fGuid) && !knownProjectGuids.Contains(fGuid))
                            {
                                go.MissingFont = true;
                                go.MissingDetail = $"Text '{go.Name}' references missing font GUID '{fGuid}'.";
                            }
                        }
                    }
                    break;
                }

                case "fe87c0e1cc204ed48ad3b37840f39efc": // Image
                case "1344c3c82d62a2a41a3576d8abb8e3ea": // RawImage
                {
                    go.HasGraphic = true;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        var l = lines[i].Trim();
                        if (l.StartsWith("m_Sprite:", StringComparison.Ordinal) || l.StartsWith("m_Texture:", StringComparison.Ordinal))
                        {
                            string sGuid = ExtractInlineGuid(l);
                            if (!string.IsNullOrEmpty(sGuid) && !IsBuiltInGuid(sGuid) && !knownProjectGuids.Contains(sGuid))
                            {
                                go.MissingSprite = true;
                                go.MissingDetail = $"UI Graphic '{go.Name}' references missing sprite/texture GUID '{sGuid}'.";
                            }
                        }
                    }
                    break;
                }
            }
        }
    }

    private static HashSet<string> CollectMetaGuidSet(string assetsDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var metaPath in Directory.EnumerateFiles(assetsDir, "*.meta", SearchOption.AllDirectories))
        {
            try
            {
                using var sr = new StreamReader(metaPath, Encoding.UTF8);
                for (int i = 0; i < 8; i++)
                {
                    var line = sr.ReadLine();
                    if (line == null) break;
                    if (line.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        var g = line["guid:".Length..].Trim();
                        if (g.Length == 32) set.Add(g);
                        break;
                    }
                }
            }
            catch
            {
            }
        }
        return set;
    }

    private static bool IsBuiltInGuid(string guid)
        => string.Equals(guid, "0000000000000000e000000000000000", StringComparison.OrdinalIgnoreCase)
            || string.Equals(guid, "0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase);

    private static long ExtractInlineFileId(string line)
    {
        int idx = line.IndexOf("fileID:", StringComparison.Ordinal);
        if (idx < 0) return 0;
        var span = line.AsSpan(idx + 7).TrimStart();
        int end = 0;
        while (end < span.Length && (char.IsDigit(span[end]) || span[end] == '-')) end++;
        return end > 0 && long.TryParse(span[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out long id) ? id : 0;
    }

    private static string ExtractInlineGuid(string line)
    {
        int idx = line.IndexOf("guid:", StringComparison.Ordinal);
        if (idx < 0) return string.Empty;
        var span = line.AsSpan(idx + 5).TrimStart();
        int end = 0;
        while (end < span.Length && Uri.IsHexDigit(span[end])) end++;
        return end == 32 ? span[..end].ToString().ToLowerInvariant() : string.Empty;
    }

    private static Vector2 ParseInlineVector2(string line, Vector2 fallback)
    {
        float x = fallback.X;
        float y = fallback.Y;
        int xIdx = line.IndexOf("x:", StringComparison.Ordinal);
        if (xIdx >= 0)
        {
            var xs = ReadInlineNumberToken(line.AsSpan(xIdx + 2));
            if (float.TryParse(xs, NumberStyles.Float, CultureInfo.InvariantCulture, out float vx)) x = vx;
        }
        int yIdx = line.IndexOf("y:", StringComparison.Ordinal);
        if (yIdx >= 0)
        {
            var ys = ReadInlineNumberToken(line.AsSpan(yIdx + 2));
            if (float.TryParse(ys, NumberStyles.Float, CultureInfo.InvariantCulture, out float vy)) y = vy;
        }
        return new Vector2(x, y);
    }

    private static ReadOnlySpan<char> ReadInlineNumberToken(ReadOnlySpan<char> span)
    {
        span = span.TrimStart();
        int end = 0;
        while (end < span.Length && span[end] != ',' && span[end] != '}' && !char.IsWhiteSpace(span[end]))
        {
            end++;
        }
        return span[..end];
    }

    private static string UnquoteYamlScalar(string raw)
    {
        if (raw.Length >= 2 && ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\'')))
        {
            return raw[1..^1];
        }
        return raw;
    }

    // =========================================================================
    // Low-Level Field & Object Helpers
    // =========================================================================

    private static AssetStudio.Object? ResolveObject(
        SerializedFile? ownerFile,
        int fileId,
        long pathId,
        Func<SerializedFile, int, long, AssetStudio.Object?>? resolver)
    {
        if (ownerFile == null || pathId == 0 || fileId < 0) return null;
        if (resolver != null)
        {
            try
            {
                var custom = resolver(ownerFile, fileId, pathId);
                if (custom != null) return custom;
            }
            catch
            {
            }
        }

        var ptr = new PPtr<AssetStudio.Object>(fileId, pathId, ownerFile);
        if (ptr.TryGet(out var resolved) && resolved != null) return resolved;
        if (fileId == 0 && ownerFile.TryGetObject(pathId, out var localObj)) return localObj;
        return null;
    }

    private static OrderedDictionary? ReadObjectFields(
        AssetStudio.Object obj,
        Func<MonoBehaviour, OrderedDictionary?>? mbProvider,
        Func<AssetStudio.Object, OrderedDictionary?>? nativeProvider)
    {
        if (obj is MonoBehaviour mb && mbProvider != null)
        {
            try
            {
                var d = mbProvider(mb);
                if (d != null) return d;
            }
            catch
            {
            }
        }
        if (nativeProvider != null)
        {
            try
            {
                var d = nativeProvider(obj);
                if (d != null) return d;
            }
            catch
            {
            }
        }
        if (obj.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            try
            {
                return obj.ToType(obj.serializedType.m_Type);
            }
            catch
            {
            }
        }
        return null;
    }

    private static bool TryReadPPtr(IDictionary dict, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (!dict.Contains("m_FileID") || !dict.Contains("m_PathID")) return false;
        try
        {
            fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
            pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ReadInt(IDictionary dict, string key, int fallback)
    {
        if (!dict.Contains(key) || dict[key] == null) return fallback;
        try { return Convert.ToInt32(dict[key], CultureInfo.InvariantCulture); }
        catch { return fallback; }
    }

    private static float ReadFloat(IDictionary dict, string key, float fallback)
    {
        if (!dict.Contains(key) || dict[key] == null) return fallback;
        try { return Convert.ToSingle(dict[key], CultureInfo.InvariantCulture); }
        catch { return fallback; }
    }

    private static bool ReadBool(IDictionary dict, string key, bool fallback)
    {
        if (!dict.Contains(key) || dict[key] == null) return fallback;
        var v = dict[key];
        return v switch
        {
            bool b => b,
            byte u8 => u8 != 0,
            int i32 => i32 != 0,
            long i64 => i64 != 0,
            _ => fallback
        };
    }

    private static Vector2 ReadVector2(IDictionary dict, string key, Vector2 fallback)
    {
        if (!dict.Contains(key) || dict[key] == null) return fallback;
        if (dict[key] is Vector2 v2) return v2;
        if (dict[key] is IDictionary sub)
        {
            return new Vector2(ReadFloat(sub, "x", fallback.X), ReadFloat(sub, "y", fallback.Y));
        }
        return fallback;
    }
}
