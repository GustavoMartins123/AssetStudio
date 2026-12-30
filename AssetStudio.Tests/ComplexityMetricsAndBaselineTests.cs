#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ComplexityMetricsAndBaselineTests
{
    public const string MetricsOutputDirEnvironmentVariable = "ASSETSTUDIO_ARCH_METRICS_DIR";

    private static readonly string[] ShippedProjects =
    {
        "AssetStudio",
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudioUtility",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases",
        "AssetStudio.Avalonia",
        "AssetStudio.CLI"
    };

    private static readonly string[] ServiceLikeTypeSuffixes =
    {
        "Service",
        "Coordinator",
        "Host",
        "Router",
        "Planner",
        "Controller",
        "Lifecycle",
        "Runner",
        "Manager"
    };

    private static readonly HashSet<string> MemberModifierKeywords = new(StringComparer.Ordinal)
    {
        "public", "private", "protected", "internal", "static", "sealed", "abstract",
        "partial", "readonly", "ref", "file", "unsafe", "new", "required", "volatile",
        "fixed", "virtual", "override", "extern", "async"
    };

    private static readonly HashSet<string> PrimitiveTypeKeywords = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "char", "decimal", "double", "float", "int", "uint",
        "long", "ulong", "short", "ushort", "nint", "nuint", "object", "string", "void",
        "dynamic", "var"
    };

    private static readonly HashSet<string> LocalFunctionForbiddenReturnKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "while", "do", "for", "foreach", "switch", "case", "default",
        "try", "catch", "finally", "throw", "return", "yield", "await", "using",
        "lock", "fixed", "break", "continue", "goto", "new", "typeof", "sizeof",
        "nameof", "checked", "unchecked", "var", "from", "where", "select", "let",
        "join", "group", "orderby", "into", "when"
    };

    private static readonly HashSet<string> ControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "while", "do", "for", "foreach", "switch", "catch", "when", "using",
        "lock", "fixed", "return", "throw", "yield", "await", "else", "try", "finally",
        "case", "default", "break", "continue", "goto", "new", "typeof", "sizeof",
        "nameof", "checked", "unchecked", "is", "as", "in", "out", "ref"
    };

    private static readonly Regex TestAttributeRegex = new(
        @"^\s*\[(?:[^\]""']|""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')*(?<![A-Za-z0-9_])(?:Xunit\.)?(?:Fact|Theory)(?:Attribute)?\b(?:\s*\(|(?=\s*[,\]])|\s*$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public enum ComplexityExceptionCategory
    {
        None,
        GeneratedCode,
        DataTable,
        FormatDefinition,
        SpecializedParser,
        MathIntensive,
        LowLevelGraphics,
        NativeInterop,
        PerformanceCriticalHotPath
    }

    public sealed record ArchitectureBaselineSnapshot(
        string BaselineCommit,
        int MainWindowPhysicalLines,
        int MainWindowPartials,
        int MainWindowFields,
        int MainWindowNonConstNonEventFields,
        int MainWindowMaxMethodLines,
        int MainWindowCcSum,
        double MainWindowAvgCc,
        int MainWindowMaxCc,
        int ExtractedServiceTypes,
        int ExtractedCoordinators,
        int AppMethodsOver1000,
        int AppMethodsOver500,
        int AppMethodsOver250,
        int AppMethodsOver100,
        int RawMethodsOver1000,
        int RawMethodsOver500,
        int RawMethodsOver250,
        int RawMethodsOver100,
        double AvgCcPerMethod,
        int MaxRawCc,
        int MaxAppCc,
        int RawCcOver30,
        int RawCcOver50,
        int RawCcOver100,
        int AppCcOver30,
        int AppCcOver50,
        int AppCcOver100,
        int DeclaredTestMethods)
    {
        public static readonly ArchitectureBaselineSnapshot RecordedInitialBaseline = new(
            BaselineCommit: "3d6ed7d",
            MainWindowPhysicalLines: 73_832,
            MainWindowPartials: 76,
            MainWindowFields: 526,
            MainWindowNonConstNonEventFields: 465,
            MainWindowMaxMethodLines: 1_081,
            MainWindowCcSum: 13_972,
            MainWindowAvgCc: 9.11,
            MainWindowMaxCc: 198,
            ExtractedServiceTypes: 29,
            ExtractedCoordinators: 3,
            AppMethodsOver1000: 10,
            AppMethodsOver500: 32,
            AppMethodsOver250: 217,
            AppMethodsOver100: 1_338,
            RawMethodsOver1000: 11,
            RawMethodsOver500: 49,
            RawMethodsOver250: 286,
            RawMethodsOver100: 1_684,
            AvgCcPerMethod: 8.23,
            MaxRawCc: 493,
            MaxAppCc: 493,
            RawCcOver30: 964,
            RawCcOver50: 347,
            RawCcOver100: 65,
            AppCcOver30: 764,
            AppCcOver50: 258,
            AppCcOver100: 45,
            DeclaredTestMethods: 3_443);
    }

    public sealed record IlCfgMetricsSnapshot(
        int AnalyzedIlMethods,
        int ExcludedGeneratedMethods,
        double AvgCcPerMethod,
        int MaxRawCc,
        string MaxRawCcMethod,
        int MaxAppCc,
        string MaxAppCcMethod,
        int MainWindowMethods,
        int MainWindowCcSum,
        double MainWindowAvgCc,
        int MainWindowMaxCc,
        string MainWindowMaxCcMethod);

    public sealed record ArchitectureMetricsSnapshot(
        int MainWindowPhysicalLines,
        int MainWindowPartials,
        int MainWindowFields,
        int MainWindowNonConstNonEventFields,
        int MainWindowMaxMethodLines,
        double MainWindowLineReductionPercent,
        int MainWindowMethods,
        int MainWindowCcSum,
        double MainWindowAvgCc,
        int MainWindowMaxCc,
        string MainWindowMaxCcMethod,
        int ExtractedServiceTypes,
        int ExtractedCoordinators,
        int AppMethodsOver1000,
        int AppMethodsOver500,
        int AppMethodsOver250,
        int AppMethodsOver100,
        int RawMethodsOver1000,
        int RawMethodsOver500,
        int RawMethodsOver250,
        int RawMethodsOver100,
        int AnalyzedSourceMethods,
        double AvgCcPerMethod,
        int MaxRawCc,
        int MaxAppCc,
        string MaxRawCcMethod,
        string MaxAppCcMethod,
        int RawCcOver30,
        int RawCcOver50,
        int RawCcOver100,
        int AppCcOver30,
        int AppCcOver50,
        int AppCcOver100,
        int DeclaredTestMethods,
        int PrioritizedAppMethodsOver1000,
        string[] PrioritizedAppMethodsOver1000Details,
        int CircularProjectDependencies,
        Dictionary<string, int> ExceptionCategoryCounts,
        IlCfgMetricsSnapshot IlCfgMetrics);

    public sealed record ArchitectureMetricsReport(
        ArchitectureBaselineSnapshot Baseline,
        ArchitectureMetricsSnapshot Current);

    internal sealed record ScannedSourceMethod(
        string RelativePath,
        string TypeFullName,
        string MethodName,
        int StartLine,
        int LineCount,
        int CyclomaticComplexity,
        ComplexityExceptionCategory ExceptionCategory);

    internal sealed record ScannedSourceFile(
        int TotalFieldDeclarators,
        int NonConstNonEventFieldDeclarators,
        IReadOnlyDictionary<string, (int Total, int NonConstNonEvent)> FieldsByType,
        List<ScannedSourceMethod> Methods,
        List<string> DeclaredTypeFullNames);

    private enum TokenKind
    {
        Identifier,
        Literal,
        Symbol
    }

    private readonly record struct SourceToken(TokenKind Kind, string Text, int Line);

    private sealed class InterpolationFrame
    {
        public bool IsRaw { get; init; }
        public bool IsVerbatim { get; init; }
        public int QuoteCount { get; init; }
        public int DollarCount { get; init; }
        public int BraceDepth { get; set; }
        public int ParenDepth { get; set; }
        public int BracketDepth { get; set; }
    }

    private readonly record struct DoFrame(int BraceDepth, bool ExpectBodyStart, bool BodyIsBlock);

    private readonly record struct SwitchExprFrame(
        int BraceDepth,
        bool InArmValue,
        bool SawPatternToken,
        bool IsPlainDiscard,
        int PatternCount);

    [Fact]
    public void ComplexityExceptionClassifier_ClassifiesAllEightJustifiedCategoriesAndApplicationCodeAccurately()
    {
        Assert.Equal(
            ComplexityExceptionCategory.DataTable,
            ClassifyComplexityCategory("AssetStudioUtility/Fsb5VorbisCodebookTable.cs", "AssetStudio.Fsb5VorbisCodebookTable", "GetCodebook"));

        Assert.Equal(
            ComplexityExceptionCategory.SpecializedParser,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/BinaryParticleSystemParser.cs", "AssetStudio.Avalonia.Services.BinaryParticleSystemParser", "TryParseParticleSystem"));

        Assert.Equal(
            ComplexityExceptionCategory.LowLevelGraphics,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/ShaderPreviewRenderer.cs", "AssetStudio.Avalonia.Services.ShaderPreviewRenderer", "Render"));

        Assert.Equal(
            ComplexityExceptionCategory.NativeInterop,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/Vulkan/VulkanApi.cs", "AssetStudio.Avalonia.Services.Vulkan.VulkanApi", "CreateInstance"));

        Assert.Equal(
            ComplexityExceptionCategory.MathIntensive,
            ClassifyComplexityCategory("AssetStudioUtility/HumanoidMuscleDecoder.cs", "AssetStudio.HumanoidMuscleDecoder", "DecodeHumanoidClip"));

        Assert.Equal(
            ComplexityExceptionCategory.GeneratedCode,
            ClassifyComplexityCategory("AssetStudio.Avalonia/obj/Generated/Sample.g.cs", "CompiledAvaloniaXaml.Sample", "Populate"));

        Assert.Equal(
            ComplexityExceptionCategory.GeneratedCode,
            ClassifyComplexityCategory("AssetStudio.Avalonia/MainWindow.axaml.cs", "AssetStudio.Avalonia.MainWindow", "InitializeComponent"));

        Assert.Equal(
            ComplexityExceptionCategory.GeneratedCode,
            ClassifyComplexityCategory("AssetStudio.Avalonia/MainWindow.axaml.cs", "AssetStudio.Avalonia.MainWindow", "!XamlIlPopulate"));

        Assert.Equal(
            ComplexityExceptionCategory.GeneratedCode,
            ClassifyComplexityCategory("AssetStudio.Avalonia/MainWindow.axaml.cs", "AssetStudio.Avalonia.MainWindow", "!XamlIlPopulateTrampoline"));

        Assert.Equal(
            ComplexityExceptionCategory.GeneratedCode,
            ClassifyComplexityCategory("AssetStudio.Avalonia/MainWindow.axaml.cs", "AssetStudio.Avalonia.MainWindow/!XamlIlHelper", "Populate"));

        Assert.Equal(
            ComplexityExceptionCategory.FormatDefinition,
            ClassifyComplexityCategory("AssetStudio/SerializedType.cs", "AssetStudio.SerializedType", "Read"));

        Assert.Equal(
            ComplexityExceptionCategory.FormatDefinition,
            ClassifyComplexityCategory("AssetStudio/ClassIDType.cs", "AssetStudio.ClassIDType", null));

        Assert.Equal(
            ComplexityExceptionCategory.PerformanceCriticalHotPath,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/Scene3DCullingAccelerator.cs", "AssetStudio.Avalonia.Services.Scene3DCullingAccelerator", "CullVisible"));

        Assert.Equal(
            ComplexityExceptionCategory.None,
            ClassifyComplexityCategory("AssetStudio.Avalonia/MainWindow.axaml.cs", "AssetStudio.Avalonia.MainWindow", "InitializeMainWindow"));

        Assert.Equal(
            ComplexityExceptionCategory.None,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/Export/ExportCoordinator.cs", "AssetStudio.Avalonia.Services.Export.ExportCoordinator", "ExportAsync"));

        Assert.Equal(
            ComplexityExceptionCategory.None,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/Lifecycle/OperationCoordinator.cs", "AssetStudio.Avalonia.Services.Lifecycle.OperationCoordinator", "BeginOperation"));

        Assert.Equal(
            ComplexityExceptionCategory.None,
            ClassifyComplexityCategory("AssetStudio.Avalonia/Services/Pipelines/HdrpRenderPipelineProvider.cs", "AssetStudio.Avalonia.Services.Pipelines.HdrpRenderPipelineProvider", "TryResolveVector"));
    }

    [Fact]
    public void SourceTokenMetricsAndTestAttributeRegex_HandleCombinedAttributesAndComplexSyntax()
    {
        Assert.Matches(TestAttributeRegex, "[Fact]");
        Assert.Matches(TestAttributeRegex, "    [Theory(DisplayName = \"sample\")]");
        Assert.Matches(TestAttributeRegex, "    [Trait(\"Category\", \"Unit\"), Fact]");
        Assert.Matches(TestAttributeRegex, "    [Fact, Trait(\"Category\", \"Unit\")]");
        Assert.Matches(TestAttributeRegex, "    [Trait(\"a\", \"b\"), Xunit.TheoryAttribute]");
        Assert.DoesNotMatch(TestAttributeRegex, "    [Trait(\"Category\", \"Fact\")]");
        Assert.DoesNotMatch(TestAttributeRegex, "    // [Fact]");
        Assert.DoesNotMatch(TestAttributeRegex, "    [MyFact]");

        const string sample = @"
namespace Sample.Namespace;

public partial class Widget
{
    private const int ConstA = 1, ConstB = 2;
    private static readonly int StaticA = 3;
    private readonly bool[] Channels = new bool[4] { true, false, true, false };
    private static readonly System.Collections.Generic.Dictionary<string, int> Options = new System.Collections.Generic.Dictionary<string, int>()
    {
        [""alpha""] = 1,
        [""beta""] = 2
    };
    private int _a, _b = 4;
    public event System.EventHandler? Changed;
    public int Prop { get; set; }

    public int Compute(int? x, string? s)
    {
        // if (false) && while (true)
        var text = ""if && || ?? ? : case catch"";
        if (x is int v && v > 0)
        {
            do
            {
                v--;
            }
            while (v > 0);
        }
        var label = s ?? ""fallback"";
        var pick = x > 0 ? 1 : 2;
        var mapped = pick switch
        {
            1 => ""one"",
            _ => ""other""
        };
        return string.IsNullOrEmpty(text + label + mapped) ? 0 : 1;
    }

    public (bool Ok, string Message) Evaluate(int x)
    {
        int n = x;
        do
            n--;
        while (n > 0);

        System.Func<int> factory = n switch
        {
            1 => () => 1,
            _ => () => 0
        };

        static System.Threading.Tasks.Task<(int A, int B)> NestedAsync(int v)
        {
            if (v > 0 && v < 10)
            {
                return System.Threading.Tasks.Task.FromResult((v, v + 1));
            }

            return System.Threading.Tasks.Task.FromResult((0, 0));
        }

        _ = NestedAsync(factory());
        return (n == 0, ""ok"");
    }

    public async System.Threading.Tasks.Task<(int A, int B)> ComputeAsync()
    {
        await System.Threading.Tasks.Task.CompletedTask;
        return (1, 2);
    }
}";

        ScannedSourceFile scanned = ScanSourceFile("Sample/Widget.cs", sample);
        Assert.Equal(8, scanned.TotalFieldDeclarators);
        Assert.Equal(5, scanned.NonConstNonEventFieldDeclarators);
        Assert.Equal(3, scanned.Methods.Count);

        ScannedSourceMethod compute = scanned.Methods.Single(static m => m.MethodName == "Compute");
        Assert.Equal("Sample.Namespace.Widget", compute.TypeFullName);
        Assert.Equal(8, compute.CyclomaticComplexity);

        ScannedSourceMethod evaluate = scanned.Methods.Single(static m => m.MethodName == "Evaluate");
        Assert.Equal("Sample.Namespace.Widget", evaluate.TypeFullName);
        Assert.Equal(3, evaluate.CyclomaticComplexity);

        ScannedSourceMethod computeAsync = scanned.Methods.Single(static m => m.MethodName == "ComputeAsync");
        Assert.Equal("Sample.Namespace.Widget", computeAsync.TypeFullName);
        Assert.Equal(1, computeAsync.CyclomaticComplexity);
    }

    [Fact]
    public void LiveBaselineComplexityReport_ComputesAcrossAllShippedAssembliesAndMeetsNonRegressionGuards()
    {
        string repoRoot = LocateRepositoryRoot();
        ArchitectureMetricsReport report = ComputeLiveMetricsReport(repoRoot, AppContext.BaseDirectory);

        string? configuredOutputDir = Environment.GetEnvironmentVariable(MetricsOutputDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configuredOutputDir))
        {
            string resolvedOutputDir = ResolveMetricsOutputDirectory(repoRoot, configuredOutputDir);
            WriteMetricsArtifacts(report, resolvedOutputDir);
        }

        Assert.Equal(0, report.Current.CircularProjectDependencies);
        Assert.True(
            report.Current.MainWindowLineReductionPercent >= 70.0,
            $"Expected MainWindow line reduction >= 70% vs {report.Baseline.BaselineCommit}, measured {report.Current.MainWindowLineReductionPercent:F2}% ({report.Current.MainWindowPhysicalLines} lines).");
        Assert.True(
            report.Current.PrioritizedAppMethodsOver1000 == 0,
            $"Prioritized application/orchestration methods must not exceed 1,000 lines:{Environment.NewLine}{string.Join(Environment.NewLine, report.Current.PrioritizedAppMethodsOver1000Details)}");
        Assert.True(report.Current.AnalyzedSourceMethods > 10_000, $"Expected broad source scan across shipped projects, analyzed {report.Current.AnalyzedSourceMethods}.");
        Assert.True(report.Current.IlCfgMetrics.AnalyzedIlMethods > 10_000, $"Expected broad IL scan across shipped assemblies, analyzed {report.Current.IlCfgMetrics.AnalyzedIlMethods}.");
        Assert.True(report.Current.DeclaredTestMethods >= report.Baseline.DeclaredTestMethods, $"Expected at least {report.Baseline.DeclaredTestMethods} declared test methods, found {report.Current.DeclaredTestMethods}.");
    }

    [Fact]
    public void MetricsArtifactWriter_WritesValidJsonAndMarkdownComparisonTableToTargetDirectory()
    {
        string repoRoot = LocateRepositoryRoot();
        ArchitectureMetricsReport report = ComputeLiveMetricsReport(repoRoot, AppContext.BaseDirectory);

        string resolvedRelative = ResolveMetricsOutputDirectory(repoRoot, "scratch/arch-metrics-check");
        Assert.Equal(Path.GetFullPath(Path.Combine(repoRoot, "scratch/arch-metrics-check")), resolvedRelative);

        string tempDir = Path.Combine(Path.GetTempPath(), $"assetstudio-arch-metrics-{Guid.NewGuid():N}");
        try
        {
            (string jsonPath, string markdownPath) = WriteMetricsArtifacts(report, tempDir);

            Assert.True(File.Exists(jsonPath));
            Assert.True(File.Exists(markdownPath));

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            Assert.Equal("3d6ed7d", root.GetProperty("Baseline").GetProperty("BaselineCommit").GetString());
            Assert.Equal(73_832, root.GetProperty("Baseline").GetProperty("MainWindowPhysicalLines").GetInt32());
            Assert.Equal(526, root.GetProperty("Baseline").GetProperty("MainWindowFields").GetInt32());
            Assert.Equal(465, root.GetProperty("Baseline").GetProperty("MainWindowNonConstNonEventFields").GetInt32());
            Assert.True(root.GetProperty("Current").GetProperty("MainWindowPhysicalLines").GetInt32() > 0);
            Assert.True(root.GetProperty("Current").GetProperty("MainWindowLineReductionPercent").GetDouble() >= 70.0);
            Assert.Equal(0, root.GetProperty("Current").GetProperty("CircularProjectDependencies").GetInt32());
            Assert.True(root.GetProperty("Current").GetProperty("IlCfgMetrics").GetProperty("AnalyzedIlMethods").GetInt32() > 10_000);

            string markdown = File.ReadAllText(markdownPath, Encoding.UTF8);
            Assert.Contains("| Metric | Baseline (3d6ed7d) | Current | Delta |", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow physical lines", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow partials", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow fields (total, incl. const/event)", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow fields (non-const, non-event)", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow max method lines", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow CC sum", markdown, StringComparison.Ordinal);
            Assert.Contains("MainWindow avg CC", markdown, StringComparison.Ordinal);
            Assert.Contains("Avg CC per method", markdown, StringComparison.Ordinal);
            Assert.Contains("Raw CC > 30", markdown, StringComparison.Ordinal);
            Assert.Contains("App CC > 100", markdown, StringComparison.Ordinal);
            Assert.Contains("Declared test methods", markdown, StringComparison.Ordinal);
            Assert.Contains("## Compiled IL CFG Cyclomatic Complexity (Mono.Cecil)", markdown, StringComparison.Ordinal);
            Assert.Contains("Exception Categories", markdown, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    public static ComplexityExceptionCategory ClassifyComplexityCategory(
        string? relativeFilePath,
        string? typeFullName,
        string? methodName)
    {
        string normalizedPath = (relativeFilePath ?? string.Empty).Replace('\\', '/');
        string fileName = Path.GetFileName(normalizedPath);
        string typeName = ExtractSimpleTypeName(typeFullName);
        string fullType = typeFullName ?? string.Empty;

        if (fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || IsGeneratedXamlSymbol(fullType, methodName))
        {
            return ComplexityExceptionCategory.GeneratedCode;
        }

        if (typeName.StartsWith("MainWindow", StringComparison.Ordinal)
            || fileName.StartsWith("MainWindow", StringComparison.OrdinalIgnoreCase)
            || typeName.EndsWith("Coordinator", StringComparison.Ordinal)
            || typeName.EndsWith("ViewModel", StringComparison.Ordinal))
        {
            return ComplexityExceptionCategory.None;
        }

        if (IsNativeInterop(fileName, typeName, fullType))
        {
            return ComplexityExceptionCategory.NativeInterop;
        }

        if (IsDataTable(fileName, typeName))
        {
            return ComplexityExceptionCategory.DataTable;
        }

        if (IsFormatDefinition(fileName, typeName))
        {
            return ComplexityExceptionCategory.FormatDefinition;
        }

        if (IsPerformanceCriticalHotPath(fileName, typeName))
        {
            return ComplexityExceptionCategory.PerformanceCriticalHotPath;
        }

        if (IsSpecializedParser(fileName, typeName))
        {
            return ComplexityExceptionCategory.SpecializedParser;
        }

        if (IsMathIntensive(fileName, typeName))
        {
            return ComplexityExceptionCategory.MathIntensive;
        }

        if (IsLowLevelGraphics(normalizedPath, fileName, typeName, fullType))
        {
            return ComplexityExceptionCategory.LowLevelGraphics;
        }

        return ComplexityExceptionCategory.None;
    }

    internal static bool IsGeneratedXamlSymbol(string fullType, string? methodName)
    {
        if (fullType.StartsWith("CompiledAvaloniaXaml", StringComparison.Ordinal)
            || fullType.Contains("XamlIl", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrEmpty(methodName))
        {
            return false;
        }

        return string.Equals(methodName, "InitializeComponent", StringComparison.Ordinal)
               || methodName.StartsWith("!XamlIl", StringComparison.Ordinal)
               || methodName.Contains("!XamlIlPopulate", StringComparison.Ordinal)
               || methodName.Contains("XamlIlPopulateTrampoline", StringComparison.Ordinal)
               || methodName.StartsWith("!Create__", StringComparison.Ordinal);
    }

    internal static int CountPhysicalLines(string sourceText)
    {
        if (sourceText.Length == 0)
        {
            return 0;
        }

        int lines = 1;
        for (int i = 0; i < sourceText.Length; i++)
        {
            if (sourceText[i] == '\r')
            {
                lines++;
                if (i + 1 < sourceText.Length && sourceText[i + 1] == '\n')
                {
                    i++;
                }
            }
            else if (sourceText[i] == '\n')
            {
                lines++;
            }
        }

        if (sourceText[^1] is '\n' or '\r')
        {
            lines--;
        }

        return lines;
    }

    internal static bool IsPrioritizedComponent(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        return normalized.StartsWith("AssetStudio.Avalonia/MainWindow", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.Avalonia/Services/Lifecycle/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.Avalonia/Services/Preview/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.Avalonia/Services/Scene3D/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.Avalonia/Services/Scene3DLoading/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.Avalonia/Services/Export/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("AssetLoading", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("AssetStudio.CLI/", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBuildOutputPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    internal static ScannedSourceFile ScanSourceFile(string relativePath, string sourceText)
    {
        List<SourceToken> tokens = TokenizeCSharp(sourceText);
        var methods = new List<ScannedSourceMethod>();
        var declaredTypes = new List<string>();
        var fieldsByType = new Dictionary<string, (int Total, int NonConstNonEvent)>(StringComparer.Ordinal);
        int totalFields = 0;
        int nonConstNonEventFields = 0;

        int pos = 0;
        ParseScope(
            tokens,
            ref pos,
            relativePath,
            currentNamespace: string.Empty,
            currentTypeFullName: null,
            currentTypeSimpleName: null,
            isTopLevel: true,
            ref totalFields,
            ref nonConstNonEventFields,
            fieldsByType,
            methods,
            declaredTypes);

        return new ScannedSourceFile(totalFields, nonConstNonEventFields, fieldsByType, methods, declaredTypes);
    }

    private static string ResolveMetricsOutputDirectory(string repoRoot, string configuredOutputDir)
        => Path.IsPathRooted(configuredOutputDir)
            ? configuredOutputDir
            : Path.GetFullPath(Path.Combine(repoRoot, configuredOutputDir));

    private static bool IsNativeInterop(string fileName, string typeName, string fullType)
        => string.Equals(typeName, "VulkanApi", StringComparison.Ordinal)
           || fileName.StartsWith("VulkanApi", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("Interop", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("Interop", StringComparison.Ordinal)
           || fileName.Contains("PInvoke", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("PInvoke", StringComparison.Ordinal)
           || fullType.StartsWith("Texture2DDecoder.", StringComparison.Ordinal)
           || fileName.Contains("NativeMethods", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("NativeMethods", StringComparison.Ordinal)
           || fileName.Contains("D3D11Angle", StringComparison.OrdinalIgnoreCase);

    private static bool IsDataTable(string fileName, string typeName)
        => fileName.Contains("CodebookTable", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("CodebookTable", StringComparison.Ordinal)
           || fileName.Contains("LookupTable", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("LookupTable", StringComparison.Ordinal)
           || typeName.EndsWith("Tables", StringComparison.Ordinal)
           || fileName.EndsWith("Tables.cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsFormatDefinition(string fileName, string typeName)
        => string.Equals(fileName, "SerializedType.cs", StringComparison.OrdinalIgnoreCase)
           || string.Equals(typeName, "SerializedType", StringComparison.Ordinal)
           || string.Equals(fileName, "ClassIDType.cs", StringComparison.OrdinalIgnoreCase)
           || string.Equals(typeName, "ClassIDType", StringComparison.Ordinal)
           || fileName.StartsWith("SerializedType", StringComparison.OrdinalIgnoreCase)
           || typeName.StartsWith("TypeTree", StringComparison.Ordinal)
           || fileName.Contains("FormatDefinition", StringComparison.OrdinalIgnoreCase);

    private static bool IsPerformanceCriticalHotPath(string fileName, string typeName)
        => fileName.StartsWith("Scene3DCullingAccelerator", StringComparison.OrdinalIgnoreCase)
           || typeName.StartsWith("Scene3DCullingAccelerator", StringComparison.Ordinal)
           || fileName.Contains("Simd", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("Simd", StringComparison.Ordinal)
           || fileName.Contains("HotPath", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("HotPath", StringComparison.Ordinal)
           || fileName.Contains("Accelerator", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("Accelerator", StringComparison.Ordinal);

    private static bool IsSpecializedParser(string fileName, string typeName)
        => fileName.Contains("Parser", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("Parser", StringComparison.Ordinal)
           || fileName.Contains("BitcodeReader", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("BitcodeReader", StringComparison.Ordinal)
           || fileName.Contains("Gltf2Validator", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("Gltf2StructuralValidator", StringComparison.OrdinalIgnoreCase)
           || typeName.Contains("Gltf2StructuralValidator", StringComparison.Ordinal)
           || fileName.Contains("LzmaEncoder", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("LzmaDecoder", StringComparison.OrdinalIgnoreCase)
           || typeName.StartsWith("SevenZip.", StringComparison.Ordinal)
           || fileName.Contains("Demuxer", StringComparison.OrdinalIgnoreCase);

    private static bool IsMathIntensive(string fileName, string typeName)
        => fileName.StartsWith("HumanoidMuscleDecoder", StringComparison.OrdinalIgnoreCase)
           || typeName.StartsWith("HumanoidMuscleDecoder", StringComparison.Ordinal)
           || fileName.StartsWith("MuscleClipBlobReader", StringComparison.OrdinalIgnoreCase)
           || typeName.StartsWith("MuscleClipBlobReader", StringComparison.Ordinal)
           || fileName.Contains("Matrix", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("Quaternion", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("SphericalHarmonics", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains("Triangulat", StringComparison.OrdinalIgnoreCase);

    private static bool IsLowLevelGraphics(string normalizedPath, string fileName, string typeName, string fullType)
        => string.Equals(fileName, "ShaderPreviewRenderer.cs", StringComparison.OrdinalIgnoreCase)
           || fileName.StartsWith("ShaderPreviewRenderer.Scene", StringComparison.OrdinalIgnoreCase)
           || string.Equals(typeName, "ShaderPreviewRenderer", StringComparison.Ordinal)
           || typeName.StartsWith("ShaderPreviewRenderer.", StringComparison.Ordinal)
           || fullType.Contains(".Services.ShaderPreviewRenderer/", StringComparison.Ordinal)
           || fullType.Contains(".Services.ShaderPreviewRenderer.", StringComparison.Ordinal)
           || normalizedPath.Contains("/Services/Vulkan/", StringComparison.OrdinalIgnoreCase)
           || normalizedPath.Contains("/Services/OpenGl/", StringComparison.OrdinalIgnoreCase)
           || normalizedPath.Contains("/Services/Dxbc/", StringComparison.OrdinalIgnoreCase)
           || normalizedPath.Contains("/Services/Dxil/", StringComparison.OrdinalIgnoreCase)
           || normalizedPath.Contains("/Services/SpirV/", StringComparison.OrdinalIgnoreCase)
           || fullType.Contains(".Services.Vulkan.", StringComparison.Ordinal)
           || fullType.Contains(".Services.OpenGl.", StringComparison.Ordinal)
           || fullType.Contains(".Services.Dxbc.", StringComparison.Ordinal)
           || fullType.Contains(".Services.Dxil.", StringComparison.Ordinal)
           || fullType.Contains(".Services.SpirV.", StringComparison.Ordinal);

    private static string ExtractSimpleTypeName(string? fullTypeName)
    {
        if (string.IsNullOrEmpty(fullTypeName))
        {
            return string.Empty;
        }

        string candidate = fullTypeName;
        int slash = candidate.LastIndexOf('/');
        if (slash >= 0)
        {
            candidate = candidate[(slash + 1)..];
        }
        else
        {
            int lastDot = candidate.LastIndexOf('.');
            if (lastDot >= 0)
            {
                candidate = candidate[(lastDot + 1)..];
            }
        }

        int backtick = candidate.IndexOf('`');
        return backtick >= 0 ? candidate[..backtick] : candidate;
    }

    private static ArchitectureMetricsReport ComputeLiveMetricsReport(string repoRoot, string binaryDirectory)
    {
        var baseline = ArchitectureBaselineSnapshot.RecordedInitialBaseline;

        string avaloniaDir = Path.Combine(repoRoot, "AssetStudio.Avalonia");
        string[] mainWindowFiles = Directory.GetFiles(avaloniaDir, "MainWindow*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int mainWindowPhysicalLines = 0;
        int mainWindowFields = 0;
        int mainWindowNonConstNonEventFields = 0;
        int mainWindowMaxMethodLines = 0;
        int mainWindowMethods = 0;
        int mainWindowCcSum = 0;
        int mainWindowMaxCc = 0;
        string mainWindowMaxCcMethod = string.Empty;

        foreach (string mwFile in mainWindowFiles)
        {
            string sourceText = File.ReadAllText(mwFile);
            mainWindowPhysicalLines += CountPhysicalLines(sourceText);
            string relPath = Path.GetRelativePath(repoRoot, mwFile).Replace('\\', '/');
            ScannedSourceFile scan = ScanSourceFile(relPath, sourceText);
            if (scan.FieldsByType.TryGetValue("AssetStudio.Avalonia.MainWindow", out var mwFields))
            {
                mainWindowFields += mwFields.Total;
                mainWindowNonConstNonEventFields += mwFields.NonConstNonEvent;
            }

            foreach (ScannedSourceMethod method in scan.Methods)
            {
                if (method.ExceptionCategory == ComplexityExceptionCategory.GeneratedCode)
                {
                    continue;
                }

                if (!string.Equals(method.TypeFullName, "AssetStudio.Avalonia.MainWindow", StringComparison.Ordinal))
                {
                    continue;
                }

                mainWindowMethods++;
                mainWindowCcSum += method.CyclomaticComplexity;

                if (method.LineCount > mainWindowMaxMethodLines)
                {
                    mainWindowMaxMethodLines = method.LineCount;
                }

                if (method.CyclomaticComplexity > mainWindowMaxCc)
                {
                    mainWindowMaxCc = method.CyclomaticComplexity;
                    mainWindowMaxCcMethod = $"{relPath}:{method.StartLine} {method.MethodName}";
                }
            }
        }

        double mainWindowAvgCc = mainWindowMethods > 0
            ? Math.Round((double)mainWindowCcSum / mainWindowMethods, 2)
            : 0.0;
        double reductionPercent = (1.0 - (double)mainWindowPhysicalLines / baseline.MainWindowPhysicalLines) * 100.0;

        var categoryCounts = Enum.GetValues<ComplexityExceptionCategory>()
            .ToDictionary(static c => c.ToString(), static _ => 0, StringComparer.Ordinal);

        int rawOver1000 = 0, rawOver500 = 0, rawOver250 = 0, rawOver100 = 0;
        int appOver1000 = 0, appOver500 = 0, appOver250 = 0, appOver100 = 0;
        int rawCcOver30 = 0, rawCcOver50 = 0, rawCcOver100 = 0;
        int appCcOver30 = 0, appCcOver50 = 0, appCcOver100 = 0;
        int analyzedSourceMethods = 0;
        long totalSourceCc = 0;
        int maxSourceRawCc = 0;
        int maxSourceAppCc = 0;
        string maxSourceRawCcMethod = string.Empty;
        string maxSourceAppCcMethod = string.Empty;
        var prioritizedOver1000 = new List<string>();
        var extractedServiceTypeSet = new HashSet<string>(StringComparer.Ordinal);
        var extractedCoordinatorSet = new HashSet<string>(StringComparer.Ordinal);
        var typeToRelativeFilePath = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string project in ShippedProjects)
        {
            string projectDir = Path.Combine(repoRoot, project);
            foreach (string csFile in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutputPath(csFile))
                {
                    continue;
                }

                string relPath = Path.GetRelativePath(repoRoot, csFile).Replace('\\', '/');
                string sourceText = File.ReadAllText(csFile);
                ScannedSourceFile scan = ScanSourceFile(relPath, sourceText);

                foreach (string typeFullName in scan.DeclaredTypeFullNames)
                {
                    if (!typeToRelativeFilePath.ContainsKey(typeFullName))
                    {
                        typeToRelativeFilePath[typeFullName] = relPath;
                    }

                    if (IsAvaloniaExtractedFolder(relPath))
                    {
                        string simpleName = ExtractSimpleTypeName(typeFullName);
                        if (ServiceLikeTypeSuffixes.Any(suffix => simpleName.EndsWith(suffix, StringComparison.Ordinal)))
                        {
                            extractedServiceTypeSet.Add(typeFullName);
                        }

                        if (simpleName.EndsWith("Coordinator", StringComparison.Ordinal))
                        {
                            extractedCoordinatorSet.Add(typeFullName);
                        }
                    }
                }

                foreach (ScannedSourceMethod method in scan.Methods)
                {
                    categoryCounts[method.ExceptionCategory.ToString()]++;
                    if (method.ExceptionCategory == ComplexityExceptionCategory.GeneratedCode)
                    {
                        continue;
                    }

                    bool isApp = method.ExceptionCategory == ComplexityExceptionCategory.None;
                    analyzedSourceMethods++;
                    totalSourceCc += method.CyclomaticComplexity;

                    if (method.CyclomaticComplexity > maxSourceRawCc)
                    {
                        maxSourceRawCc = method.CyclomaticComplexity;
                        maxSourceRawCcMethod = $"{relPath}:{method.StartLine} {method.TypeFullName}.{method.MethodName}";
                    }

                    if (isApp && method.CyclomaticComplexity > maxSourceAppCc)
                    {
                        maxSourceAppCc = method.CyclomaticComplexity;
                        maxSourceAppCcMethod = $"{relPath}:{method.StartLine} {method.TypeFullName}.{method.MethodName}";
                    }

                    if (method.CyclomaticComplexity > 30)
                    {
                        rawCcOver30++;
                        if (isApp)
                        {
                            appCcOver30++;
                        }
                    }

                    if (method.CyclomaticComplexity > 50)
                    {
                        rawCcOver50++;
                        if (isApp)
                        {
                            appCcOver50++;
                        }
                    }

                    if (method.CyclomaticComplexity > 100)
                    {
                        rawCcOver100++;
                        if (isApp)
                        {
                            appCcOver100++;
                        }
                    }

                    if (method.LineCount > 1000)
                    {
                        rawOver1000++;
                        if (isApp)
                        {
                            appOver1000++;
                            if (IsPrioritizedComponent(relPath))
                            {
                                prioritizedOver1000.Add($"{relPath}:{method.StartLine} ({method.LineCount} lines) {method.MethodName}");
                            }
                        }
                    }

                    if (method.LineCount > 500)
                    {
                        rawOver500++;
                        if (isApp)
                        {
                            appOver500++;
                        }
                    }

                    if (method.LineCount > 250)
                    {
                        rawOver250++;
                        if (isApp)
                        {
                            appOver250++;
                        }
                    }

                    if (method.LineCount > 100)
                    {
                        rawOver100++;
                        if (isApp)
                        {
                            appOver100++;
                        }
                    }
                }
            }
        }

        double avgSourceCc = analyzedSourceMethods > 0
            ? Math.Round((double)totalSourceCc / analyzedSourceMethods, 2)
            : 0.0;
        int declaredTests = CountDeclaredTestMethods(Path.Combine(repoRoot, "AssetStudio.Tests"));
        IlCfgMetricsSnapshot ilMetrics = ComputeIlCfgMetrics(binaryDirectory, typeToRelativeFilePath);
        int circularProjectDeps = CountCircularProjectDependencies(repoRoot);

        var current = new ArchitectureMetricsSnapshot(
            MainWindowPhysicalLines: mainWindowPhysicalLines,
            MainWindowPartials: mainWindowFiles.Length,
            MainWindowFields: mainWindowFields,
            MainWindowNonConstNonEventFields: mainWindowNonConstNonEventFields,
            MainWindowMaxMethodLines: mainWindowMaxMethodLines,
            MainWindowLineReductionPercent: Math.Round(reductionPercent, 2),
            MainWindowMethods: mainWindowMethods,
            MainWindowCcSum: mainWindowCcSum,
            MainWindowAvgCc: mainWindowAvgCc,
            MainWindowMaxCc: mainWindowMaxCc,
            MainWindowMaxCcMethod: mainWindowMaxCcMethod,
            ExtractedServiceTypes: extractedServiceTypeSet.Count,
            ExtractedCoordinators: extractedCoordinatorSet.Count,
            AppMethodsOver1000: appOver1000,
            AppMethodsOver500: appOver500,
            AppMethodsOver250: appOver250,
            AppMethodsOver100: appOver100,
            RawMethodsOver1000: rawOver1000,
            RawMethodsOver500: rawOver500,
            RawMethodsOver250: rawOver250,
            RawMethodsOver100: rawOver100,
            AnalyzedSourceMethods: analyzedSourceMethods,
            AvgCcPerMethod: avgSourceCc,
            MaxRawCc: maxSourceRawCc,
            MaxAppCc: maxSourceAppCc,
            MaxRawCcMethod: maxSourceRawCcMethod,
            MaxAppCcMethod: maxSourceAppCcMethod,
            RawCcOver30: rawCcOver30,
            RawCcOver50: rawCcOver50,
            RawCcOver100: rawCcOver100,
            AppCcOver30: appCcOver30,
            AppCcOver50: appCcOver50,
            AppCcOver100: appCcOver100,
            DeclaredTestMethods: declaredTests,
            PrioritizedAppMethodsOver1000: prioritizedOver1000.Count,
            PrioritizedAppMethodsOver1000Details: prioritizedOver1000.ToArray(),
            CircularProjectDependencies: circularProjectDeps,
            ExceptionCategoryCounts: categoryCounts,
            IlCfgMetrics: ilMetrics);

        return new ArchitectureMetricsReport(baseline, current);
    }

    private static bool IsAvaloniaExtractedFolder(string relativePath)
        => relativePath.StartsWith("AssetStudio.Avalonia/Services/", StringComparison.OrdinalIgnoreCase)
           || relativePath.StartsWith("AssetStudio.Avalonia/Composition/", StringComparison.OrdinalIgnoreCase);

    private static IlCfgMetricsSnapshot ComputeIlCfgMetrics(
        string binaryDirectory,
        IReadOnlyDictionary<string, string> typeToRelativeFilePath)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(binaryDirectory);
        var readerParameters = new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false };

        int totalIlMethods = 0;
        int excludedGeneratedMethods = 0;
        long totalCc = 0;
        int maxRawCc = 0;
        int maxAppCc = 0;
        string maxRawCcMethod = string.Empty;
        string maxAppCcMethod = string.Empty;
        int mainWindowMethods = 0;
        int mainWindowCcSum = 0;
        int mainWindowMaxCc = 0;
        string mainWindowMaxCcMethod = string.Empty;

        foreach (string project in ShippedProjects)
        {
            string dllPath = Path.Combine(binaryDirectory, project + ".dll");
            if (!File.Exists(dllPath))
            {
                throw new FileNotFoundException($"Expected compiled assembly not found: '{dllPath}'.");
            }

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
            foreach (TypeDefinition topType in assembly.MainModule.Types)
            {
                if (string.Equals(topType.Name, "<Module>", StringComparison.Ordinal))
                {
                    continue;
                }

                string? topRelPath = ResolveRelativeFilePathForIlType(topType.FullName, typeToRelativeFilePath);

                foreach (TypeDefinition type in EnumerateTypes(topType))
                {
                    bool isTopLevelMainWindow = string.Equals(type.FullName, "AssetStudio.Avalonia.MainWindow", StringComparison.Ordinal);
                    string? typeRelPath = ResolveRelativeFilePathForIlType(type.FullName, typeToRelativeFilePath) ?? topRelPath;

                    foreach (MethodDefinition method in type.Methods)
                    {
                        if (!ShouldIncludeMethodInCc(method))
                        {
                            continue;
                        }

                        ComplexityExceptionCategory category = ClassifyComplexityCategory(typeRelPath, type.FullName, method.Name);
                        if (category == ComplexityExceptionCategory.GeneratedCode)
                        {
                            excludedGeneratedMethods++;
                            continue;
                        }

                        int cc = CalculateIlCyclomaticComplexity(method);
                        totalIlMethods++;
                        totalCc += cc;

                        if (cc > maxRawCc)
                        {
                            maxRawCc = cc;
                            maxRawCcMethod = method.FullName;
                        }

                        if (category == ComplexityExceptionCategory.None && cc > maxAppCc)
                        {
                            maxAppCc = cc;
                            maxAppCcMethod = method.FullName;
                        }

                        if (isTopLevelMainWindow)
                        {
                            mainWindowMethods++;
                            mainWindowCcSum += cc;
                            if (cc > mainWindowMaxCc)
                            {
                                mainWindowMaxCc = cc;
                                mainWindowMaxCcMethod = method.FullName;
                            }
                        }
                    }
                }
            }
        }

        double avgCc = totalIlMethods > 0 ? Math.Round((double)totalCc / totalIlMethods, 2) : 0.0;
        double mainWindowAvgCc = mainWindowMethods > 0 ? Math.Round((double)mainWindowCcSum / mainWindowMethods, 2) : 0.0;

        return new IlCfgMetricsSnapshot(
            AnalyzedIlMethods: totalIlMethods,
            ExcludedGeneratedMethods: excludedGeneratedMethods,
            AvgCcPerMethod: avgCc,
            MaxRawCc: maxRawCc,
            MaxRawCcMethod: maxRawCcMethod,
            MaxAppCc: maxAppCc,
            MaxAppCcMethod: maxAppCcMethod,
            MainWindowMethods: mainWindowMethods,
            MainWindowCcSum: mainWindowCcSum,
            MainWindowAvgCc: mainWindowAvgCc,
            MainWindowMaxCc: mainWindowMaxCc,
            MainWindowMaxCcMethod: mainWindowMaxCcMethod);
    }

    private static string? ResolveRelativeFilePathForIlType(
        string ilFullName,
        IReadOnlyDictionary<string, string> typeToRelativeFilePath)
    {
        if (typeToRelativeFilePath.TryGetValue(ilFullName, out string? exactPath))
        {
            return exactPath;
        }

        string candidate = ilFullName;
        int backtick = candidate.IndexOf('`');
        if (backtick >= 0)
        {
            string withoutArity = candidate[..backtick];
            if (typeToRelativeFilePath.TryGetValue(withoutArity, out string? arityPath))
            {
                return arityPath;
            }
        }

        int slash = candidate.IndexOf('/');
        while (slash >= 0)
        {
            string outer = candidate[..slash];
            int outerBacktick = outer.IndexOf('`');
            if (outerBacktick >= 0)
            {
                outer = outer[..outerBacktick];
            }

            if (typeToRelativeFilePath.TryGetValue(outer, out string? outerPath))
            {
                return outerPath;
            }

            slash = candidate.IndexOf('/', slash + 1);
        }

        return null;
    }

    private static bool ShouldIncludeMethodInCc(MethodDefinition method)
    {
        if (!method.HasBody)
        {
            return false;
        }

        bool isCompilerGenerated = method.CustomAttributes.Any(static a =>
            string.Equals(a.AttributeType.FullName, "System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal));
        if (isCompilerGenerated
            && (method.Name.StartsWith("get_", StringComparison.Ordinal)
                || method.Name.StartsWith("set_", StringComparison.Ordinal)
                || method.Name.StartsWith("add_", StringComparison.Ordinal)
                || method.Name.StartsWith("remove_", StringComparison.Ordinal)))
        {
            return false;
        }

        if (method.IsConstructor && method.Body.Instructions.Count <= 3)
        {
            bool onlyTrivialOps = method.Body.Instructions.All(static ins =>
                ins.OpCode.Code is Code.Ldarg_0 or Code.Call or Code.Nop or Code.Ret);
            if (onlyTrivialOps)
            {
                return false;
            }
        }

        return true;
    }

    private static int CalculateIlCyclomaticComplexity(MethodDefinition method)
    {
        int complexity = 1;

        foreach (Instruction instruction in method.Body.Instructions)
        {
            if (instruction.OpCode.FlowControl != FlowControl.Cond_Branch)
            {
                continue;
            }

            if (instruction.OpCode.Code == Code.Switch && instruction.Operand is Instruction[] targets)
            {
                complexity += targets.Length;
            }
            else
            {
                complexity++;
            }
        }

        foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
        {
            if (handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter)
            {
                complexity++;
            }
        }

        return complexity;
    }

    private static List<SourceToken> TokenizeCSharp(string source)
    {
        var tokens = new List<SourceToken>(Math.Max(16, source.Length / 6));
        var interpolations = new Stack<InterpolationFrame>();
        int line = 1;
        bool atLineStart = true;
        int i = 0;

        while (i < source.Length)
        {
            char ch = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (ch == '\r')
            {
                i++;
                if (i < source.Length && source[i] == '\n')
                {
                    i++;
                }

                line++;
                atLineStart = true;
                continue;
            }

            if (ch == '\n')
            {
                i++;
                line++;
                atLineStart = true;
                continue;
            }

            if (ch is ' ' or '\t' or '\f' or '\v')
            {
                i++;
                continue;
            }

            if (atLineStart && ch == '#')
            {
                while (i < source.Length && source[i] != '\r' && source[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            atLineStart = false;

            if (ch == '/' && next == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\r' && source[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (ch == '/' && next == '*')
            {
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '\r')
                    {
                        i++;
                        if (i < source.Length && source[i] == '\n')
                        {
                            i++;
                        }

                        line++;
                    }
                    else if (source[i] == '\n')
                    {
                        i++;
                        line++;
                    }
                    else if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        i += 2;
                        break;
                    }
                    else
                    {
                        i++;
                    }
                }

                continue;
            }

            if (TryReadStringLiteral(source, ref i, ref line, tokens, interpolations))
            {
                continue;
            }

            if (ch == '\'')
            {
                int startLine = line;
                i++;
                while (i < source.Length)
                {
                    if (source[i] == '\\' && i + 1 < source.Length)
                    {
                        i += 2;
                        continue;
                    }

                    if (source[i] == '\'')
                    {
                        i++;
                        break;
                    }

                    if (source[i] == '\n')
                    {
                        line++;
                    }

                    i++;
                }

                tokens.Add(new SourceToken(TokenKind.Literal, "''", startLine));
                continue;
            }

            if (ch == '@' && (char.IsLetter(next) || next == '_'))
            {
                int start = i;
                int startLine = line;
                i += 2;
                while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new SourceToken(TokenKind.Identifier, source[start..i], startLine));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                int start = i;
                int startLine = line;
                i++;
                while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new SourceToken(TokenKind.Identifier, source[start..i], startLine));
                continue;
            }

            if (char.IsDigit(ch) || (ch == '.' && char.IsDigit(next)))
            {
                int startLine = line;
                i++;
                while (i < source.Length)
                {
                    char c = source[i];
                    if (char.IsLetterOrDigit(c) || c == '_')
                    {
                        i++;
                    }
                    else if ((c == '+' || c == '-') && i > 0 && (source[i - 1] is 'e' or 'E'))
                    {
                        i++;
                    }
                    else if (c == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1]))
                    {
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }

                tokens.Add(new SourceToken(TokenKind.Literal, "0", startLine));
                continue;
            }

            if (interpolations.Count > 0)
            {
                InterpolationFrame frame = interpolations.Peek();
                if (ch == '(')
                {
                    frame.ParenDepth++;
                }
                else if (ch == ')' && frame.ParenDepth > 0)
                {
                    frame.ParenDepth--;
                }
                else if (ch == '[')
                {
                    frame.BracketDepth++;
                }
                else if (ch == ']' && frame.BracketDepth > 0)
                {
                    frame.BracketDepth--;
                }
                else if (ch == '{')
                {
                    frame.BraceDepth++;
                }
                else if (ch == '}')
                {
                    if (frame.BraceDepth > 0)
                    {
                        frame.BraceDepth--;
                    }
                    else
                    {
                        int closeCount = frame.IsRaw ? frame.DollarCount : 1;
                        if (HasConsecutiveChar(source, i, '}', closeCount))
                        {
                            i += closeCount;
                            ContinueInterpolatedString(source, ref i, ref line, interpolations);
                            continue;
                        }
                    }
                }
                else if (ch == ':' && frame.BraceDepth == 0 && frame.ParenDepth == 0 && frame.BracketDepth == 0)
                {
                    i++;
                    int closeCount = frame.IsRaw ? frame.DollarCount : 1;
                    while (i < source.Length && !HasConsecutiveChar(source, i, '}', closeCount))
                    {
                        if (source[i] == '\r')
                        {
                            i++;
                            if (i < source.Length && source[i] == '\n')
                            {
                                i++;
                            }

                            line++;
                        }
                        else if (source[i] == '\n')
                        {
                            i++;
                            line++;
                        }
                        else
                        {
                            i++;
                        }
                    }

                    if (i < source.Length)
                    {
                        i += closeCount;
                        ContinueInterpolatedString(source, ref i, ref line, interpolations);
                    }

                    continue;
                }
            }

            if (i + 2 < source.Length && source[i] == '?' && source[i + 1] == '?' && source[i + 2] == '=')
            {
                tokens.Add(new SourceToken(TokenKind.Symbol, "??=", line));
                i += 3;
                continue;
            }

            if (i + 1 < source.Length)
            {
                string two = source.Substring(i, 2);
                if (two is "??" or "?." or "?[" or "&&" or "||" or "=>" or "::" or "==" or "!="
                    or "<=" or ">=" or "++" or "--" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=")
                {
                    tokens.Add(new SourceToken(TokenKind.Symbol, two, line));
                    i += 2;
                    continue;
                }
            }

            tokens.Add(new SourceToken(TokenKind.Symbol, ch.ToString(), line));
            i++;
        }

        return tokens;
    }

    private static bool TryReadStringLiteral(
        string source,
        ref int i,
        ref int line,
        List<SourceToken> tokens,
        Stack<InterpolationFrame> interpolations)
    {
        int p = i;
        int dollarCount = 0;
        bool isVerbatim = false;

        if (source[p] == '@' && p + 1 < source.Length && source[p + 1] == '$')
        {
            isVerbatim = true;
            dollarCount = 1;
            p += 2;
        }
        else
        {
            while (p < source.Length && source[p] == '$')
            {
                dollarCount++;
                p++;
            }

            if (dollarCount <= 1 && p < source.Length && source[p] == '@')
            {
                isVerbatim = true;
                p++;
            }
        }

        if (p >= source.Length || source[p] != '"')
        {
            return false;
        }

        int quoteCount = 0;
        while (p + quoteCount < source.Length && source[p + quoteCount] == '"')
        {
            quoteCount++;
        }

        int startLine = line;
        if (quoteCount >= 3)
        {
            i = p + quoteCount;
            tokens.Add(new SourceToken(TokenKind.Literal, "\"\"", startLine));
            if (dollarCount > 0)
            {
                interpolations.Push(new InterpolationFrame { IsRaw = true, QuoteCount = quoteCount, DollarCount = dollarCount });
                ContinueInterpolatedString(source, ref i, ref line, interpolations);
            }
            else
            {
                SkipRawStringContent(source, ref i, ref line, quoteCount);
            }

            return true;
        }

        if (quoteCount == 2)
        {
            i = p + 2;
            tokens.Add(new SourceToken(TokenKind.Literal, "\"\"", startLine));
            return true;
        }

        i = p + 1;
        tokens.Add(new SourceToken(TokenKind.Literal, "\"\"", startLine));
        if (dollarCount > 0)
        {
            interpolations.Push(new InterpolationFrame { IsRaw = false, IsVerbatim = isVerbatim, DollarCount = 1 });
            ContinueInterpolatedString(source, ref i, ref line, interpolations);
            return true;
        }

        if (isVerbatim)
        {
            while (i < source.Length)
            {
                if (source[i] == '\r')
                {
                    i++;
                    if (i < source.Length && source[i] == '\n')
                    {
                        i++;
                    }

                    line++;
                }
                else if (source[i] == '\n')
                {
                    i++;
                    line++;
                }
                else if (source[i] == '"')
                {
                    if (i + 1 < source.Length && source[i + 1] == '"')
                    {
                        i += 2;
                    }
                    else
                    {
                        i++;
                        break;
                    }
                }
                else
                {
                    i++;
                }
            }
        }
        else
        {
            while (i < source.Length)
            {
                if (source[i] == '\\' && i + 1 < source.Length)
                {
                    i += 2;
                    continue;
                }

                if (source[i] == '"')
                {
                    i++;
                    break;
                }

                if (source[i] == '\r' || source[i] == '\n')
                {
                    break;
                }

                i++;
            }
        }

        return true;
    }

    private static void SkipRawStringContent(string source, ref int i, ref int line, int quoteCount)
    {
        while (i < source.Length)
        {
            if (source[i] == '\r')
            {
                i++;
                if (i < source.Length && source[i] == '\n')
                {
                    i++;
                }

                line++;
            }
            else if (source[i] == '\n')
            {
                i++;
                line++;
            }
            else if (source[i] == '"')
            {
                int run = 0;
                while (i + run < source.Length && source[i + run] == '"')
                {
                    run++;
                }

                i += run;
                if (run >= quoteCount)
                {
                    return;
                }
            }
            else
            {
                i++;
            }
        }
    }

    private static void ContinueInterpolatedString(
        string source,
        ref int i,
        ref int line,
        Stack<InterpolationFrame> interpolations)
    {
        if (interpolations.Count == 0)
        {
            return;
        }

        InterpolationFrame frame = interpolations.Peek();
        while (i < source.Length)
        {
            char ch = source[i];
            if (ch == '\r')
            {
                i++;
                if (i < source.Length && source[i] == '\n')
                {
                    i++;
                }

                line++;
                continue;
            }

            if (ch == '\n')
            {
                i++;
                line++;
                continue;
            }

            if (frame.IsRaw)
            {
                if (ch == '"')
                {
                    int run = 0;
                    while (i + run < source.Length && source[i + run] == '"')
                    {
                        run++;
                    }

                    i += run;
                    if (run >= frame.QuoteCount)
                    {
                        interpolations.Pop();
                        return;
                    }

                    continue;
                }

                if (ch == '{')
                {
                    int run = 0;
                    while (i + run < source.Length && source[i + run] == '{')
                    {
                        run++;
                    }

                    if (run >= frame.DollarCount)
                    {
                        i += run;
                        return;
                    }

                    i += run;
                    continue;
                }

                i++;
                continue;
            }

            if (!frame.IsVerbatim && ch == '\\' && i + 1 < source.Length)
            {
                i += 2;
                continue;
            }

            if (ch == '"')
            {
                if (frame.IsVerbatim && i + 1 < source.Length && source[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }

                i++;
                interpolations.Pop();
                return;
            }

            if (ch == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                i++;
                return;
            }

            if (ch == '}' && i + 1 < source.Length && source[i + 1] == '}')
            {
                i += 2;
                continue;
            }

            i++;
        }

        interpolations.Pop();
    }

    private static bool HasConsecutiveChar(string source, int index, char expected, int count)
    {
        if (index + count > source.Length)
        {
            return false;
        }

        for (int offset = 0; offset < count; offset++)
        {
            if (source[index + offset] != expected)
            {
                return false;
            }
        }

        return true;
    }

    private static void ParseScope(
        List<SourceToken> tokens,
        ref int pos,
        string relativePath,
        string currentNamespace,
        string? currentTypeFullName,
        string? currentTypeSimpleName,
        bool isTopLevel,
        ref int totalFields,
        ref int nonConstNonEventFields,
        Dictionary<string, (int Total, int NonConstNonEvent)> fieldsByType,
        List<ScannedSourceMethod> methods,
        List<string> declaredTypes)
    {
        while (pos < tokens.Count)
        {
            if (!isTopLevel && tokens[pos].Text == "}")
            {
                pos++;
                return;
            }

            while (pos < tokens.Count && tokens[pos].Text == "[")
            {
                SkipBalanced(tokens, ref pos, "[", "]");
            }

            if (pos >= tokens.Count || (!isTopLevel && tokens[pos].Text == "}"))
            {
                continue;
            }

            if (tokens[pos].Text == ";")
            {
                pos++;
                continue;
            }

            if (currentTypeFullName == null)
            {
                if (tokens[pos].Text == "using" || (tokens[pos].Text == "global" && pos + 1 < tokens.Count && tokens[pos + 1].Text == "using"))
                {
                    SkipUntilSemicolon(tokens, ref pos);
                    continue;
                }

                if (tokens[pos].Text == "extern" && pos + 1 < tokens.Count && tokens[pos + 1].Text == "alias")
                {
                    SkipUntilSemicolon(tokens, ref pos);
                    continue;
                }

                if (tokens[pos].Text == "namespace")
                {
                    pos++;
                    var nsBuilder = new StringBuilder();
                    while (pos < tokens.Count && tokens[pos].Text != ";" && tokens[pos].Text != "{")
                    {
                        nsBuilder.Append(tokens[pos].Text);
                        pos++;
                    }

                    string ns = string.IsNullOrEmpty(currentNamespace)
                        ? nsBuilder.ToString()
                        : currentNamespace + "." + nsBuilder;

                    if (pos < tokens.Count && tokens[pos].Text == ";")
                    {
                        pos++;
                        currentNamespace = ns;
                        continue;
                    }

                    if (pos < tokens.Count && tokens[pos].Text == "{")
                    {
                        pos++;
                        ParseScope(
                            tokens,
                            ref pos,
                            relativePath,
                            ns,
                            currentTypeFullName: null,
                            currentTypeSimpleName: null,
                            isTopLevel: false,
                            ref totalFields,
                            ref nonConstNonEventFields,
                            fieldsByType,
                            methods,
                            declaredTypes);
                        continue;
                    }
                }
            }

            int memberStartLine = tokens[pos].Line;
            bool isConst = false;
            bool isEvent = false;
            bool isOperator = false;

            while (pos < tokens.Count)
            {
                string text = tokens[pos].Text;
                if (MemberModifierKeywords.Contains(text))
                {
                    pos++;
                }
                else if (text == "const")
                {
                    isConst = true;
                    pos++;
                }
                else if (text == "event")
                {
                    isEvent = true;
                    pos++;
                }
                else if (text == "global" && pos + 1 < tokens.Count && tokens[pos + 1].Text == "::")
                {
                    break;
                }
                else
                {
                    break;
                }
            }

            if (pos >= tokens.Count)
            {
                break;
            }

            string head = tokens[pos].Text;
            if (head == "enum")
            {
                SkipEnumDeclaration(tokens, ref pos);
                continue;
            }

            if (head == "delegate")
            {
                SkipUntilSemicolon(tokens, ref pos);
                continue;
            }

            if (head is "class" or "struct" or "interface" or "record")
            {
                pos++;
                if (head == "record" && pos < tokens.Count && tokens[pos].Text is "class" or "struct")
                {
                    pos++;
                }

                if (pos < tokens.Count && tokens[pos].Kind == TokenKind.Identifier)
                {
                    string nestedName = tokens[pos].Text;
                    pos++;
                    string fullName = currentTypeFullName != null
                        ? currentTypeFullName + "/" + nestedName
                        : string.IsNullOrEmpty(currentNamespace)
                            ? nestedName
                            : currentNamespace + "." + nestedName;
                    declaredTypes.Add(fullName);

                    while (pos < tokens.Count && tokens[pos].Text != "{" && tokens[pos].Text != ";")
                    {
                        if (tokens[pos].Text == "(")
                        {
                            SkipBalanced(tokens, ref pos, "(", ")");
                        }
                        else if (tokens[pos].Text == "[")
                        {
                            SkipBalanced(tokens, ref pos, "[", "]");
                        }
                        else
                        {
                            pos++;
                        }
                    }

                    if (pos < tokens.Count && tokens[pos].Text == "{")
                    {
                        pos++;
                        ParseScope(
                            tokens,
                            ref pos,
                            relativePath,
                            currentNamespace,
                            fullName,
                            nestedName,
                            isTopLevel: false,
                            ref totalFields,
                            ref nonConstNonEventFields,
                            fieldsByType,
                            methods,
                            declaredTypes);
                    }
                    else if (pos < tokens.Count && tokens[pos].Text == ";")
                    {
                        pos++;
                    }
                }
                else
                {
                    SkipUntilSemicolonOrBlockEnd(tokens, ref pos);
                }

                continue;
            }

            if (currentTypeFullName == null)
            {
                SkipUntilSemicolonOrBlockEnd(tokens, ref pos);
                continue;
            }

            if (head == "{")
            {
                SkipBalanced(tokens, ref pos, "{", "}");
                continue;
            }

            if (head == "~")
            {
                SkipMethodOrMemberAfterHeader(tokens, ref pos);
                continue;
            }

            if (isEvent)
            {
                int scan = pos;
                int depth = 0;
                while (scan < tokens.Count)
                {
                    string t = tokens[scan].Text;
                    if (t is "(" or "[" or "{")
                    {
                        if (t == "{" && depth == 0)
                        {
                            pos = scan;
                            SkipBalanced(tokens, ref pos, "{", "}");
                            break;
                        }

                        depth++;
                    }
                    else if (t is ")" or "]" or "}")
                    {
                        depth--;
                    }
                    else if (t == ";" && depth == 0)
                    {
                        int declarators = CountFieldDeclarators(tokens, pos, scan);
                        totalFields += declarators;
                        AddFieldCount(fieldsByType, currentTypeFullName, declarators, nonConstNonEventDelta: 0);
                        pos = scan + 1;
                        break;
                    }

                    scan++;
                }

                if (scan >= tokens.Count)
                {
                    pos = tokens.Count;
                }

                continue;
            }

            int cursor = pos;
            if (cursor < tokens.Count && tokens[cursor].Text == "(")
            {
                SkipBalanced(tokens, ref cursor, "(", ")");
                while (cursor < tokens.Count && (tokens[cursor].Text == "?" || tokens[cursor].Text == "["))
                {
                    if (tokens[cursor].Text == "[")
                    {
                        SkipBalanced(tokens, ref cursor, "[", "]");
                    }
                    else
                    {
                        cursor++;
                    }
                }
            }

            int paren = 0;
            int bracket = 0;
            int brace = 0;
            int angle = 0;
            bool sawEquals = false;
            int firstParen = -1;
            int semiIndex = -1;
            int openBraceIndex = -1;
            int arrowIndex = -1;

            while (cursor < tokens.Count)
            {
                string t = tokens[cursor].Text;
                if (t == "operator" && paren == 0 && bracket == 0 && brace == 0)
                {
                    isOperator = true;
                }

                if (t == "(")
                {
                    if (paren == 0 && bracket == 0 && brace == 0 && angle == 0 && !sawEquals && firstParen < 0)
                    {
                        firstParen = cursor;
                    }

                    paren++;
                }
                else if (t == ")")
                {
                    if (paren > 0)
                    {
                        paren--;
                    }
                }
                else if (t == "[")
                {
                    bracket++;
                }
                else if (t == "]")
                {
                    if (bracket > 0)
                    {
                        bracket--;
                    }
                }
                else if (t == "{")
                {
                    if (paren == 0 && bracket == 0 && brace == 0 && !sawEquals)
                    {
                        openBraceIndex = cursor;
                        break;
                    }

                    brace++;
                }
                else if (t == "}")
                {
                    if (brace > 0)
                    {
                        brace--;
                    }
                    else if (paren == 0 && bracket == 0)
                    {
                        break;
                    }
                }
                else if (paren == 0 && bracket == 0 && brace == 0)
                {
                    if (t == "<" && !sawEquals)
                    {
                        angle++;
                    }
                    else if (t == ">" && !sawEquals && angle > 0)
                    {
                        angle--;
                    }
                    else if (angle == 0)
                    {
                        if (t == "=" && !sawEquals && firstParen < 0)
                        {
                            sawEquals = true;
                        }
                        else if (t == "=>" && !sawEquals)
                        {
                            arrowIndex = cursor;
                            break;
                        }
                        else if (t == ";")
                        {
                            semiIndex = cursor;
                            break;
                        }
                    }
                }

                cursor++;
            }

            if (semiIndex >= 0 && firstParen < 0)
            {
                int declarators = CountFieldDeclarators(tokens, pos, semiIndex);
                totalFields += declarators;
                int nonConstNonEventDelta = isConst ? 0 : declarators;
                nonConstNonEventFields += nonConstNonEventDelta;
                AddFieldCount(fieldsByType, currentTypeFullName, declarators, nonConstNonEventDelta);

                pos = semiIndex + 1;
                continue;
            }

            if (openBraceIndex >= 0 && firstParen < 0)
            {
                pos = openBraceIndex;
                SkipBalanced(tokens, ref pos, "{", "}");
                if (pos < tokens.Count && tokens[pos].Text == "=")
                {
                    SkipUntilSemicolon(tokens, ref pos);
                }

                continue;
            }

            if (arrowIndex >= 0 && firstParen < 0)
            {
                pos = arrowIndex + 1;
                SkipUntilSemicolon(tokens, ref pos);
                continue;
            }

            if (firstParen >= 0 && openBraceIndex >= 0)
            {
                string? methodName = ExtractMethodNameBeforeParen(tokens, pos, firstParen, currentTypeSimpleName, isOperator);
                int bodyStart = openBraceIndex + 1;
                pos = openBraceIndex;
                SkipBalanced(tokens, ref pos, "{", "}");
                int bodyEndExclusive = pos - 1;
                if (methodName != null && bodyEndExclusive >= openBraceIndex)
                {
                    int lineCount = tokens[bodyEndExclusive].Line - memberStartLine + 1;
                    int cc = ComputeSourceMcCabeCc(tokens, bodyStart, bodyEndExclusive);
                    ComplexityExceptionCategory category = ClassifyComplexityCategory(relativePath, currentTypeFullName, methodName);
                    methods.Add(new ScannedSourceMethod(relativePath, currentTypeFullName, methodName, memberStartLine, lineCount, cc, category));
                }

                continue;
            }

            if (firstParen >= 0 && arrowIndex >= 0)
            {
                string? methodName = ExtractMethodNameBeforeParen(tokens, pos, firstParen, currentTypeSimpleName, isOperator);
                int bodyStart = arrowIndex + 1;
                pos = bodyStart;
                SkipUntilSemicolon(tokens, ref pos);
                int semiPos = Math.Min(pos - 1, tokens.Count - 1);
                if (methodName != null && semiPos >= arrowIndex)
                {
                    int lineCount = tokens[semiPos].Line - memberStartLine + 1;
                    int cc = ComputeSourceMcCabeCc(tokens, bodyStart, semiPos);
                    ComplexityExceptionCategory category = ClassifyComplexityCategory(relativePath, currentTypeFullName, methodName);
                    methods.Add(new ScannedSourceMethod(relativePath, currentTypeFullName, methodName, memberStartLine, lineCount, cc, category));
                }

                continue;
            }

            if (semiIndex >= 0)
            {
                pos = semiIndex + 1;
                continue;
            }

            pos = Math.Max(pos + 1, cursor);
        }
    }

    private static void AddFieldCount(
        Dictionary<string, (int Total, int NonConstNonEvent)> fieldsByType,
        string typeFullName,
        int totalDelta,
        int nonConstNonEventDelta)
    {
        fieldsByType.TryGetValue(typeFullName, out var existing);
        fieldsByType[typeFullName] = (existing.Total + totalDelta, existing.NonConstNonEvent + nonConstNonEventDelta);
    }

    private static string? ExtractMethodNameBeforeParen(
        List<SourceToken> tokens,
        int memberStart,
        int firstParen,
        string? currentTypeSimpleName,
        bool isOperator)
    {
        if (isOperator || firstParen <= memberStart)
        {
            return null;
        }

        int idx = firstParen - 1;
        if (tokens[idx].Text == ">")
        {
            int angle = 1;
            idx--;
            while (idx >= memberStart && angle > 0)
            {
                if (tokens[idx].Text == ">")
                {
                    angle++;
                }
                else if (tokens[idx].Text == "<")
                {
                    angle--;
                }

                idx--;
            }
        }

        if (idx < memberStart || tokens[idx].Kind != TokenKind.Identifier)
        {
            return null;
        }

        string name = tokens[idx].Text;
        if (string.Equals(name, currentTypeSimpleName, StringComparison.Ordinal)
            || string.Equals(name, "this", StringComparison.Ordinal)
            || string.Equals(name, "implicit", StringComparison.Ordinal)
            || string.Equals(name, "explicit", StringComparison.Ordinal))
        {
            return null;
        }

        if (idx == memberStart)
        {
            return null;
        }

        return name;
    }

    private static int CountFieldDeclarators(List<SourceToken> tokens, int start, int endExclusive)
    {
        int count = 1;
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        int angle = 0;
        bool afterEquals = false;

        for (int i = start; i < endExclusive; i++)
        {
            string t = tokens[i].Text;
            if (t == "(")
            {
                paren++;
            }
            else if (t == ")" && paren > 0)
            {
                paren--;
            }
            else if (t == "[")
            {
                bracket++;
            }
            else if (t == "]" && bracket > 0)
            {
                bracket--;
            }
            else if (t == "{")
            {
                brace++;
            }
            else if (t == "}" && brace > 0)
            {
                brace--;
            }
            else if (paren == 0 && bracket == 0 && brace == 0)
            {
                if (!afterEquals && t == "<")
                {
                    angle++;
                }
                else if (!afterEquals && t == ">" && angle > 0)
                {
                    angle--;
                }
                else if (afterEquals && angle == 0 && t == "<")
                {
                    int probe = i;
                    if (TrySkipGenericArgs(tokens, ref probe, endExclusive))
                    {
                        i = probe - 1;
                    }
                }
                else if (angle == 0)
                {
                    if (t == "=")
                    {
                        afterEquals = true;
                    }
                    else if (t == ",")
                    {
                        count++;
                        afterEquals = false;
                    }
                }
            }
        }

        return count;
    }

    private static int ComputeSourceMcCabeCc(List<SourceToken> tokens, int start, int endExclusive)
    {
        int cc = 1;
        var doFrames = new Stack<DoFrame>();
        var switchFrames = new Stack<SwitchExprFrame>();
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;
        bool switchExprPendingBrace = false;
        bool expectStatementStart = true;

        for (int i = start; i < endExclusive; i++)
        {
            if (expectStatementStart && TrySkipNestedLocalFunction(tokens, ref i, endExclusive))
            {
                expectStatementStart = true;
                continue;
            }

            SourceToken tok = tokens[i];
            string t = tok.Text;

            if (doFrames.Count > 0)
            {
                DoFrame pendingDo = doFrames.Peek();
                if (pendingDo.ExpectBodyStart && pendingDo.BraceDepth == braceDepth)
                {
                    doFrames.Pop();
                    doFrames.Push(pendingDo with
                    {
                        ExpectBodyStart = false,
                        BodyIsBlock = t == "{"
                    });
                }
            }

            if (t == "{")
            {
                braceDepth++;
                if (switchExprPendingBrace)
                {
                    switchFrames.Push(new SwitchExprFrame(braceDepth, InArmValue: false, SawPatternToken: false, IsPlainDiscard: false, PatternCount: 0));
                    switchExprPendingBrace = false;
                }

                expectStatementStart = true;
                continue;
            }

            if (t == "}")
            {
                if (switchFrames.Count > 0 && switchFrames.Peek().BraceDepth == braceDepth)
                {
                    switchFrames.Pop();
                }

                braceDepth = Math.Max(0, braceDepth - 1);
                if (doFrames.Count > 0 && doFrames.Peek().BraceDepth == braceDepth)
                {
                    DoFrame topDo = doFrames.Peek();
                    bool followedByWhile = i + 1 < endExclusive && tokens[i + 1].Text == "while";
                    if (topDo.BodyIsBlock || followedByWhile)
                    {
                        doFrames.Pop();
                        if (followedByWhile)
                        {
                            i++;
                            expectStatementStart = false;
                            continue;
                        }
                    }
                }

                expectStatementStart = true;
                continue;
            }

            if (t == "(")
            {
                parenDepth++;
                expectStatementStart = false;
                continue;
            }

            if (t == ")")
            {
                parenDepth = Math.Max(0, parenDepth - 1);
                expectStatementStart = false;
                continue;
            }

            if (t == "[")
            {
                bracketDepth++;
                expectStatementStart = false;
                continue;
            }

            if (t == "]")
            {
                bracketDepth = Math.Max(0, bracketDepth - 1);
                expectStatementStart = false;
                continue;
            }

            bool atSwitchArmTopLevel = switchFrames.Count > 0
                                       && braceDepth == switchFrames.Peek().BraceDepth
                                       && parenDepth == 0
                                       && bracketDepth == 0;

            if (atSwitchArmTopLevel)
            {
                SwitchExprFrame frame = switchFrames.Pop();
                if (t == ",")
                {
                    switchFrames.Push(new SwitchExprFrame(frame.BraceDepth, InArmValue: false, SawPatternToken: false, IsPlainDiscard: false, PatternCount: 0));
                    expectStatementStart = false;
                    continue;
                }

                if (t == "=>")
                {
                    if (!frame.InArmValue)
                    {
                        if (frame.SawPatternToken && !frame.IsPlainDiscard)
                        {
                            cc++;
                        }

                        switchFrames.Push(new SwitchExprFrame(frame.BraceDepth, InArmValue: true, SawPatternToken: false, IsPlainDiscard: false, PatternCount: 0));
                    }
                    else
                    {
                        switchFrames.Push(frame);
                    }

                    expectStatementStart = false;
                    continue;
                }

                if (!frame.InArmValue)
                {
                    if (!frame.SawPatternToken)
                    {
                        frame = frame with
                        {
                            SawPatternToken = true,
                            PatternCount = 1,
                            IsPlainDiscard = t == "_"
                        };
                    }
                    else
                    {
                        int nextCount = frame.PatternCount + 1;
                        bool stillPlainDiscard = frame.IsPlainDiscard
                                                 && nextCount == 2
                                                 && tokens[i - 1].Text == "var"
                                                 && t == "_";
                        frame = frame with
                        {
                            PatternCount = nextCount,
                            IsPlainDiscard = stillPlainDiscard
                        };
                    }
                }

                switchFrames.Push(frame);
            }

            if (t == ";")
            {
                if (parenDepth == 0
                    && bracketDepth == 0
                    && doFrames.Count > 0
                    && doFrames.Peek().BraceDepth == braceDepth
                    && !doFrames.Peek().BodyIsBlock
                    && i + 1 < endExclusive
                    && tokens[i + 1].Text == "while")
                {
                    doFrames.Pop();
                    i++;
                    expectStatementStart = false;
                    continue;
                }

                expectStatementStart = true;
                continue;
            }

            expectStatementStart = t == ":";

            if (tok.Kind == TokenKind.Identifier)
            {
                switch (t)
                {
                    case "if":
                    case "while":
                    case "for":
                    case "foreach":
                    case "case":
                    case "catch":
                        cc++;
                        break;
                    case "do":
                        cc++;
                        doFrames.Push(new DoFrame(braceDepth, ExpectBodyStart: true, BodyIsBlock: false));
                        break;
                    case "switch":
                        if (i + 1 < endExclusive && tokens[i + 1].Text == "{")
                        {
                            switchExprPendingBrace = true;
                        }

                        break;
                }
            }
            else if (tok.Kind == TokenKind.Symbol)
            {
                if (t is "&&" or "||" or "??" or "??=")
                {
                    cc++;
                }
                else if (t == "?" && IsTernaryQuestionMark(tokens, i, start, endExclusive))
                {
                    cc++;
                }
            }
        }

        return cc;
    }

    private static bool TrySkipNestedLocalFunction(List<SourceToken> tokens, ref int index, int endExclusive)
    {
        int p = index;
        while (p < endExclusive && tokens[p].Text is "static" or "async" or "unsafe" or "extern")
        {
            p++;
        }

        if (p >= endExclusive)
        {
            return false;
        }

        string first = tokens[p].Text;
        if (tokens[p].Kind != TokenKind.Identifier && first != "(")
        {
            return false;
        }

        if (tokens[p].Kind == TokenKind.Identifier && LocalFunctionForbiddenReturnKeywords.Contains(first))
        {
            return false;
        }

        int scan = p;
        if (first == "(")
        {
            SkipBalancedBounded(tokens, ref scan, endExclusive, "(", ")");
        }
        else
        {
            scan++;
            while (scan < endExclusive && tokens[scan].Text == ".")
            {
                scan++;
                if (scan < endExclusive && tokens[scan].Kind == TokenKind.Identifier)
                {
                    scan++;
                }
            }

            if (scan < endExclusive && tokens[scan].Text == "<")
            {
                if (!TrySkipGenericArgs(tokens, ref scan, endExclusive))
                {
                    return false;
                }
            }

            while (scan < endExclusive && (tokens[scan].Text == "?" || tokens[scan].Text == "["))
            {
                if (tokens[scan].Text == "[")
                {
                    SkipBalancedBounded(tokens, ref scan, endExclusive, "[", "]");
                }
                else
                {
                    scan++;
                }
            }
        }

        if (scan >= endExclusive || tokens[scan].Kind != TokenKind.Identifier)
        {
            return false;
        }

        string name = tokens[scan].Text;
        if (ControlKeywords.Contains(name))
        {
            return false;
        }

        scan++;
        if (scan < endExclusive && tokens[scan].Text == "<")
        {
            if (!TrySkipGenericArgs(tokens, ref scan, endExclusive))
            {
                return false;
            }
        }

        if (scan >= endExclusive || tokens[scan].Text != "(")
        {
            return false;
        }

        SkipBalancedBounded(tokens, ref scan, endExclusive, "(", ")");
        while (scan < endExclusive && tokens[scan].Text == "where")
        {
            while (scan < endExclusive && tokens[scan].Text != "{" && tokens[scan].Text != "=>" && tokens[scan].Text != ";")
            {
                scan++;
            }
        }

        if (scan >= endExclusive)
        {
            return false;
        }

        if (tokens[scan].Text == "{")
        {
            SkipBalancedBounded(tokens, ref scan, endExclusive, "{", "}");
            index = scan - 1;
            return true;
        }

        if (tokens[scan].Text == "=>")
        {
            scan++;
            int paren = 0;
            int bracket = 0;
            int brace = 0;
            while (scan < endExclusive)
            {
                string t = tokens[scan].Text;
                if (t == "(") paren++;
                else if (t == ")" && paren > 0) paren--;
                else if (t == "[") bracket++;
                else if (t == "]" && bracket > 0) bracket--;
                else if (t == "{") brace++;
                else if (t == "}" && brace > 0) brace--;
                else if (t == ";" && paren == 0 && bracket == 0 && brace == 0)
                {
                    index = scan;
                    return true;
                }

                scan++;
            }
        }

        return false;
    }

    private static bool TrySkipGenericArgs(List<SourceToken> tokens, ref int pos, int endExclusive)
    {
        int scan = pos + 1;
        int angle = 1;
        int paren = 0;
        while (scan < endExclusive && angle > 0)
        {
            string t = tokens[scan].Text;
            if (t == "<")
            {
                angle++;
            }
            else if (t == ">")
            {
                angle--;
            }
            else if (t == "(")
            {
                paren++;
            }
            else if (t == ")")
            {
                if (paren == 0)
                {
                    return false;
                }

                paren--;
            }
            else if (t is ";" or "{" or "}" or "&&" or "||" or "==" or "!=" or "=")
            {
                return false;
            }

            scan++;
        }

        if (angle != 0 || paren != 0)
        {
            return false;
        }

        pos = scan;
        return true;
    }

    private static bool IsTernaryQuestionMark(List<SourceToken> tokens, int index, int start, int endExclusive)
    {
        if (index <= start || index + 1 >= endExclusive)
        {
            return false;
        }

        SourceToken prev = tokens[index - 1];
        if (prev.Kind == TokenKind.Identifier && PrimitiveTypeKeywords.Contains(prev.Text))
        {
            return false;
        }

        string nextText = tokens[index + 1].Text;
        if (nextText is ";" or "," or ")" or "]" or ">" or "=" or "{" or "}" or "?" or ":" or "&" or "|")
        {
            return false;
        }

        int paren = 0;
        int bracket = 0;
        int brace = 0;
        int nestedTernary = 0;

        for (int i = index + 1; i < endExclusive; i++)
        {
            string t = tokens[i].Text;
            if (t == "(")
            {
                paren++;
            }
            else if (t == ")")
            {
                if (paren == 0)
                {
                    return false;
                }

                paren--;
            }
            else if (t == "[")
            {
                bracket++;
            }
            else if (t == "]")
            {
                if (bracket == 0)
                {
                    return false;
                }

                bracket--;
            }
            else if (t == "{")
            {
                brace++;
            }
            else if (t == "}")
            {
                if (brace == 0)
                {
                    return false;
                }

                brace--;
            }
            else if (paren == 0 && bracket == 0 && brace == 0)
            {
                if (t == "?")
                {
                    nestedTernary++;
                }
                else if (t == ":")
                {
                    if (nestedTernary == 0)
                    {
                        return true;
                    }

                    nestedTernary--;
                }
                else if (t is ";" or "," or "=" or "=>")
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static void SkipEnumDeclaration(List<SourceToken> tokens, ref int pos)
    {
        while (pos < tokens.Count && tokens[pos].Text != "{" && tokens[pos].Text != ";")
        {
            pos++;
        }

        if (pos < tokens.Count && tokens[pos].Text == "{")
        {
            SkipBalanced(tokens, ref pos, "{", "}");
        }
        else if (pos < tokens.Count && tokens[pos].Text == ";")
        {
            pos++;
        }
    }

    private static void SkipMethodOrMemberAfterHeader(List<SourceToken> tokens, ref int pos)
    {
        while (pos < tokens.Count)
        {
            string t = tokens[pos].Text;
            if (t == "{")
            {
                SkipBalanced(tokens, ref pos, "{", "}");
                return;
            }

            if (t == ";")
            {
                pos++;
                return;
            }

            if (t == "(")
            {
                SkipBalanced(tokens, ref pos, "(", ")");
            }
            else
            {
                pos++;
            }
        }
    }

    private static void SkipBalanced(List<SourceToken> tokens, ref int pos, string open, string close)
        => SkipBalancedBounded(tokens, ref pos, tokens.Count, open, close);

    private static void SkipBalancedBounded(List<SourceToken> tokens, ref int pos, int endExclusive, string open, string close)
    {
        int depth = 0;
        while (pos < endExclusive)
        {
            string t = tokens[pos].Text;
            pos++;
            if (t == open)
            {
                depth++;
            }
            else if (t == close)
            {
                depth--;
                if (depth == 0)
                {
                    return;
                }
            }
        }
    }

    private static void SkipUntilSemicolon(List<SourceToken> tokens, ref int pos)
    {
        int paren = 0;
        int bracket = 0;
        int brace = 0;
        while (pos < tokens.Count)
        {
            string t = tokens[pos].Text;
            pos++;
            if (t == "(") paren++;
            else if (t == ")" && paren > 0) paren--;
            else if (t == "[") bracket++;
            else if (t == "]" && bracket > 0) bracket--;
            else if (t == "{") brace++;
            else if (t == "}" && brace > 0) brace--;
            else if (t == ";" && paren == 0 && bracket == 0 && brace == 0)
            {
                return;
            }
        }
    }

    private static void SkipUntilSemicolonOrBlockEnd(List<SourceToken> tokens, ref int pos)
    {
        while (pos < tokens.Count)
        {
            string t = tokens[pos].Text;
            if (t == ";")
            {
                pos++;
                return;
            }

            if (t == "{")
            {
                SkipBalanced(tokens, ref pos, "{", "}");
                return;
            }

            pos++;
        }
    }

    private static int CountDeclaredTestMethods(string testsDirectory)
    {
        if (!Directory.Exists(testsDirectory))
        {
            return 0;
        }

        int count = 0;
        foreach (string csFile in Directory.EnumerateFiles(testsDirectory, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildOutputPath(csFile))
            {
                continue;
            }

            foreach (string line in File.ReadLines(csFile))
            {
                if (TestAttributeRegex.IsMatch(line))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static int CountCircularProjectDependencies(string repoRoot)
    {
        string[] allProjectPaths = ShippedProjects
            .Select(p => Path.Combine(repoRoot, p, p + ".csproj"))
            .Concat(new[]
            {
                Path.Combine(repoRoot, "AssetStudio.Tests", "AssetStudio.Tests.csproj"),
                Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "AssetStudio.Fuzzing.csproj")
            })
            .ToArray();

        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string csproj in allProjectPaths)
        {
            string name = Path.GetFileNameWithoutExtension(csproj);
            var doc = XDocument.Load(csproj);
            adjacency[name] = doc.Descendants("ProjectReference")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Select(static s => Path.GetFileNameWithoutExtension(s!.Replace('\\', '/')))
                .ToList();
        }

        return ArchitecturalGovernanceAndLifecycleTests.FindStronglyConnectedCycles(adjacency).Count;
    }

    private static (string JsonPath, string MarkdownPath) WriteMetricsArtifacts(ArchitectureMetricsReport report, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        string jsonPath = Path.Combine(outputDirectory, "architecture-metrics.json");
        string markdownPath = Path.Combine(outputDirectory, "architecture-metrics.md");

        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, jsonOptions), Encoding.UTF8);

        var b = report.Baseline;
        var c = report.Current;
        var il = c.IlCfgMetrics;
        var sb = new StringBuilder();
        sb.AppendLine("# Architecture Complexity Metrics");
        sb.AppendLine();
        sb.AppendLine("Source-level metrics (including source-token McCabe CC) are compared against the Roslyn AST baseline.");
        sb.AppendLine("Compiled IL CFG cyclomatic complexity (Mono.Cecil) is reported separately below without cross-methodology deltas.");
        sb.AppendLine();
        sb.AppendLine($"| Metric | Baseline ({b.BaselineCommit}) | Current | Delta |");
        sb.AppendLine("| --- | ---: | ---: | ---: |");
        AppendRow(sb, "MainWindow physical lines", b.MainWindowPhysicalLines, c.MainWindowPhysicalLines);
        AppendRow(sb, "MainWindow partials", b.MainWindowPartials, c.MainWindowPartials);
        AppendRow(sb, "MainWindow fields (total, incl. const/event)", b.MainWindowFields, c.MainWindowFields);
        AppendRow(sb, "MainWindow fields (non-const, non-event)", b.MainWindowNonConstNonEventFields, c.MainWindowNonConstNonEventFields);
        AppendRow(sb, "MainWindow max method lines", b.MainWindowMaxMethodLines, c.MainWindowMaxMethodLines);
        AppendRow(sb, "MainWindow CC sum", b.MainWindowCcSum, c.MainWindowCcSum);
        AppendDoubleRow(sb, "MainWindow avg CC", b.MainWindowAvgCc, c.MainWindowAvgCc);
        AppendRow(sb, "MainWindow max CC", b.MainWindowMaxCc, c.MainWindowMaxCc);
        AppendRow(sb, "Extracted service types", b.ExtractedServiceTypes, c.ExtractedServiceTypes);
        AppendRow(sb, "Extracted coordinators", b.ExtractedCoordinators, c.ExtractedCoordinators);
        AppendRow(sb, "App methods > 1000 lines", b.AppMethodsOver1000, c.AppMethodsOver1000);
        AppendRow(sb, "App methods > 500 lines", b.AppMethodsOver500, c.AppMethodsOver500);
        AppendRow(sb, "App methods > 250 lines", b.AppMethodsOver250, c.AppMethodsOver250);
        AppendRow(sb, "App methods > 100 lines", b.AppMethodsOver100, c.AppMethodsOver100);
        AppendRow(sb, "Raw methods > 1000 lines", b.RawMethodsOver1000, c.RawMethodsOver1000);
        AppendRow(sb, "Raw methods > 500 lines", b.RawMethodsOver500, c.RawMethodsOver500);
        AppendRow(sb, "Raw methods > 250 lines", b.RawMethodsOver250, c.RawMethodsOver250);
        AppendRow(sb, "Raw methods > 100 lines", b.RawMethodsOver100, c.RawMethodsOver100);
        AppendDoubleRow(sb, "Avg CC per method", b.AvgCcPerMethod, c.AvgCcPerMethod);
        AppendRow(sb, "Max raw CC", b.MaxRawCc, c.MaxRawCc);
        AppendRow(sb, "Max app CC", b.MaxAppCc, c.MaxAppCc);
        AppendRow(sb, "Raw CC > 30", b.RawCcOver30, c.RawCcOver30);
        AppendRow(sb, "Raw CC > 50", b.RawCcOver50, c.RawCcOver50);
        AppendRow(sb, "Raw CC > 100", b.RawCcOver100, c.RawCcOver100);
        AppendRow(sb, "App CC > 30", b.AppCcOver30, c.AppCcOver30);
        AppendRow(sb, "App CC > 50", b.AppCcOver50, c.AppCcOver50);
        AppendRow(sb, "App CC > 100", b.AppCcOver100, c.AppCcOver100);
        AppendRow(sb, "Declared test methods", b.DeclaredTestMethods, c.DeclaredTestMethods);
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| MainWindow line reduction | 0.00% | {c.MainWindowLineReductionPercent:F2}% | +{c.MainWindowLineReductionPercent:F2}% |"));
        AppendRow(sb, "Circular project dependencies", 0, c.CircularProjectDependencies);
        sb.AppendLine();
        sb.AppendLine("## Compiled IL CFG Cyclomatic Complexity (Mono.Cecil)");
        sb.AppendLine();
        sb.AppendLine("No baseline delta is shown because the recorded baseline uses Roslyn AST McCabe CC rather than IL CFG branch counts.");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value | Detail |");
        sb.AppendLine("| --- | ---: | --- |");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Analyzed IL methods (excl. GeneratedCode) | {il.AnalyzedIlMethods} | {il.ExcludedGeneratedMethods} generated methods excluded |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Avg IL CFG CC per method | {il.AvgCcPerMethod:F2} | Across shipped assemblies |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Max raw IL CFG CC | {il.MaxRawCc} | `{il.MaxRawCcMethod}` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Max app IL CFG CC | {il.MaxAppCc} | `{il.MaxAppCcMethod}` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| MainWindow non-generated IL methods | {il.MainWindowMethods} | Top-level `MainWindow` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| MainWindow non-generated IL CC sum | {il.MainWindowCcSum} | Top-level `MainWindow` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| MainWindow non-generated IL avg CC | {il.MainWindowAvgCc:F2} | Top-level `MainWindow` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| MainWindow non-generated IL max CC | {il.MainWindowMaxCc} | `{il.MainWindowMaxCcMethod}` |"));
        sb.AppendLine();
        sb.AppendLine("## Exception Categories (Source Methods)");
        sb.AppendLine();
        sb.AppendLine("Compiled IL-only generated XAML methods are counted under `IlCfgMetrics.ExcludedGeneratedMethods`.");
        sb.AppendLine();
        sb.AppendLine("| Category | Method Count |");
        sb.AppendLine("| --- | ---: |");
        foreach (var kv in c.ExceptionCategoryCounts.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {kv.Key} | {kv.Value} |"));
        }

        File.WriteAllText(markdownPath, sb.ToString(), Encoding.UTF8);
        return (jsonPath, markdownPath);
    }

    private static void AppendRow(StringBuilder sb, string label, int baselineValue, int currentValue)
    {
        int delta = currentValue - baselineValue;
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {label} | {baselineValue} | {currentValue} | {delta:+#;-#;0} |"));
    }

    private static void AppendDoubleRow(StringBuilder sb, string label, double baselineValue, double currentValue)
    {
        double delta = currentValue - baselineValue;
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {label} | {baselineValue:F2} | {currentValue:F2} | {delta:+0.00;-0.00;0.00} |"));
    }

    private static IEnumerable<TypeDefinition> EnumerateTypes(TypeDefinition root)
    {
        var stack = new Stack<TypeDefinition>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            TypeDefinition current = stack.Pop();
            yield return current;
            foreach (TypeDefinition nested in current.NestedTypes)
            {
                stack.Push(nested);
            }
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }
}
