#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Diagnostics;
using AssetStudio.UseCases;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SanitizedDiagnosticReportTests : IDisposable
{
    private readonly string _tempDir;

    public SanitizedDiagnosticReportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_SanitizedDiagTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static DiagnosticSanitizationOptions CreateTestOptions(
        string? projectRoot = null,
        IReadOnlyList<string>? extraTokens = null)
    {
        return new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = true,
            RedactPersonalNames = true,
            RedactMachineName = true,
            RedactSecrets = true,
            ProjectRootPath = projectRoot,
            ExtraSensitiveTokens = extraTokens,
            PersonalNames = new[] { "alice" },
            MachineName = "WORKSTATION-42"
        };
    }

    [Theory]
    [InlineData(
        @"Could not find file 'C:\Users\alice\Projects\Demo\level2.assets'.",
        "Could not find file '<PATH>/level2.assets'.")]
    [InlineData(
        @"Failed reading H:\Archive\Packs\sharedassets0.assets while loading",
        "Failed reading <PATH>/sharedassets0.assets while loading")]
    [InlineData(
        "Opening D:/Workspace/Export/scene.glb failed",
        "Opening <PATH>/scene.glb failed")]
    [InlineData(
        @"Access to \\fileserver\share\folder\resources.assets denied",
        "Access to <PATH>/resources.assets denied")]
    [InlineData(
        @"Long path \\?\C:\Users\alice\DeepFolder\data.unity3d truncated",
        "Long path <PATH>/data.unity3d truncated")]
    [InlineData(
        @"Extended UNC \\?\UNC\fileserver\share\dir\bundle.ab failed",
        "Extended UNC <PATH>/bundle.ab failed")]
    [InlineData(
        "Loaded file:///C:/Users/alice/Documents/export/mesh.glb cleanly",
        "Loaded <PATH>/mesh.glb cleanly")]
    [InlineData(
        "Loaded file:///home/alice/demo/globalgamemanagers cleanly",
        "Loaded <PATH>/globalgamemanagers cleanly")]
    [InlineData(
        "Could not open /Users/alice/Library/Application Support/demo/data.assets.",
        "Could not open <PATH>/data.assets.")]
    [InlineData(
        "Could not open /home/alice/demo/data/globalgamemanagers.",
        "Could not open <PATH>/globalgamemanagers.")]
    [InlineData(
        "Reading /mnt/c/Users/alice/demo/sharedassets1.assets failed",
        "Reading <PATH>/sharedassets1.assets failed")]
    public void SanitizeText_RedactsAllAbsolutePathAndUriFormsKeepingSafeBasename(string input, string expected)
    {
        var options = CreateTestOptions();

        string sanitized = DiagnosticReportSanitizer.SanitizeText(input, options, out int redactions);

        Assert.Equal(expected, sanitized);
        Assert.True(redactions >= 1);
        Assert.DoesNotContain("alice", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fileserver", sanitized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SanitizeText_ReplacesProjectRootPathAndIsIdempotent()
    {
        var options = CreateTestOptions(projectRoot: @"C:\Users\alice\Projects\SampleApp");
        string input = string.Join(
            Environment.NewLine,
            @"Root: C:\Users\alice\Projects\SampleApp",
            @"Asset: C:\Users\alice\Projects\SampleApp\Assets\Data\level0.assets",
            @"Uri: file:///C:/Users/alice/Projects/SampleApp/Assets/Prefabs/hero.prefab",
            @"Sibling: C:\Users\alice\Projects\SampleApp2\other.assets");

        string firstPass = DiagnosticReportSanitizer.SanitizeText(input, options, out int count);
        string secondPass = DiagnosticReportSanitizer.SanitizeText(firstPass, options, out int secondCount);

        Assert.Contains("Root: <PROJECT_ROOT>", firstPass, StringComparison.Ordinal);
        Assert.Contains("Asset: <PROJECT_ROOT>/Assets/Data/level0.assets", firstPass, StringComparison.Ordinal);
        Assert.Contains("Uri: <PROJECT_ROOT>/Assets/Prefabs/hero.prefab", firstPass, StringComparison.Ordinal);
        Assert.Contains("Sibling: <PATH>/other.assets", firstPass, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", firstPass, StringComparison.OrdinalIgnoreCase);
        Assert.True(count >= 4);
        Assert.Equal(firstPass, secondPass);
        Assert.Equal(0, secondCount);
    }

    [Fact]
    public void SanitizeText_RedactsMachineNamePersonalNamesAndExtraTokens()
    {
        var options = CreateTestOptions(extraTokens: new[] { "InternalStudioName", "custom/secret/mount" });
        string input = "Host WORKSTATION-42 owned by Alice (aliceCooper stays) using InternalStudioName on custom/secret/mount.";

        string sanitized = DiagnosticReportSanitizer.SanitizeText(input, options, out int count);

        Assert.Equal("Host <machine> owned by <user> (aliceCooper stays) using <REDACTED> on <REDACTED>.", sanitized);
        Assert.Equal(4, count);
    }

    [Fact]
    public void SanitizeText_IgnoresShortNamesAndMachineNames()
    {
        var options = new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = true,
            RedactPersonalNames = true,
            RedactMachineName = true,
            RedactSecrets = true,
            PersonalNames = new[] { "me" },
            MachineName = "PC"
        };

        const string input = "me and PC both loaded successfully";
        string sanitized = DiagnosticReportSanitizer.SanitizeText(input, options, out int count);

        Assert.Equal(input, sanitized);
        Assert.Equal(0, count);
    }

    [Fact]
    public void SanitizeText_RedactsSecretAndDecryptionKeyPatternsWhilePreservingValidJson()
    {
        var options = CreateTestOptions();
        string input = string.Join(
            Environment.NewLine,
            "passphrase=my-super-secret-pass",
            "keyHex: 0123456789ABCDEF0123456789ABCDEF",
            "decryptionKey=rawKey99 xorKey=0x5A aesKey=deadbeef password=hunter2 token=tok_12345 secret=shh_val",
            "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature",
            "Header Bearer myStandaloneToken12345",
            "{\"decryptionKey\": \"abc123\", \"aesKey\": \"ff00ee11\", \"safeField\": \"visible\"}",
            "CancellationToken triggered: Invalid token at offset 0x1F:0x20");

        string sanitized = DiagnosticReportSanitizer.SanitizeText(input, options, out int count);

        Assert.Contains("passphrase=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("keyHex: <REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("decryptionKey=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("xorKey=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("aesKey=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("password=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("token=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("secret=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("Authorization: Bearer <REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("Header Bearer <REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.Contains("{\"decryptionKey\": \"<REDACTED>\", \"aesKey\": \"<REDACTED>\", \"safeField\": \"visible\"}", sanitized, StringComparison.Ordinal);
        Assert.Contains("CancellationToken triggered: Invalid token at offset 0x1F:0x20", sanitized, StringComparison.Ordinal);

        Assert.DoesNotContain("my-super-secret-pass", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("0123456789ABCDEF", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGci", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("myStandaloneToken12345", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", sanitized, StringComparison.Ordinal);
        Assert.True(count >= 12);

        // Verify the JSON line remains parseable valid JSON.
        string jsonLine = "{\"decryptionKey\": \"<REDACTED>\", \"aesKey\": \"<REDACTED>\", \"safeField\": \"visible\"}";
        using var doc = JsonDocument.Parse(jsonLine);
        Assert.Equal("<REDACTED>", doc.RootElement.GetProperty("decryptionKey").GetString());
        Assert.Equal("visible", doc.RootElement.GetProperty("safeField").GetString());
    }

    [Fact]
    public void SanitizeText_PreservesActionableStackTraceAndNonPathDiagnosticText()
    {
        var options = CreateTestOptions();
        string input = string.Join(
            Environment.NewLine,
            "System.IO.InvalidDataException: [AS_READ_TRUNCATED] Unexpected EOF in sharedassets0.assets",
            @"   at Demo.Loader.ReadBlock(Int64 offset) in D:\build\src\Demo Project\Loader.cs:line 42",
            "See https://github.com/owner/repo/issues/12 on 12/09/2026 for relative Assets\\Textures\\stone.png at 0x1F:0x20");

        string sanitized = DiagnosticReportSanitizer.SanitizeText(input, options);

        Assert.Contains("System.IO.InvalidDataException: [AS_READ_TRUNCATED] Unexpected EOF in sharedassets0.assets", sanitized, StringComparison.Ordinal);
        Assert.Contains("   at Demo.Loader.ReadBlock(Int64 offset) in <PATH>/Loader.cs:line 42", sanitized, StringComparison.Ordinal);
        Assert.Contains("See https://github.com/owner/repo/issues/12 on 12/09/2026 for relative Assets\\Textures\\stone.png at 0x1F:0x20", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizePath_HandlesSpacesInStandaloneFilename()
    {
        var options = CreateTestOptions();

        string sanitized = DiagnosticReportSanitizer.SanitizePath(@"C:\Users\alice\Local Builds\My Bundle File.unity3d", options, out int redactions);

        Assert.Equal("<PATH>/My Bundle File.unity3d", sanitized);
        Assert.Equal(1, redactions);
    }

    [Fact]
    public void UseCases_BuildReport_SanitizesEveryFieldByDefault()
    {
        var options = CreateTestOptions(projectRoot: @"C:\Users\alice\Projects\SampleApp");
        var input = new DiagnosticReportInput
        {
            AppVersion = "1.2.3-test",
            OperatingSystem = "Test OS on WORKSTATION-42",
            Architecture = "X64",
            Runtime = ".NET 10.0.0",
            SourceLogFile = @"C:\Users\alice\AppData\Local\AssetStudio\crash.log",
            OmittedErrorCount = 2,
            ActiveSettings = new Dictionary<string, string>
            {
                ["EnablePreview"] = "True",
                ["SelectedTheme"] = "Dark",
                ["decryptionKey"] = "topSecretValue",
                ["ProjectRoot"] = @"C:\Users\alice\Projects\SampleApp"
            },
            ErrorEntries = new[]
            {
                new SanitizedDiagnosticErrorEntry(
                    new DateTimeOffset(2026, 12, 12, 5, 0, 0, TimeSpan.Zero),
                    "Loader",
                    "Error",
                    @"Failed to read C:\Users\alice\Projects\SampleApp\Assets\level0.assets with passphrase=secret!",
                    @"System.IO.IOException: Failed at D:\src\Reader.cs:line 99 on WORKSTATION-42")
            },
            OperationDiagnostics = new[]
            {
                new AssetDiagnostic(
                    AssetDiagnosticCode.ReadTruncated,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Error,
                    @"Truncated block while reading C:\Users\alice\Bundles\b1.ab",
                    FilePath: @"C:\Users\alice\Bundles\b1.ab",
                    ObjectPathId: 1001,
                    AssetType: ClassIDType.Texture2D,
                    EngineVersion: "2022.3.10f1",
                    ByteOffset: 512)
            },
            UnreadableFiles = new[]
            {
                new SanitizedUnreadableFileEntry(
                    @"C:\Users\alice\Projects\SampleApp\Assets\corrupt.bundle",
                    "Damaged or incomplete",
                    AssetDiagnosticCode.DecompressCorrupt,
                    @"LZ4 error in C:\Users\alice\Projects\SampleApp\Assets\corrupt.bundle")
            },
            PluginSummaries = new[]
            {
                new SanitizedPluginSummaryEntry(
                    "sample.decoder",
                    "Sample Decoder",
                    "1.0.0",
                    "ExtensionPackage",
                    "Faulted",
                    false,
                    "EXT_FAULT",
                    @"Could not load C:\Users\alice\Plugins\sample.dll with keyHex: AABBCCDD")
            }
        };

        SanitizedDiagnosticReport report = DiagnosticReportUseCases.BuildReport(input, options);

        Assert.Equal(SanitizedDiagnosticReport.CurrentSchemaVersion, report.SchemaVersion);
        Assert.True(report.IsSanitized);
        Assert.Equal("Test OS on <machine>", report.OperatingSystem);
        Assert.Equal("<PATH>/crash.log", report.SourceLogFile);
        Assert.Equal("<REDACTED>", report.ActiveSettings["decryptionKey"]);
        Assert.Equal("<PROJECT_ROOT>", report.ActiveSettings["ProjectRoot"]);
        Assert.Equal("Dark", report.ActiveSettings["SelectedTheme"]);

        Assert.Single(report.ErrorEntries);
        Assert.Contains("<PROJECT_ROOT>/Assets/level0.assets", report.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.Contains("passphrase=<REDACTED>", report.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.Contains("<PATH>/Reader.cs:line 99 on <machine>", report.ErrorEntries[0].Details!, StringComparison.Ordinal);

        Assert.Single(report.OperationDiagnostics);
        Assert.Equal(AssetDiagnosticCode.ReadTruncated, report.OperationDiagnostics[0].Code);
        Assert.Equal("<PATH>/b1.ab", report.OperationDiagnostics[0].FilePath);

        Assert.Single(report.UnreadableFiles);
        Assert.Equal("<PROJECT_ROOT>/Assets/corrupt.bundle", report.UnreadableFiles[0].FilePath);

        Assert.Single(report.PluginSummaries);
        Assert.Contains("<PATH>/sample.dll", report.PluginSummaries[0].LastFaultMessage!, StringComparison.Ordinal);
        Assert.Contains("keyHex: <REDACTED>", report.PluginSummaries[0].LastFaultMessage!, StringComparison.Ordinal);

        Assert.Equal(1, report.SummaryCounts.ErrorCount);
        Assert.Equal(2, report.SummaryCounts.OmittedErrorCount);
        Assert.Equal(1, report.SummaryCounts.OperationDiagnosticCount);
        Assert.Equal(1, report.SummaryCounts.UnreadableFileCount);
        Assert.Equal(1, report.SummaryCounts.PluginCount);
        Assert.Equal(4, report.SummaryCounts.ActiveSettingCount);
        Assert.True(report.SummaryCounts.RedactionCount > 0);

        string json = report.ToJson();
        Assert.DoesNotContain("alice", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WORKSTATION-42", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("topSecretValue", json, StringComparison.Ordinal);
        Assert.DoesNotContain("AABBCCDD", json, StringComparison.Ordinal);
    }

    [Fact]
    public void UseCases_BuildReportFromLogFile_ParsesCrashBlocksAndBoundsGiantLogs()
    {
        string crashLogPath = Path.Combine(_tempDir, "crash.log");
        var sb = new StringBuilder();
        for (int i = 1; i <= 60; i++)
        {
            sb.AppendLine("AssetStudio Avalonia crash report");
            sb.Append("Created at: 2026-12-12 05:").Append((i % 60).ToString("D2", CultureInfo.InvariantCulture)).AppendLine(":00");
            sb.Append("Dispatcher unhandled exception #").AppendLine(i.ToString(CultureInfo.InvariantCulture));
            sb.Append("System.InvalidOperationException: Failed reading C:\\Users\\alice\\Demo\\bundle_")
                .Append(i.ToString(CultureInfo.InvariantCulture))
                .AppendLine(".ab with passphrase=secretValue123");
            sb.AppendLine(@"   at Demo.Reader.Parse() in D:\src\Demo\Reader.cs:line 77");
            sb.AppendLine(new string('=', 80));
        }

        File.WriteAllText(crashLogPath, sb.ToString(), Encoding.UTF8);

        SanitizedDiagnosticReport report = DiagnosticReportUseCases.BuildReportFromLogFile(
            crashLogPath,
            appVersion: "2.0.0-test",
            sanitization: CreateTestOptions(),
            maxHeadEntries: 5,
            maxTailEntries: 3);

        Assert.True(report.IsSanitized);
        Assert.Equal(8, report.ErrorEntries.Count);
        Assert.Equal(52, report.SummaryCounts.OmittedErrorCount);
        Assert.Equal("Dispatcher unhandled exception #1", report.ErrorEntries[0].Source);
        Assert.Equal("Dispatcher unhandled exception #5", report.ErrorEntries[4].Source);
        Assert.Equal("Dispatcher unhandled exception #58", report.ErrorEntries[5].Source);
        Assert.Equal("Dispatcher unhandled exception #60", report.ErrorEntries[7].Source);
        Assert.Contains("<PATH>/bundle_1.ab", report.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.Contains("passphrase=<REDACTED>", report.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", report.ToJson(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretValue123", report.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public void UseCases_ExportReportToFile_WritesAtomicallyForJsonAndText()
    {
        var input = new DiagnosticReportInput
        {
            AppVersion = "3.0.0-test",
            OperatingSystem = "Test OS",
            Architecture = "X64",
            Runtime = ".NET 10.0.0",
            ActiveSettings = new Dictionary<string, string> { ["EnablePreview"] = "True" },
            ErrorEntries = new[]
            {
                new SanitizedDiagnosticErrorEntry(
                    new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero),
                    "SessionLogger",
                    "Error",
                    @"Failed reading C:\Users\alice\Demo\level0.assets",
                    @"System.IO.IOException: C:\Users\alice\Demo\level0.assets")
            }
        };

        SanitizedDiagnosticReport report = DiagnosticReportUseCases.BuildReport(input, CreateTestOptions());

        string jsonPath = Path.Combine(_tempDir, "nested", "report.json");
        DiagnosticReportExportResult jsonResult = DiagnosticReportUseCases.ExportReportToFile(report, jsonPath, asJson: true);

        Assert.True(File.Exists(jsonPath));
        Assert.Equal(Path.GetFullPath(jsonPath), jsonResult.OutputPath);
        Assert.True(jsonResult.ByteSize > 0);
        Assert.True(jsonResult.IsSanitized);
        Assert.Equal(1, jsonResult.EntryCount);
        Assert.True(jsonResult.RedactionCount > 0);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(jsonPath)!, "*.tmp"));

        SanitizedDiagnosticReport? roundTripped = SanitizedDiagnosticReport.FromJson(File.ReadAllText(jsonPath, Encoding.UTF8));
        Assert.NotNull(roundTripped);
        Assert.Equal(report.AppVersion, roundTripped!.AppVersion);
        Assert.Equal(report.IsSanitized, roundTripped.IsSanitized);
        Assert.Single(roundTripped.ErrorEntries);
        Assert.Contains("<PATH>/level0.assets", roundTripped.ErrorEntries[0].Message, StringComparison.Ordinal);

        string textPath = Path.Combine(_tempDir, "nested", "report.txt");
        DiagnosticReportExportResult textResult = DiagnosticReportUseCases.ExportReportToFile(report, textPath, asJson: false);

        Assert.True(File.Exists(textPath));
        Assert.True(textResult.ByteSize > 0);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(textPath)!, "*.tmp"));
        string textContent = File.ReadAllText(textPath, Encoding.UTF8);
        Assert.Contains("AssetStudio Diagnostic Report", textContent, StringComparison.Ordinal);
        Assert.Contains("<PATH>/level0.assets", textContent, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", textContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CliDiagnosticReportCommands_SanitizesByDefaultAndRespectsIncludeLocalPathsAndStdout()
    {
        string projectRoot = Path.Combine(_tempDir, "SampleProject");
        Directory.CreateDirectory(projectRoot);
        string sampleAssetPath = Path.Combine(projectRoot, "Assets", "level1.assets");

        string inputLog = Path.Combine(_tempDir, "input.log");
        File.WriteAllText(
            inputLog,
            $"2026-12-12 05:30:00 Error reading {sampleAssetPath} with token=cliSecret999 and C:\\Users\\alice\\Other\\data.bin{Environment.NewLine}",
            Encoding.UTF8);

        // 1. Default sanitized JSON export to file.
        string sanitizedOut = Path.Combine(_tempDir, "out-sanitized.json");
        var stdout1 = new StringWriter();
        var stderr1 = new StringWriter();
        bool handled1 = CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--input", inputLog, "--output", sanitizedOut, "--project-root", projectRoot },
            stdout1,
            stderr1,
            CancellationToken.None,
            out int exitCode1);

        Assert.True(handled1);
        Assert.Equal(CliRunner.ExitSuccess, exitCode1);
        Assert.Equal(string.Empty, stderr1.ToString());
        Assert.True(File.Exists(sanitizedOut));

        string sanitizedJson = File.ReadAllText(sanitizedOut, Encoding.UTF8);
        SanitizedDiagnosticReport? parsed1 = SanitizedDiagnosticReport.FromJson(sanitizedJson);
        Assert.NotNull(parsed1);
        Assert.True(parsed1!.IsSanitized);
        Assert.Contains("<PROJECT_ROOT>/Assets/level1.assets", sanitizedJson, StringComparison.Ordinal);
        Assert.Contains("<PATH>/data.bin", sanitizedJson, StringComparison.Ordinal);
        Assert.Contains("token=<REDACTED>", sanitizedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("cliSecret999", sanitizedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", sanitizedJson, StringComparison.OrdinalIgnoreCase);

        // 2. Opt out of local path redaction with --include-local-paths (still redacts secrets).
        string rawOut = Path.Combine(_tempDir, "out-local.json");
        var stdout2 = new StringWriter();
        var stderr2 = new StringWriter();
        bool handled2 = CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--input", inputLog, "--output", rawOut, "--include-local-paths" },
            stdout2,
            stderr2,
            CancellationToken.None,
            out int exitCode2);

        Assert.True(handled2);
        Assert.Equal(CliRunner.ExitSuccess, exitCode2);
        string localJson = File.ReadAllText(rawOut, Encoding.UTF8);
        SanitizedDiagnosticReport? parsed2 = SanitizedDiagnosticReport.FromJson(localJson);
        Assert.NotNull(parsed2);
        Assert.False(parsed2!.IsSanitized);
        Assert.Contains(@"C:\Users\alice\Other\data.bin", parsed2.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.Contains("token=<REDACTED>", parsed2.ErrorEntries[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("cliSecret999", localJson, StringComparison.Ordinal);

        // 3. --stdout with --format text without requiring --output.
        var stdout3 = new StringWriter();
        var stderr3 = new StringWriter();
        bool handled3 = CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--input", inputLog, "--format", "text", "--project-root", projectRoot, "--stdout" },
            stdout3,
            stderr3,
            CancellationToken.None,
            out int exitCode3);

        Assert.True(handled3);
        Assert.Equal(CliRunner.ExitSuccess, exitCode3);
        string textStdout = stdout3.ToString();
        Assert.Contains("AssetStudio Diagnostic Report", textStdout, StringComparison.Ordinal);
        Assert.Contains("<PROJECT_ROOT>/Assets/level1.assets", textStdout, StringComparison.Ordinal);

        // 4. --stdout without --input generates a valid runtime snapshot.
        var stdout4 = new StringWriter();
        var stderr4 = new StringWriter();
        bool handled4 = CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--stdout" },
            stdout4,
            stderr4,
            CancellationToken.None,
            out int exitCode4);

        Assert.True(handled4);
        Assert.Equal(CliRunner.ExitSuccess, exitCode4);
        SanitizedDiagnosticReport? snapshot = SanitizedDiagnosticReport.FromJson(stdout4.ToString());
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.IsSanitized);
    }

    [Fact]
    public void CliDiagnosticReportCommands_HelpUsageAndErrorExitCodes()
    {
        var helpOut = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryPrintCommandHelp("diagnostics-report", helpOut));
        Assert.Contains("diagnostics-report", helpOut.ToString(), StringComparison.Ordinal);
        Assert.False(CliDiagnosticReportCommands.TryPrintCommandHelp("other-command", helpOut));

        var usageOut = new StringWriter();
        CliDiagnosticReportCommands.WriteUsageSummary(usageOut);
        Assert.Contains("--include-local-paths", usageOut.ToString(), StringComparison.Ordinal);

        // --help via TryDispatch returns 0.
        var stdoutHelp = new StringWriter();
        var stderrHelp = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--help" },
            stdoutHelp,
            stderrHelp,
            CancellationToken.None,
            out int helpExit));
        Assert.Equal(CliRunner.ExitSuccess, helpExit);
        Assert.Contains("Usage:", stdoutHelp.ToString(), StringComparison.Ordinal);

        // Missing --output and --stdout returns 2.
        var stdoutErr1 = new StringWriter();
        var stderrErr1 = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            Array.Empty<string>(),
            stdoutErr1,
            stderrErr1,
            CancellationToken.None,
            out int invalidExit1));
        Assert.Equal(CliRunner.ExitInvalidArguments, invalidExit1);
        Assert.Contains("Missing required --output", stderrErr1.ToString(), StringComparison.Ordinal);

        // Invalid --format returns 2.
        var stdoutErr2 = new StringWriter();
        var stderrErr2 = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--stdout", "--format", "xml" },
            stdoutErr2,
            stderrErr2,
            CancellationToken.None,
            out int invalidExit2));
        Assert.Equal(CliRunner.ExitInvalidArguments, invalidExit2);

        // Unknown option returns 2.
        var stdoutErr3 = new StringWriter();
        var stderrErr3 = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--stdout", "--unknown-flag" },
            stdoutErr3,
            stderrErr3,
            CancellationToken.None,
            out int invalidExit3));
        Assert.Equal(CliRunner.ExitInvalidArguments, invalidExit3);

        // Non-existent input log returns 1.
        var stdoutMissing = new StringWriter();
        var stderrMissing = new StringWriter();
        Assert.True(CliDiagnosticReportCommands.TryDispatch(
            "diagnostics-report",
            new[] { "--input", Path.Combine(_tempDir, "missing.log"), "--stdout" },
            stdoutMissing,
            stderrMissing,
            CancellationToken.None,
            out int missingExit));
        Assert.Equal(CliRunner.ExitRuntimeError, missingExit);

        // Unknown command returns false.
        Assert.False(CliDiagnosticReportCommands.TryDispatch(
            "not-diagnostics",
            Array.Empty<string>(),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None,
            out _));
    }

    [Fact]
    public async Task UnexpectedErrorViewModel_SaveSanitizedReportCommandWorksHeadlesslyAndRespectsCheckbox()
    {
        var env = new UnexpectedErrorEnvironment("9.9.9-dev+abc1234", "Test OS 1.0", "X64", ".NET 10.0.0");
        var vm = new UnexpectedErrorViewModel(env, new[] { "alice" });
        vm.AddError(
            new UnexpectedErrorEntry(
                new DateTime(2026, 12, 12, 5, 15, 0, DateTimeKind.Utc),
                "Dispatcher unhandled exception",
                @"System.IO.IOException: Failed reading C:\Users\alice\Private\level2.assets with passphrase=secretPass42"),
            @"C:\Users\alice\AppData\Local\AssetStudio\crash.log");

        // Headless execution with no picker wired must not throw.
        Assert.True(vm.SaveSanitizedReportCommand.CanExecute(null));
        vm.SaveSanitizedReportCommand.Execute(null);
        DiagnosticReportExportResult? noPickerResult = await vm.SaveSanitizedReportAsync();
        Assert.Null(noPickerResult);

        // Save sanitized JSON report (RemovePersonalPaths == true by default).
        string sanitizedPath = Path.Combine(_tempDir, "unexpected-sanitized.json");
        vm.PickSaveReportPathAsync = _ => Task.FromResult<string?>(sanitizedPath);
        DiagnosticReportExportResult? savedSanitized = await vm.SaveSanitizedReportAsync();

        Assert.NotNull(savedSanitized);
        Assert.True(savedSanitized!.IsSanitized);
        Assert.True(vm.HasSaveReportStatus);
        Assert.Contains("Saved sanitized report:", vm.SaveReportStatus, StringComparison.Ordinal);

        string sanitizedJson = File.ReadAllText(sanitizedPath, Encoding.UTF8);
        Assert.Contains("<PATH>/level2.assets", sanitizedJson, StringComparison.Ordinal);
        Assert.Contains("passphrase=<REDACTED>", sanitizedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", sanitizedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretPass42", sanitizedJson, StringComparison.Ordinal);

        // Uncheck RemovePersonalPaths and save plain text report.
        vm.RemovePersonalPaths = false;
        string rawTextPath = Path.Combine(_tempDir, "unexpected-raw.txt");
        vm.PickSaveReportPathAsync = _ => Task.FromResult<string?>(rawTextPath);
        DiagnosticReportExportResult? savedRaw = await vm.SaveSanitizedReportAsync();

        Assert.NotNull(savedRaw);
        Assert.False(savedRaw!.IsSanitized);
        string rawText = File.ReadAllText(rawTextPath, Encoding.UTF8);
        Assert.Contains(@"C:\Users\alice\Private\level2.assets", rawText, StringComparison.Ordinal);
        Assert.Contains("passphrase=<REDACTED>", rawText, StringComparison.Ordinal);
    }
}
