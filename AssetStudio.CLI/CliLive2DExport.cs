#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using AssetStudio.Live2D;

namespace AssetStudio.CLI;

internal static class CliLive2DExport
{
    internal const string Usage = "export-live2d <path> --output <dir> [--report <json>] [--json | --format text|json]";

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        string? inputPath = null;
        string? outputDir = null;
        string? reportPath = null;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--output" || arg == "-o")
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputDir))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg == "--report")
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out reportPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg == "--json")
            {
                jsonOutput = true;
            }
            else if (arg == "--format")
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? fmt))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase))
                {
                    jsonOutput = true;
                }
                else if (string.Equals(fmt, "text", StringComparison.OrdinalIgnoreCase))
                {
                    jsonOutput = false;
                }
                else
                {
                    return CliRunner.InvalidArg(stderr, $"Unsupported format '{fmt}' for 'export-live2d'. Supported: text, json.");
                }
            }
            else if (!arg.StartsWith("-", StringComparison.Ordinal) && inputPath == null)
            {
                inputPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, Usage);
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputDir))
        {
            return CliRunner.InvalidArg(stderr, Usage);
        }

        var sw = Stopwatch.StartNew();
        string fullInput = string.Empty;
        string fullOutput = string.Empty;

        try
        {
            fullInput = Path.GetFullPath(inputPath);
            fullOutput = Path.GetFullPath(outputDir);
            token.ThrowIfCancellationRequested();

            if (!Directory.Exists(fullInput) && !File.Exists(fullInput))
            {
                sw.Stop();
                string msg = $"Input path not found: '{fullInput}'.";
                stderr.WriteLine(msg);
                var missingReport = BuildTerminalReport(
                    ExportOutcomeStatus.Failed,
                    sw.ElapsedMilliseconds,
                    fullInput,
                    fullOutput,
                    failedCount: 1,
                    cancelledCount: 0,
                    diagnosticCode: "InputNotFound",
                    diagnosticMessage: msg);
                EmitTerminalReport(missingReport, reportPath, jsonOutput, stdout);
                return CliRunner.ExitRuntimeError;
            }

            using var am = CliRunner.CreateHeadlessAssetsManager(useDecompressionCache: false, fullInput, stderr, lazyLoading: false);
            CliRunner.LoadPath(am, fullInput, token);

            var result = Live2DExporter.ExportModels(am.assetsFileList, fullOutput, fullInput, token);
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                result.Report.WriteJson(Path.GetFullPath(reportPath));
            }

            foreach (var diag in result.Report.Diagnostics)
            {
                if (diag.Severity is ExportDiagnosticSeverity.Warning or ExportDiagnosticSeverity.Error)
                {
                    string assetTag = string.IsNullOrWhiteSpace(diag.AssetName) ? string.Empty : $" [{diag.AssetName}]";
                    stderr.WriteLine($"{diag.Severity}: ({diag.Code}){assetTag} {diag.Message}");
                }
            }

            if (jsonOutput)
            {
                stdout.WriteLine(SerializeStructuredJson(result.Report, result.Models));
            }
            else
            {
                stdout.WriteLine($"Live2D export complete: {result.Models.Count} model(s) exported (status: {result.Report.Status}).");
                foreach (var model in result.Models)
                {
                    string versionLabel = model.Moc3Header?.CubismVersionLabel ?? "Unknown MOC3";
                    string missingSuffix = model.MissingComponents.Count > 0
                        ? $" | missing: {string.Join(", ", model.MissingComponents)}"
                        : string.Empty;
                    stdout.WriteLine(
                        $"  - {model.ModelName} ({versionLabel}): {model.TexturePaths.Count} tex, {model.MotionPaths.Count} motion(s), {model.ExpressionPaths.Count} exp{missingSuffix}");
                }
            }

            return MapExitCode(result.Report.Status);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            stderr.WriteLine("Live2D export cancelled.");
            var cancelReport = BuildTerminalReport(
                ExportOutcomeStatus.Cancelled,
                sw.ElapsedMilliseconds,
                fullInput,
                fullOutput,
                failedCount: 0,
                cancelledCount: 1,
                diagnosticCode: "Live2DExportCancelled",
                diagnosticMessage: "Live2D export cancelled.");
            EmitTerminalReport(cancelReport, reportPath, jsonOutput, stdout);
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            sw.Stop();
            string msg = $"Live2D export failed: {ex.Message}";
            stderr.WriteLine(msg);
            var failReport = BuildTerminalReport(
                ExportOutcomeStatus.Failed,
                sw.ElapsedMilliseconds,
                fullInput,
                fullOutput,
                failedCount: 1,
                cancelledCount: 0,
                diagnosticCode: "Live2DExportFailed",
                diagnosticMessage: ex.Message);
            EmitTerminalReport(failReport, reportPath, jsonOutput, stdout);
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int MapExitCode(ExportOutcomeStatus status) => status switch
    {
        ExportOutcomeStatus.Completed => CliRunner.ExitSuccess,
        ExportOutcomeStatus.Partial => CliRunner.ExitPartialFailure,
        ExportOutcomeStatus.Cancelled => CliRunner.ExitCancelled,
        _ => CliRunner.ExitRuntimeError
    };

    private static ExportReport BuildTerminalReport(
        ExportOutcomeStatus status,
        long elapsedMs,
        string inputPath,
        string outputDir,
        int failedCount,
        int cancelledCount,
        string diagnosticCode,
        string diagnosticMessage)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
        return new ExportReport
        {
            Operation = "export-live2d",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = inputPath,
            OutputDirectory = outputDir,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["format"] = "cubism3"
            },
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            Diagnostics = new List<ExportDiagnostic>
            {
                new()
                {
                    Severity = status == ExportOutcomeStatus.Cancelled ? ExportDiagnosticSeverity.Warning : ExportDiagnosticSeverity.Error,
                    Outcome = status == ExportOutcomeStatus.Cancelled ? ExportItemOutcome.Cancelled : ExportItemOutcome.Failed,
                    Code = diagnosticCode,
                    AssetType = "Live2D",
                    Message = diagnosticMessage
                }
            }
        };
    }

    private static void EmitTerminalReport(ExportReport report, string? reportPath, bool jsonOutput, TextWriter stdout)
    {
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            report.WriteJson(Path.GetFullPath(reportPath));
        }

        if (jsonOutput)
        {
            stdout.WriteLine(SerializeStructuredJson(report, Array.Empty<Live2DModelExportSummary>()));
        }
    }

    private static string SerializeStructuredJson(ExportReport report, IReadOnlyList<Live2DModelExportSummary> models)
    {
        var root = JsonSerializer.SerializeToNode(report, ExportReport.JsonOptions)?.AsObject() ?? new JsonObject();
        var modelsArray = new JsonArray();

        foreach (var model in models)
        {
            var modelObj = new JsonObject
            {
                ["modelName"] = model.ModelName,
                ["outputDirectory"] = model.OutputDirectory,
                ["model3JsonPath"] = model.Model3JsonPath,
                ["moc3Path"] = model.Moc3Path,
                ["moc3FormatVersion"] = model.Moc3Header?.FormatVersion ?? 0,
                ["cubismVersionLabel"] = model.Moc3Header?.CubismVersionLabel ?? string.Empty,
                ["isVerifiedVersion"] = model.Moc3Header?.IsVerifiedVersion ?? false,
                ["textureCount"] = model.TexturePaths.Count,
                ["motionCount"] = model.MotionPaths.Count,
                ["expressionCount"] = model.ExpressionPaths.Count,
                ["hasPhysics"] = !string.IsNullOrWhiteSpace(model.PhysicsPath),
                ["hasPose"] = !string.IsNullOrWhiteSpace(model.PosePath),
                ["hasDisplayInfo"] = !string.IsNullOrWhiteSpace(model.DisplayInfoPath),
                ["hasUserData"] = !string.IsNullOrWhiteSpace(model.UserDataPath),
                ["eyeBlinkParameterIds"] = new JsonArray(model.EyeBlinkParameterIds.Select(static id => (JsonNode)JsonValue.Create(id)!).ToArray()),
                ["lipSyncParameterIds"] = new JsonArray(model.LipSyncParameterIds.Select(static id => (JsonNode)JsonValue.Create(id)!).ToArray()),
                ["hitAreas"] = new JsonArray(model.HitAreas.Select(static h => (JsonNode)new JsonObject { ["id"] = h.Id, ["name"] = h.Name }).ToArray()),
                ["missingComponents"] = new JsonArray(model.MissingComponents.Select(static m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                ["warnings"] = new JsonArray(model.Warnings.Select(static w => (JsonNode)JsonValue.Create(w)!).ToArray())
            };

            if (model.Capabilities != null)
            {
                modelObj["capabilities"] = new JsonObject
                {
                    ["cubismGeneration"] = model.Capabilities.CubismGeneration,
                    ["supportsInvertedMasks"] = model.Capabilities.SupportsInvertedMasks,
                    ["supportsMultiplyScreenColor"] = model.Capabilities.SupportsMultiplyScreenColor,
                    ["supportsBlendShapes"] = model.Capabilities.SupportsBlendShapes,
                    ["hasDecodedGeometry"] = model.Capabilities.HasDecodedGeometry,
                    ["parameterCount"] = model.Capabilities.ParameterCount,
                    ["partCount"] = model.Capabilities.PartCount,
                    ["drawableCount"] = model.Capabilities.DrawableCount,
                    ["blendShapeParameterBindingCount"] = model.Capabilities.BlendShapeParameterBindingCount,
                    ["blendShapeDrawableCount"] = model.Capabilities.BlendShapeDrawableCount,
                    ["multiplyColorEntryCount"] = model.Capabilities.MultiplyColorEntryCount,
                    ["screenColorEntryCount"] = model.Capabilities.ScreenColorEntryCount
                };
            }

            modelsArray.Add(modelObj);
        }

        root["models"] = modelsArray;
        return root.ToJsonString(ExportReport.JsonOptions);
    }
}
