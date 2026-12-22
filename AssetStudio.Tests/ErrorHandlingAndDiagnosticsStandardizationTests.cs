#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.BatchExport;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Extensions;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ErrorHandlingAndDiagnosticsStandardizationTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";

    private static string FixtureBundlePath =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    [Fact]
    public void OutcomeContract_ContainsAllTwelveValuesAndPreservesOriginalSeventeenCodes()
    {
        var expectedOutcomes = new[]
        {
            AssetOutcomeKind.Succeeded,
            AssetOutcomeKind.Partial,
            AssetOutcomeKind.Canceled,
            AssetOutcomeKind.Skipped,
            AssetOutcomeKind.UnsupportedFormat,
            AssetOutcomeKind.MissingDependency,
            AssetOutcomeKind.UnavailableResource,
            AssetOutcomeKind.InvalidData,
            AssetOutcomeKind.ProcessingFailed,
            AssetOutcomeKind.DeviceFailed,
            AssetOutcomeKind.IoFailed,
            AssetOutcomeKind.RecoveryFailed
        };

        var actualOutcomes = Enum.GetValues<AssetOutcomeKind>();
        Assert.Equal(12, actualOutcomes.Length);
        Assert.Equal(expectedOutcomes.OrderBy(static o => o), actualOutcomes.OrderBy(static o => o));

        var originalCodes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(AssetDiagnosticCode.ReadTruncated)] = "AS_READ_TRUNCATED",
            [nameof(AssetDiagnosticCode.ReadFailed)] = "AS_READ_FAILED",
            [nameof(AssetDiagnosticCode.DecompressLimitExceeded)] = "AS_DECOMPRESS_LIMIT_EXCEEDED",
            [nameof(AssetDiagnosticCode.DecompressCorrupt)] = "AS_DECOMPRESS_CORRUPT",
            [nameof(AssetDiagnosticCode.FormatUnsupported)] = "AS_FORMAT_UNSUPPORTED",
            [nameof(AssetDiagnosticCode.VersionIncompatible)] = "AS_VERSION_INCOMPATIBLE",
            [nameof(AssetDiagnosticCode.NestingDepthExceeded)] = "AS_NESTING_DEPTH_EXCEEDED",
            [nameof(AssetDiagnosticCode.NestedVolumeExceeded)] = "AS_NESTED_VOLUME_EXCEEDED",
            [nameof(AssetDiagnosticCode.ObjectBoundsExceeded)] = "AS_OBJECT_BOUNDS_EXCEEDED",
            [nameof(AssetDiagnosticCode.TypeTreeDepthExceeded)] = "AS_TYPETREE_DEPTH_EXCEEDED",
            [nameof(AssetDiagnosticCode.TypeTreeMissing)] = "AS_TYPETREE_MISSING",
            [nameof(AssetDiagnosticCode.ReferenceUnresolved)] = "AS_REFERENCE_UNRESOLVED",
            [nameof(AssetDiagnosticCode.DecodeFailed)] = "AS_DECODE_FAILED",
            [nameof(AssetDiagnosticCode.OperationCanceled)] = "AS_OPERATION_CANCELED",
            [nameof(AssetDiagnosticCode.WriteFailed)] = "AS_WRITE_FAILED",
            [nameof(AssetDiagnosticCode.LimitExceeded)] = "AS_LIMIT_EXCEEDED",
            [nameof(AssetDiagnosticCode.DiskSpaceInsufficient)] = "AS_DISK_SPACE_INSUFFICIENT"
        };

        Assert.Equal(17, originalCodes.Count);
        var allCodes = GetAllAssetDiagnosticCodes();
        Assert.Equal(27, allCodes.Count);
        Assert.All(allCodes.Values, code => Assert.StartsWith("AS_", code, StringComparison.Ordinal));

        foreach (var (fieldName, expectedValue) in originalCodes)
        {
            Assert.True(allCodes.TryGetValue(fieldName, out var actualValue), $"Missing code field '{fieldName}'.");
            Assert.Equal(expectedValue, actualValue);
        }

        Assert.Equal(AssetOutcomeKind.Succeeded, AssetOperationStatus.Succeeded.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Partial, AssetOperationStatus.Partial.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Canceled, AssetOperationStatus.Canceled.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, AssetOperationStatus.UnsupportedFormat.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOperationStatus.Failed.ToOutcomeKind());

        Assert.Equal(AssetOperationStatus.Succeeded, AssetOutcomeKind.Succeeded.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Succeeded, AssetOutcomeKind.Skipped.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Partial, AssetOutcomeKind.Partial.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Canceled, AssetOutcomeKind.Canceled.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.UnsupportedFormat, AssetOutcomeKind.UnsupportedFormat.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.MissingDependency.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.UnavailableResource.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.InvalidData.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.ProcessingFailed.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.DeviceFailed.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.IoFailed.ToOperationStatus());
        Assert.Equal(AssetOperationStatus.Failed, AssetOutcomeKind.RecoveryFailed.ToOperationStatus());
    }

    [Fact]
    public void DiagnosticCodesAndExtensionCodes_MapDeterministicallyToOutcomeKinds()
    {
        var expectedCodeOutcomes = new Dictionary<string, AssetOutcomeKind>(StringComparer.Ordinal)
        {
            [AssetDiagnosticCode.OperationCanceled] = AssetOutcomeKind.Canceled,
            [AssetDiagnosticCode.Skipped] = AssetOutcomeKind.Skipped,
            [AssetDiagnosticCode.FormatUnsupported] = AssetOutcomeKind.UnsupportedFormat,
            [AssetDiagnosticCode.VersionIncompatible] = AssetOutcomeKind.UnsupportedFormat,
            [AssetDiagnosticCode.DependencyMissing] = AssetOutcomeKind.MissingDependency,
            [AssetDiagnosticCode.ReferenceUnresolved] = AssetOutcomeKind.MissingDependency,
            [AssetDiagnosticCode.TypeTreeMissing] = AssetOutcomeKind.MissingDependency,
            [AssetDiagnosticCode.ResourceUnavailable] = AssetOutcomeKind.UnavailableResource,
            [AssetDiagnosticCode.MemoryPressure] = AssetOutcomeKind.UnavailableResource,
            [AssetDiagnosticCode.TimedOut] = AssetOutcomeKind.UnavailableResource,
            [AssetDiagnosticCode.ReadTruncated] = AssetOutcomeKind.InvalidData,
            [AssetDiagnosticCode.DecompressCorrupt] = AssetOutcomeKind.InvalidData,
            [AssetDiagnosticCode.InvalidData] = AssetOutcomeKind.InvalidData,
            [AssetDiagnosticCode.ObjectBoundsExceeded] = AssetOutcomeKind.InvalidData,
            [AssetDiagnosticCode.DecompressLimitExceeded] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.NestingDepthExceeded] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.NestedVolumeExceeded] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.TypeTreeDepthExceeded] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.LimitExceeded] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.DecodeFailed] = AssetOutcomeKind.ProcessingFailed,
            [AssetDiagnosticCode.DeviceFailed] = AssetOutcomeKind.DeviceFailed,
            [AssetDiagnosticCode.DeviceLost] = AssetOutcomeKind.DeviceFailed,
            [AssetDiagnosticCode.ReadFailed] = AssetOutcomeKind.IoFailed,
            [AssetDiagnosticCode.WriteFailed] = AssetOutcomeKind.IoFailed,
            [AssetDiagnosticCode.DiskSpaceInsufficient] = AssetOutcomeKind.IoFailed,
            [AssetDiagnosticCode.PermissionDenied] = AssetOutcomeKind.IoFailed,
            [AssetDiagnosticCode.RecoveryFailed] = AssetOutcomeKind.RecoveryFailed
        };

        var allCodes = GetAllAssetDiagnosticCodes().Values.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(allCodes.Count, expectedCodeOutcomes.Count);
        foreach (var (code, expectedOutcome) in expectedCodeOutcomes)
        {
            Assert.Contains(code, allCodes);
            Assert.Equal(expectedOutcome, AssetOutcomeExtensions.ToOutcomeKind(code));
            Assert.Equal(expectedOutcome, AssetOutcomeExtensions.ToOutcomeKind($"  {code.ToLowerInvariant()}  "));
        }

        Assert.Equal(AssetOutcomeKind.Canceled, AssetOutcomeExtensions.ToOutcomeKind("EXT_CANCELLED"));
        Assert.Equal(AssetOutcomeKind.Canceled, AssetOutcomeExtensions.ToOutcomeKind("EXT_OOP_CANCELLED"));
        Assert.Equal(AssetOutcomeKind.Skipped, AssetOutcomeExtensions.ToOutcomeKind("EXT_DISABLED"));
        Assert.Equal(AssetOutcomeKind.Skipped, AssetOutcomeExtensions.ToOutcomeKind("EXT_CONSENT_REQUIRED"));
        Assert.Equal(AssetOutcomeKind.Skipped, AssetOutcomeExtensions.ToOutcomeKind("EXT_LEGACY_READONLY"));
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, AssetOutcomeExtensions.ToOutcomeKind("EXT_UNSUPPORTED"));
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, AssetOutcomeExtensions.ToOutcomeKind("EXT_API_INCOMPATIBLE"));
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, AssetOutcomeExtensions.ToOutcomeKind("EXT_CONFIG_FUTURE_VERSION"));
        Assert.Equal(AssetOutcomeKind.MissingDependency, AssetOutcomeExtensions.ToOutcomeKind("EXT_MANIFEST_MISSING"));
        Assert.Equal(AssetOutcomeKind.MissingDependency, AssetOutcomeExtensions.ToOutcomeKind("EXT_NOT_FOUND"));
        Assert.Equal(AssetOutcomeKind.MissingDependency, AssetOutcomeExtensions.ToOutcomeKind("EXT_RAW_COMPANION_MISSING"));
        Assert.Equal(AssetOutcomeKind.UnavailableResource, AssetOutcomeExtensions.ToOutcomeKind("EXT_TIMEOUT"));
        Assert.Equal(AssetOutcomeKind.UnavailableResource, AssetOutcomeExtensions.ToOutcomeKind("EXT_OOP_CIRCUIT_OPEN"));
        Assert.Equal(AssetOutcomeKind.UnavailableResource, AssetOutcomeExtensions.ToOutcomeKind("EXT_CAPABILITY_DENIED"));
        Assert.Equal(AssetOutcomeKind.InvalidData, AssetOutcomeExtensions.ToOutcomeKind("EXT_MANIFEST_PARSE"));
        Assert.Equal(AssetOutcomeKind.InvalidData, AssetOutcomeExtensions.ToOutcomeKind("EXT_INTEGRITY_MISMATCH"));
        Assert.Equal(AssetOutcomeKind.InvalidData, AssetOutcomeExtensions.ToOutcomeKind("EXT_UNSAFE_PATH"));
        Assert.Equal(AssetOutcomeKind.IoFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_DISCOVERY_IO"));
        Assert.Equal(AssetOutcomeKind.IoFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_PERMISSION_DENIED"));
        Assert.Equal(AssetOutcomeKind.IoFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_CONFIG_SAVE_FAILED"));
        Assert.Equal(AssetOutcomeKind.RecoveryFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_WRITE_ROLLBACK"));
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_FAILED"));
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOutcomeExtensions.ToOutcomeKind("EXT_OOP_FAULT"));
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOutcomeExtensions.ToOutcomeKind("UNKNOWN_CUSTOM_CODE"));
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOutcomeExtensions.ToOutcomeKind(null));
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, AssetOutcomeExtensions.ToOutcomeKind("   "));
    }

    [Fact]
    public void DiagnosticContractAdapters_RoundTripContractsAndPreserveExportReportJsonV1Schema()
    {
        Assert.Equal(AssetOutcomeKind.Succeeded, ExtensionOperationStatus.Succeeded.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Partial, ExtensionOperationStatus.SucceededWithWarnings.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, ExtensionOperationStatus.Unsupported.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Canceled, ExtensionOperationStatus.Cancelled.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.UnavailableResource, ExtensionOperationStatus.TimedOut.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, ExtensionOperationStatus.Failed.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, ExtensionOperationStatus.Faulted.ToOutcomeKind());

        var extDiag = new ExtensionDiagnostic(
            "EXT_TIMEOUT",
            ExtensionDiagnosticSeverity.Warning,
            "Decoder exceeded budget",
            SourceExtensionId: "ext.sample.decoder",
            Detail: "elapsed=500ms");
        var assetFromExt = extDiag.ToAssetDiagnostic(AssetOperationStage.Decoding);
        Assert.Equal("EXT_TIMEOUT", assetFromExt.Code);
        Assert.Equal(AssetOperationStage.Decoding, assetFromExt.Stage);
        Assert.Equal(AssetDiagnosticSeverity.Warning, assetFromExt.Severity);
        Assert.Contains("[ext.sample.decoder]", assetFromExt.Message, StringComparison.Ordinal);
        Assert.Contains("elapsed=500ms", assetFromExt.Message, StringComparison.Ordinal);

        var coreDiag = new AssetDiagnostic(
            AssetDiagnosticCode.DependencyMissing,
            AssetOperationStage.ReferenceResolution,
            AssetDiagnosticSeverity.Error,
            "Missing companion asset",
            FilePath: "data/sharedassets0.assets",
            ObjectPathId: 42,
            AssetType: ClassIDType.Texture2D,
            EngineVersion: "6000.5.0f1",
            ByteOffset: 128);
        var extFromCore = coreDiag.ToExtensionDiagnostic();
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, extFromCore.Code);
        Assert.Equal(ExtensionDiagnosticSeverity.Error, extFromCore.Severity);
        Assert.Equal("Missing companion asset", extFromCore.Message);
        Assert.Contains("Stage=ReferenceResolution", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("FilePath=data/sharedassets0.assets", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("PathID=42", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("AssetType=Texture2D", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("EngineVersion=6000.5.0f1", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("ByteOffset=128", extFromCore.Detail ?? string.Empty, StringComparison.Ordinal);

        Assert.Equal(AssetOutcomeKind.Succeeded, ExportOutcomeStatus.Completed.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Partial, ExportOutcomeStatus.Partial.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, ExportOutcomeStatus.Failed.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Canceled, ExportOutcomeStatus.Cancelled.ToOutcomeKind());

        Assert.Equal(AssetOutcomeKind.Succeeded, ExportItemOutcome.Exported.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Skipped, ExportItemOutcome.Skipped.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Partial, ExportItemOutcome.Partial.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, ExportItemOutcome.Failed.ToOutcomeKind());
        Assert.Equal(AssetOutcomeKind.Canceled, ExportItemOutcome.Cancelled.ToOutcomeKind());

        var exportDiag = new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Warning,
            Outcome = ExportItemOutcome.Partial,
            Code = AssetDiagnosticCode.ReferenceUnresolved,
            AssetName = "HeroMat",
            AssetType = nameof(ClassIDType.Material),
            SourceFile = "bundles/hero.bundle",
            PathId = 99,
            FieldOrResource = "_MainTex",
            Message = "Unresolved texture reference"
        };
        var assetFromExport = exportDiag.ToAssetDiagnostic(AssetOperationStage.Export);
        Assert.Equal(AssetDiagnosticCode.ReferenceUnresolved, assetFromExport.Code);
        Assert.Equal(AssetDiagnosticSeverity.Warning, assetFromExport.Severity);
        Assert.Equal(ClassIDType.Material, assetFromExport.AssetType);
        Assert.Equal(99, assetFromExport.ObjectPathId);
        Assert.Equal("bundles/hero.bundle", assetFromExport.FilePath);
        Assert.Contains("_MainTex", assetFromExport.Message, StringComparison.Ordinal);

        var canceledFallback = new ExportDiagnostic { Outcome = ExportItemOutcome.Cancelled, Severity = ExportDiagnosticSeverity.Info }.ToAssetDiagnostic();
        Assert.Equal(AssetDiagnosticCode.OperationCanceled, canceledFallback.Code);
        var skippedFallback = new ExportDiagnostic { Outcome = ExportItemOutcome.Skipped, Severity = ExportDiagnosticSeverity.Info }.ToAssetDiagnostic();
        Assert.Equal(AssetDiagnosticCode.Skipped, skippedFallback.Code);
        var failedFallback = new ExportDiagnostic { Outcome = ExportItemOutcome.Failed, Severity = ExportDiagnosticSeverity.Error }.ToAssetDiagnostic();
        Assert.Equal(AssetDiagnosticCode.DecodeFailed, failedFallback.Code);

        var exportFromCore = coreDiag.ToExportDiagnostic(assetName: "HeroTex", outputPath: "out/hero.png");
        Assert.Equal(ExportItemOutcome.Failed, exportFromCore.Outcome);
        Assert.Equal(ExportDiagnosticSeverity.Error, exportFromCore.Severity);
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, exportFromCore.Code);
        Assert.Equal("HeroTex", exportFromCore.AssetName);
        Assert.Equal("Texture2D", exportFromCore.AssetType);
        Assert.Equal("out/hero.png", exportFromCore.FieldOrResource);

        var exportCancelFromCore = new AssetDiagnostic(
            AssetDiagnosticCode.OperationCanceled,
            AssetOperationStage.Export,
            AssetDiagnosticSeverity.Info,
            "Canceled").ToExportDiagnostic();
        Assert.Equal(ExportItemOutcome.Cancelled, exportCancelFromCore.Outcome);

        var exportSkipFromCore = new AssetDiagnostic(
            AssetDiagnosticCode.Skipped,
            AssetOperationStage.Export,
            AssetDiagnosticSeverity.Info,
            "Skipped").ToExportDiagnostic();
        Assert.Equal(ExportItemOutcome.Skipped, exportSkipFromCore.Outcome);

        var exportFromEx = DiagnosticContractAdapters.CreateExportDiagnostic(
            new FileNotFoundException("Missing dependency file"),
            stage: AssetOperationStage.ReferenceResolution,
            contextMessage: "Export failed",
            sourcePath: "bundles/hero.bundle",
            pathId: 7,
            assetName: "Hero",
            assetType: "Material",
            outputPath: "out/hero.json");
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, exportFromEx.Code);
        Assert.Equal(ExportItemOutcome.Failed, exportFromEx.Outcome);
        Assert.Equal(ExportDiagnosticSeverity.Error, exportFromEx.Severity);
        Assert.Contains("Export failed", exportFromEx.Message, StringComparison.Ordinal);

        var canceledExportFromEx = DiagnosticContractAdapters.CreateExportDiagnostic(
            new OperationCanceledException("User stopped export"));
        Assert.Equal(AssetDiagnosticCode.OperationCanceled, canceledExportFromEx.Code);
        Assert.Equal(ExportItemOutcome.Cancelled, canceledExportFromEx.Outcome);

        var report = new ExportReport
        {
            Operation = "batch-export",
            Status = ExportOutcomeStatus.Partial,
            ExporterVersion = "0.26.0",
            InputPath = "input",
            OutputDirectory = "output",
            ExportedCount = 2,
            SkippedCount = 1,
            PartialCount = 1,
            FailedCount = 0,
            CancelledCount = 0,
            Diagnostics = new List<ExportDiagnostic> { exportDiag }
        };

        using var jsonDoc = JsonDocument.Parse(report.ToJson());
        var root = jsonDoc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("batch-export", root.GetProperty("operation").GetString());
        Assert.Equal("Partial", root.GetProperty("status").GetString());
        Assert.Equal(2, root.GetProperty("exportedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
        Assert.Equal(1, root.GetProperty("partialCount").GetInt32());
        Assert.Equal(0, root.GetProperty("failedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("cancelledCount").GetInt32());
        var diagElement = root.GetProperty("diagnostics")[0];
        Assert.Equal("Warning", diagElement.GetProperty("severity").GetString());
        Assert.Equal("Partial", diagElement.GetProperty("outcome").GetString());
        Assert.Equal(AssetDiagnosticCode.ReferenceUnresolved, diagElement.GetProperty("code").GetString());
        Assert.False(diagElement.TryGetProperty("limitKind", out _));
    }

    [Fact]
    public void Classifier_CancellationPrecedesRecoveryAndMixedAggregateDoesNotCancel()
    {
        var canceled = new OperationCanceledException("Canceled explicitly");
        var classifiedCancel = DiagnosticExceptionClassifier.Classify(
            canceled,
            AssetOperationStage.Rendering,
            isRecoveryOperation: true);
        Assert.Equal(AssetOutcomeKind.Canceled, classifiedCancel.OutcomeKind);
        Assert.Equal(AssetOperationStatus.Canceled, classifiedCancel.OperationStatus);
        Assert.Equal(AssetDiagnosticCode.OperationCanceled, classifiedCancel.Code);

        var aggCancel = new AggregateException(
            new AggregateException(new OperationCanceledException("Inner cancel 1")),
            new TaskCanceledException("Inner cancel 2"));
        var classifiedAggCancel = DiagnosticExceptionClassifier.Classify(
            aggCancel,
            AssetOperationStage.Export,
            isRecoveryOperation: true);
        Assert.Equal(AssetOutcomeKind.Canceled, classifiedAggCancel.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.OperationCanceled, classifiedAggCancel.Code);

        var mixedAgg = new AggregateException(
            new OperationCanceledException("One canceled branch"),
            new InvalidOperationException("One failing branch"));
        var classifiedMixed = DiagnosticExceptionClassifier.Classify(mixedAgg, AssetOperationStage.Decoding);
        Assert.NotEqual(AssetOutcomeKind.Canceled, classifiedMixed.OutcomeKind);
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, classifiedMixed.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DecodeFailed, classifiedMixed.Code);

        var innerCause = new IOException("Fallback store unreadable");
        var recoveryEx = new InvalidOperationException("Rollback failed", innerCause);
        var classifiedRecovery = DiagnosticExceptionClassifier.Classify(
            recoveryEx,
            AssetOperationStage.Write,
            isRecoveryOperation: true);
        Assert.Equal(AssetOutcomeKind.RecoveryFailed, classifiedRecovery.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.RecoveryFailed, classifiedRecovery.Code);
        Assert.Contains("InvalidOperationException", classifiedRecovery.ExceptionType, StringComparison.Ordinal);
        Assert.Contains("IOException", classifiedRecovery.InnerExceptionSummary ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Fallback store unreadable", classifiedRecovery.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Classifier_MapsDependencyResourcePermissionAndLoadDiagnosticOverrides()
    {
        var dllNotFound = DiagnosticExceptionClassifier.Classify(new DllNotFoundException("nativecodec.dll"), AssetOperationStage.Decoding);
        Assert.Equal(AssetOutcomeKind.MissingDependency, dllNotFound.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, dllNotFound.Code);

        var badImage = DiagnosticExceptionClassifier.Classify(new BadImageFormatException("Invalid PE header"), AssetOperationStage.Decoding);
        Assert.Equal(AssetOutcomeKind.MissingDependency, badImage.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, badImage.Code);

        var refMissing = DiagnosticExceptionClassifier.Classify(new FileNotFoundException("Companion missing"), AssetOperationStage.ReferenceResolution);
        Assert.Equal(AssetOutcomeKind.MissingDependency, refMissing.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DependencyMissing, refMissing.Code);

        var decodeMissing = DiagnosticExceptionClassifier.Classify(new FileNotFoundException("Stream missing"), AssetOperationStage.Decoding);
        Assert.Equal(AssetOutcomeKind.UnavailableResource, decodeMissing.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.ResourceUnavailable, decodeMissing.Code);

        var readMissingDiag = AssetLoadDiagnostics.FromException(
            new FileNotFoundException("Bundle missing"),
            "bundles/missing.bundle",
            AssetOperationStage.Read);
        Assert.Equal(AssetDiagnosticCode.ReadFailed, readMissingDiag.Code);

        var readGenericInvalidDiag = AssetLoadDiagnostics.FromException(
            new InvalidDataException("Malformed header bytes"),
            "bundles/bad.bundle",
            AssetOperationStage.Read);
        Assert.Equal(AssetDiagnosticCode.ReadFailed, readGenericInvalidDiag.Code);

        var decodeGenericInvalidDiag = AssetLoadDiagnostics.FromException(
            new InvalidDataException("Malformed payload bytes"),
            "bundles/bad.bundle",
            AssetOperationStage.Decoding);
        Assert.Equal(AssetDiagnosticCode.DecodeFailed, decodeGenericInvalidDiag.Code);

        var memPressure = DiagnosticExceptionClassifier.Classify(
            new MemoryPressureException("bundle load", 96, 85),
            AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.UnavailableResource, memPressure.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.MemoryPressure, memPressure.Code);

        var timeout = DiagnosticExceptionClassifier.Classify(new TimeoutException("Timed out"), AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.UnavailableResource, timeout.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.TimedOut, timeout.Code);

        var unauthorized = DiagnosticExceptionClassifier.Classify(new UnauthorizedAccessException("Access denied"), AssetOperationStage.Write);
        Assert.Equal(AssetOutcomeKind.IoFailed, unauthorized.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.PermissionDenied, unauthorized.Code);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), "Write failure")]
    [InlineData(unchecked((int)0x80070027), "Handle write failure")]
    [InlineData(unchecked((int)0x80004005), "SQLite Error 13: 'database or disk is full'.")]
    public void Classifier_DiskFullExceptions_ClassifyAsDiskSpaceInsufficient(int hResult, string message)
    {
        var ioEx = new IOException(message, hResult);
        Assert.True(DiagnosticExceptionClassifier.IsDiskFullException(ioEx));

        var direct = DiagnosticExceptionClassifier.Classify(ioEx, AssetOperationStage.Write);
        Assert.Equal(AssetOutcomeKind.IoFailed, direct.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DiskSpaceInsufficient, direct.Code);

        var wrapped = new AggregateException("Batch failed", new InvalidOperationException("Outer"), ioEx);
        Assert.True(DiagnosticExceptionClassifier.IsDiskFullException(wrapped));

        var classifiedWrapped = DiagnosticExceptionClassifier.Classify(wrapped, AssetOperationStage.Write);
        Assert.Equal(AssetOutcomeKind.IoFailed, classifiedWrapped.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DiskSpaceInsufficient, classifiedWrapped.Code);
    }

    [Fact]
    public void Classifier_DeviceLostExceptions_MatchExactTokensAndRejectFalsePositives()
    {
        var dxgiCodes = new[]
        {
            unchecked((int)0x887A0005),
            unchecked((int)0x887A0006),
            unchecked((int)0x887A0007),
            unchecked((int)0x887A0020)
        };

        foreach (var hr in dxgiCodes)
        {
            var comEx = new COMException("DXGI failure", hr);
            Assert.True(DiagnosticExceptionClassifier.IsDeviceLostException(comEx));
            var classified = DiagnosticExceptionClassifier.Classify(comEx, AssetOperationStage.Rendering);
            Assert.Equal(AssetOutcomeKind.DeviceFailed, classified.OutcomeKind);
            Assert.Equal(AssetDiagnosticCode.DeviceLost, classified.Code);
        }

        var vkNamed = new InvalidOperationException("VK_ERROR_DEVICE_LOST while submitting command buffer");
        Assert.True(DiagnosticExceptionClassifier.IsDeviceLostException(vkNamed));
        Assert.Equal(AssetDiagnosticCode.DeviceLost, DiagnosticExceptionClassifier.Classify(vkNamed, AssetOperationStage.Rendering).Code);

        var vkCode = new InvalidOperationException("Vulkan vkQueueSubmit failed with code (-4).");
        Assert.True(DiagnosticExceptionClassifier.IsDeviceLostException(vkCode));
        Assert.Equal(AssetDiagnosticCode.DeviceLost, DiagnosticExceptionClassifier.Classify(vkCode, AssetOperationStage.Rendering).Code);

        var nonDeviceLostMessages = new[]
        {
            "Vulkan error -40 while parsing cache",
            "VkResult -42 returned from validation query",
            "Vulkan shader-4 failed to compile"
        };

        foreach (var message in nonDeviceLostMessages)
        {
            var ex = new InvalidOperationException(message);
            Assert.False(DiagnosticExceptionClassifier.IsDeviceLostException(ex), $"False positive for: {message}");
            Assert.NotEqual(AssetDiagnosticCode.DeviceLost, DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Rendering).Code);
        }

        Assert.False(DiagnosticExceptionClassifier.IsDiskFullException(new IOException("Transient sharing violation")));
    }

    [Fact]
    public void Classifier_FormatAndInvalidDataAndExceptionChainAndDeduplication()
    {
        var unsupported = DiagnosticExceptionClassifier.Classify(new NotSupportedException("Unsupported container signature"), AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, unsupported.OutcomeKind);
        Assert.Equal(AssetOperationStatus.UnsupportedFormat, unsupported.OperationStatus);
        Assert.Equal(AssetDiagnosticCode.FormatUnsupported, unsupported.Code);

        var incompatibleVersion = DiagnosticExceptionClassifier.Classify(new NotSupportedException("Serialized version 99 is not supported"), AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.UnsupportedFormat, incompatibleVersion.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.VersionIncompatible, incompatibleVersion.Code);

        var unityArchiveVersion = DiagnosticExceptionClassifier.Classify(new NotSupportedException("UnityArchive version is unsupported"), AssetOperationStage.Read);
        Assert.Equal(AssetDiagnosticCode.FormatUnsupported, unityArchiveVersion.Code);

        var eof = DiagnosticExceptionClassifier.Classify(new EndOfStreamException("Reached end of buffer"), AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.InvalidData, eof.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.ReadTruncated, eof.Code);

        var decompressLimit = DiagnosticExceptionClassifier.Classify(new InvalidDataException("LZ4 expansion limit exceeded"), AssetOperationStage.Decompression);
        Assert.Equal(AssetOutcomeKind.ProcessingFailed, decompressLimit.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DecompressLimitExceeded, decompressLimit.Code);

        var decompressCorrupt = DiagnosticExceptionClassifier.Classify(new InvalidDataException("Corrupt block checksum"), AssetOperationStage.Decompression);
        Assert.Equal(AssetOutcomeKind.InvalidData, decompressCorrupt.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.DecompressCorrupt, decompressCorrupt.Code);

        var truncatedInvalid = DiagnosticExceptionClassifier.Classify(new InvalidDataException("Header truncated unexpectedly"), AssetOperationStage.Read);
        Assert.Equal(AssetOutcomeKind.InvalidData, truncatedInvalid.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.ReadTruncated, truncatedInvalid.Code);

        var genericInvalid = DiagnosticExceptionClassifier.Classify(new InvalidDataException("Unexpected magic marker"), AssetOperationStage.Decoding);
        Assert.Equal(AssetOutcomeKind.InvalidData, genericInvalid.OutcomeKind);
        Assert.Equal(AssetDiagnosticCode.InvalidData, genericInvalid.Code);

        var leafA = new IOException("Leaf disk error A");
        var leafB = new InvalidDataException("Leaf parse error B");
        var mid = new AggregateException("Mid aggregate", leafA, leafB);
        var root = new InvalidOperationException("Outer operation error", mid);
        var formatted = DiagnosticExceptionClassifier.FormatExceptionDetails(root);
        Assert.Contains("[0] System.InvalidOperationException", formatted, StringComparison.Ordinal);
        Assert.Contains("Outer operation error", formatted, StringComparison.Ordinal);
        Assert.Contains("[1] System.AggregateException", formatted, StringComparison.Ordinal);
        Assert.Contains("Mid aggregate", formatted, StringComparison.Ordinal);
        Assert.Contains("[2] System.IO.IOException", formatted, StringComparison.Ordinal);
        Assert.Contains("Leaf disk error A", formatted, StringComparison.Ordinal);
        Assert.Contains("[2] System.IO.InvalidDataException", formatted, StringComparison.Ordinal);
        Assert.Contains("Leaf parse error B", formatted, StringComparison.Ordinal);

        Assert.False(DiagnosticExceptionClassifier.IsRecorded(null));
        Assert.False(DiagnosticExceptionClassifier.TryMarkRecorded(null));
        var trackedEx = new InvalidOperationException("Track once");
        Assert.False(DiagnosticExceptionClassifier.IsRecorded(trackedEx));
        Assert.True(DiagnosticExceptionClassifier.TryMarkRecorded(trackedEx));
        Assert.True(DiagnosticExceptionClassifier.IsRecorded(trackedEx));
        Assert.False(DiagnosticExceptionClassifier.TryMarkRecorded(trackedEx));
        DiagnosticExceptionClassifier.MarkRecorded(trackedEx);
        Assert.True(DiagnosticExceptionClassifier.IsRecorded(trackedEx));
    }

    [Fact]
    public void TaskCenter_FailClassifiesPreservesInnerChainRoutesCancelAndFailsClosedOnThrowingRedactor()
    {
        using var service = new TaskCenterService(maxConcurrency: 2);

        using var failedHandle = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            Title = "Export failure test",
            Stage = nameof(AssetOperationStage.Write),
            StartImmediately = true
        });
        var inner = new IOException("Volume full", unchecked((int)0x80070070));
        var outer = new InvalidOperationException("Unable to flush asset", inner);
        failedHandle.Fail(outer);

        var failedEntry = Assert.Single(service.GetSnapshot(), e => e.Id == failedHandle.TaskId);
        Assert.Equal(TaskCenterState.Failed, failedEntry.State);
        Assert.Equal(OperationOutcomeKind.IoFailed, failedEntry.OutcomeKind);
        Assert.True(DiagnosticExceptionClassifier.IsRecorded(outer));
        Assert.Contains(failedEntry.Diagnostics, d => d.Code == AssetDiagnosticCode.DiskSpaceInsufficient);
        Assert.Contains("IOException", failedEntry.DiagnosticDetail, StringComparison.Ordinal);
        Assert.Contains("Volume full", failedEntry.DiagnosticDetail, StringComparison.Ordinal);

        using var cancelHandle = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Loading,
            Title = "Cancel classification test",
            StartImmediately = true
        });
        var cancelEx = new OperationCanceledException("Stopped by caller");
        cancelHandle.Fail(cancelEx);

        var cancelEntry = Assert.Single(service.GetSnapshot(), e => e.Id == cancelHandle.TaskId);
        Assert.Equal(TaskCenterState.Cancelled, cancelEntry.State);
        Assert.Equal(OperationOutcomeKind.Cancelled, cancelEntry.OutcomeKind);
        Assert.True(DiagnosticExceptionClassifier.IsRecorded(cancelEx));

        const string secret = "SECRET-TOKEN-DO-NOT-LEAK-94827";
        using var redactorHandle = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.General,
            Title = "Fail-closed redaction test",
            DiagnosticRedactor = _ => throw new InvalidOperationException("Redactor crashed"),
            StartImmediately = true
        });
        redactorHandle.Fail(new InvalidOperationException($"Failure containing {secret}"), $"Summary with {secret}");

        var redactedEntry = Assert.Single(service.GetSnapshot(), e => e.Id == redactorHandle.TaskId);
        Assert.Equal(TaskCenterState.Failed, redactedEntry.State);
        Assert.Equal("[redaction-error]", redactedEntry.ErrorSummary);
        Assert.Equal("[redaction-error]", redactedEntry.DiagnosticDetail);
        Assert.Equal("[redaction-error]", redactedEntry.Detail);
        Assert.All(redactedEntry.Diagnostics, d => Assert.Equal("[redaction-error]", d.Message));
        Assert.DoesNotContain(secret, redactedEntry.ErrorSummary, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, redactedEntry.DiagnosticDetail, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, redactedEntry.Detail, StringComparison.Ordinal);
        Assert.All(redactedEntry.Diagnostics, d => Assert.DoesNotContain(secret, d.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void GuiLogger_SuppressInteractivePresentation_HidesPopupAndStatusWhilePreservingStoredErrors()
    {
        var statuses = new List<string>();
        var popups = new List<(string Title, string Message)>();
        using var logger = new GUILogger(
            status => statuses.Add(status),
            showErrorDialog: (title, message) => popups.Add((title, message)),
            errorBatchDelay: TimeSpan.Zero)
        {
            ShowErrorMessage = true
        };

        Assert.False(GUILogger.IsInteractivePresentationSuppressed);
        using (GUILogger.SuppressInteractivePresentation())
        {
            Assert.True(GUILogger.IsInteractivePresentationSuppressed);
            using (GUILogger.SuppressInteractivePresentation())
            {
                Assert.True(GUILogger.IsInteractivePresentationSuppressed);
                logger.Log(LoggerEvent.Error, "Suppressed error entry");
            }
            Assert.True(GUILogger.IsInteractivePresentationSuppressed);
        }

        Assert.False(GUILogger.IsInteractivePresentationSuppressed);
        Assert.Empty(popups);
        Assert.Empty(statuses);
        Assert.Equal(new[] { "Suppressed error entry" }, logger.GetMessages(LoggerEvent.Error));

        logger.Log(LoggerEvent.Error, "Presented error entry");
        Assert.Single(popups);
        Assert.Equal("Presented error entry", popups[0].Message);
        Assert.Single(statuses);
        Assert.Contains("1 new", statuses[0], StringComparison.Ordinal);
        Assert.Equal(
            new[] { "Suppressed error entry", "Presented error entry" },
            logger.GetMessages(LoggerEvent.Error));
    }

    [Fact]
    public void AssetExportService_WriteErrorReport_DeduplicatesAcrossLoggedAndExportErrors()
    {
        using var temp = new TempDirectory("as-diag-error-report-");
        var sharedError = "[AS_READ_FAILED] Missing companion stream";
        var uniqueExportError = "[AS_WRITE_FAILED] Target folder read-only";
        var loggedErrors = new[] { sharedError, $"  {sharedError}  " };
        var exportErrors = new[] { sharedError, uniqueExportError, uniqueExportError };

        var reportPath = AssetExportService.WriteErrorReport(temp.Root, exportErrors, loggedErrors);
        Assert.NotNull(reportPath);
        Assert.True(File.Exists(reportPath));

        var text = File.ReadAllText(reportPath, Encoding.UTF8);
        Assert.Contains("Logged errors (1)", text, StringComparison.Ordinal);
        Assert.Contains("Export errors (1)", text, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(text, sharedError));
        Assert.Equal(1, CountOccurrences(text, uniqueExportError));
    }

    [Fact]
    public async Task PreviewPipelineRunner_TypedFailureEmitsSpecificCodeAndPreservedStageCodeAndFallsBack()
    {
        var identity = CreatePreviewIdentity("asset#typed", ClassIDType.Texture2D, "FallbackTex");
        var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D };

        var dllException = new DllNotFoundException(
            "Native texture codec missing",
            new FileNotFoundException("codec_native.dll"));
        var primaryDll = new StubPreviewProvider("provider.dll", priority: 200)
        {
            OnDecodeAsync = (_, _, _) => throw dllException
        };
        var secondary = new StubPreviewProvider("provider.secondary", priority: 100, primarySurface: PreviewSurfaceKind.Text);

        var registry = new PreviewProviderRegistry();
        registry.Register(primaryDll);
        registry.Register(secondary);

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new StubSurfaceHost();
        var request = new PreviewResolutionRequest(identity, AllowFallback: true);

        var result = await runner.ExecuteAsync(request, capCtx, host);

        Assert.Equal(PreviewExecutionStatus.SucceededWithFallback, result.Status);
        Assert.Equal("provider.secondary", result.ProviderId);
        Assert.NotNull(lifecycle.ActiveSession);
        Assert.Equal(PreviewSessionState.DegradedFallback, lifecycle.ActiveSession.State);
        Assert.True(DiagnosticExceptionClassifier.IsRecorded(dllException));
        Assert.Contains(
            result.Diagnostics,
            d => d.Code == AssetDiagnosticCode.DependencyMissing
                 && d.ProviderId == "provider.dll"
                 && d.Stage == "Decoding"
                 && d.Severity == PreviewDiagnosticSeverity.Error);
        var stageDiag = Assert.Single(
            result.Diagnostics,
            d => d.Code == "PREVIEW_STAGE_FAILED" && d.ProviderId == "provider.dll");
        Assert.Contains($"[{AssetDiagnosticCode.DependencyMissing}]", stageDiag.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("codec_native.dll", stageDiag.Detail ?? string.Empty, StringComparison.Ordinal);

        var dxgiException = new COMException("DXGI_ERROR_DEVICE_REMOVED", unchecked((int)0x887A0005));
        var preRecordedProvider = new StubPreviewProvider("provider.dxgi", priority: 200)
        {
            OnDecodeAsync = (ctx, _, _) =>
            {
                ctx.Session.AddDiagnostic(new PreviewDiagnostic(
                    Code: AssetDiagnosticCode.DeviceLost,
                    Severity: PreviewDiagnosticSeverity.Error,
                    Stage: "Decoding",
                    ProviderId: "provider.dxgi",
                    Message: "Reported by provider"));
                throw dxgiException;
            }
        };
        var strictRegistry = new PreviewProviderRegistry();
        strictRegistry.Register(preRecordedProvider);

        using var strictLifecycle = new PreviewLifecycleCoordinator();
        var strictRunner = new PreviewPipelineRunner(strictRegistry, strictLifecycle);
        var strictHost = new StubSurfaceHost();
        var strictResult = await strictRunner.ExecuteAsync(
            new PreviewResolutionRequest(identity, AllowFallback: false),
            capCtx,
            strictHost);

        Assert.Equal(PreviewExecutionStatus.Failed, strictResult.Status);
        Assert.Single(
            strictResult.Diagnostics,
            d => d.Code == AssetDiagnosticCode.DeviceLost && d.ProviderId == "provider.dxgi");
        Assert.Single(
            strictResult.Diagnostics,
            d => d.Code == "PREVIEW_STAGE_FAILED" && d.ProviderId == "provider.dxgi");
    }

    [Fact]
    public void ExportPresetLibrary_CorruptPresetIsIsolatedAndThrowsInvalidDataWithInnerCause()
    {
        using var temp = new TempDirectory("as-diag-presets-");
        var library = new ExportPresetLibrary(temp.Root);

        var healthy = ExportPreset.CreateDefault();
        healthy.Name = "healthy-user-preset";
        healthy.Description = "Healthy custom preset";
        library.SaveUserPreset(healthy);

        var corruptPath = Path.Combine(temp.Root, "corrupt-user-preset.json");
        File.WriteAllText(corruptPath, "{ invalid json payload", Encoding.UTF8);

        var presets = library.ListPresets();
        Assert.Contains(presets, p => p.IsBuiltIn && p.Name == "default");
        Assert.Contains(presets, p => !p.IsBuiltIn && p.Name == "healthy-user-preset");
        Assert.DoesNotContain(presets, p => p.Name == "corrupt-user-preset");

        var ex = Assert.Throws<InvalidDataException>(() => library.LoadPreset("corrupt-user-preset"));
        Assert.NotNull(ex.InnerException);
        Assert.Contains("corrupt-user-preset", ex.Message, StringComparison.Ordinal);

        Assert.Throws<FileNotFoundException>(() => library.LoadPreset("does-not-exist-preset"));
    }

    [Fact]
    public void ProjectManagerStore_CorruptGlobalSettingsCreatesDeduplicatedBackupAndReturnsDefaults()
    {
        using var temp = new TempDirectory("as-diag-project-store-");
        using var store = new ProjectManagerStore(temp.Root);
        const string corruptJson = "{ corrupt settings payload";

        store.SaveGlobalSettings(new AppSettings());
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Pooling = false
        }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE GlobalSettings SET Value = @value WHERE Key = 'app_settings_json';";
            cmd.Parameters.AddWithValue("@value", corruptJson);
            var rows = cmd.ExecuteNonQuery();
            Assert.Equal(1, rows);
        }

        var first = store.LoadGlobalSettings();
        var second = store.LoadGlobalSettings();
        Assert.NotNull(first);
        Assert.NotNull(second);

        var backupDir = Path.Combine(temp.Root, "CorruptSettingsBackups");
        Assert.True(Directory.Exists(backupDir));
        var backups = Directory.GetFiles(backupDir, "*.corrupt.bak", SearchOption.TopDirectoryOnly);
        var backupFile = Assert.Single(backups);
        Assert.Equal(corruptJson, File.ReadAllText(backupFile, Encoding.UTF8));
    }

    [Fact]
    public void ModBatchQueueService_MissingFileIsIsolatedWithoutAbortingValidQueuedBundle()
    {
        using var temp = new TempDirectory("as-diag-batch-queue-");
        var validBundle = Path.Combine(temp.Root, "valid.bundle");
        File.Copy(FixtureBundlePath, validBundle);

        long textPathId;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(validBundle);
            var sf = Assert.Single(am.assetsFileList);
            textPathId = sf.Objects.OfType<TextAsset>().First().m_PathID;
        }

        var missingBundle = Path.Combine(temp.Root, "missing.bundle");
        var newPayload = Encoding.UTF8.GetBytes("Isolated valid batch payload");

        var queue = new ModBatchQueueService();
        queue.Enqueue(ModBatchQueuedItem.Create(
            missingBundle,
            FixtureEntry,
            "TextAsset",
            "missing_text",
            1,
            "missing target",
            new BatchTextAssetEdit(FixtureEntry, 1, Encoding.UTF8.GetBytes("unused"))));
        queue.Enqueue(ModBatchQueuedItem.Create(
            validBundle,
            FixtureEntry,
            "TextAsset",
            "valid_text",
            textPathId,
            "valid target",
            new BatchTextAssetEdit(FixtureEntry, textPathId, newPayload)));

        var outputRoot = Path.Combine(temp.Root, "batch_out");
        var result = queue.ExecuteQueue(outputRoot, clearQueueOnSuccess: true);

        Assert.Equal(1, result.TotalFilesRepacked);
        Assert.Equal(1, result.TotalOperationsApplied);
        var succeededFile = Assert.Single(result.Files);
        Assert.True(File.Exists(succeededFile.EditedFilePath));

        var failure = Assert.Single(result.FailedFiles);
        Assert.Equal(Path.GetFullPath(missingBundle), failure.SourceFilePath);
        Assert.Equal(AssetDiagnosticCode.ResourceUnavailable, failure.DiagnosticCode);
        Assert.Single(failure.ItemIds);

        var remaining = Assert.Single(queue.GetSnapshot());
        Assert.Equal(Path.GetFullPath(missingBundle), remaining.SourceFilePath);

        using var verifyAm = new AssetsManager();
        verifyAm.LoadFiles(succeededFile.EditedFilePath);
        var sfAfter = Assert.Single(verifyAm.assetsFileList);
        Assert.Equal(newPayload, sfAfter.Objects.OfType<TextAsset>().Single(t => t.m_PathID == textPathId).m_Script);
    }

    [Fact]
    public void CliDiagnosticFormatting_PreservesBothExitCodeTablesAndFormatsPrefix()
    {
        Assert.Equal(0, CliRunner.ExitSuccess);
        Assert.Equal(1, CliRunner.ExitRuntimeError);
        Assert.Equal(2, CliRunner.ExitInvalidArguments);
        Assert.Equal(3, CliRunner.ExitPartialFailure);
        Assert.Equal(130, CliRunner.ExitCancelled);

        Assert.Equal(0, (int)CliExitCode.Success);
        Assert.Equal(1, (int)CliExitCode.RuntimeError);
        Assert.Equal(2, (int)CliExitCode.InvalidArguments);
        Assert.Equal(3, (int)CliExitCode.InputNotFound);
        Assert.Equal(4, (int)CliExitCode.PartialFailure);
        Assert.Equal(5, (int)CliExitCode.OverwriteOrPolicyBlocked);
        Assert.Equal(130, (int)CliExitCode.Cancelled);

        var expectedRunner = new Dictionary<AssetOutcomeKind, int>
        {
            [AssetOutcomeKind.Succeeded] = CliRunner.ExitSuccess,
            [AssetOutcomeKind.Skipped] = CliRunner.ExitSuccess,
            [AssetOutcomeKind.Partial] = CliRunner.ExitPartialFailure,
            [AssetOutcomeKind.Canceled] = CliRunner.ExitCancelled,
            [AssetOutcomeKind.UnsupportedFormat] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.MissingDependency] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.UnavailableResource] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.InvalidData] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.ProcessingFailed] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.DeviceFailed] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.IoFailed] = CliRunner.ExitRuntimeError,
            [AssetOutcomeKind.RecoveryFailed] = CliRunner.ExitRuntimeError
        };

        var expectedAutomation = new Dictionary<AssetOutcomeKind, CliExitCode>
        {
            [AssetOutcomeKind.Succeeded] = CliExitCode.Success,
            [AssetOutcomeKind.Skipped] = CliExitCode.Success,
            [AssetOutcomeKind.Partial] = CliExitCode.PartialFailure,
            [AssetOutcomeKind.Canceled] = CliExitCode.Cancelled,
            [AssetOutcomeKind.UnsupportedFormat] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.MissingDependency] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.UnavailableResource] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.InvalidData] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.ProcessingFailed] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.DeviceFailed] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.IoFailed] = CliExitCode.RuntimeError,
            [AssetOutcomeKind.RecoveryFailed] = CliExitCode.RuntimeError
        };

        foreach (var outcome in Enum.GetValues<AssetOutcomeKind>())
        {
            Assert.Equal(expectedRunner[outcome], CliDiagnosticFormatting.MapToRunnerExitCode(outcome));
            Assert.Equal(expectedAutomation[outcome], CliDiagnosticFormatting.MapToAutomationExitCode(outcome));
        }

        var ex = new UnauthorizedAccessException("Cannot write destination");
        Assert.StartsWith($"[{AssetDiagnosticCode.PermissionDenied}] UnauthorizedAccessException:", CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write), StringComparison.Ordinal);
        Assert.StartsWith($"Export failed: [{AssetDiagnosticCode.PermissionDenied}] ", CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, "Export failed"), StringComparison.Ordinal);
        Assert.StartsWith($"Export failed: [{AssetDiagnosticCode.PermissionDenied}] ", CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, "Export failed:"), StringComparison.Ordinal);
    }

    [Fact]
    public void CliModdingAndRecipeCommands_PreCanceledTokenReturnsExitCode130()
    {
        using var temp = new TempDirectory("as-diag-cli-cancel-");
        var recipePath = Path.Combine(temp.Root, "sample-recipe.json");
        File.WriteAllText(recipePath, "{}", Encoding.UTF8);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var commands = new[]
        {
            new[] { "mod-pack", Path.Combine(temp.Root, "orig"), Path.Combine(temp.Root, "mod"), Path.Combine(temp.Root, "out.asmod"), "--id", "sample-mod", "--name", "Sample" },
            new[] { "mod-validate", Path.Combine(temp.Root, "pkg.asmod"), temp.Root },
            new[] { "mod-apply", Path.Combine(temp.Root, "pkg.asmod"), temp.Root, "--backup-dir", Path.Combine(temp.Root, "backups") },
            new[] { "mod-restore", Path.Combine(temp.Root, "restore.json"), temp.Root },
            new[] { "mod-conflicts", Path.Combine(temp.Root, "a.asmod"), Path.Combine(temp.Root, "b.asmod") },
            new[] { "recipe", "validate", recipePath },
            new[] { "recipe", "run", recipePath }
        };

        foreach (var args in commands)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exitCode = CliRunner.Run(args, stdout, stderr, cts.Token);
            Assert.Equal(CliRunner.ExitCancelled, exitCode);
        }
    }

    [Fact]
    public void LocalizationAndUnreadableFiles_CoverAllDiagnosticOutcomesReasonsAndCodes()
    {
        var localization = new LocalizationService(LocalizationService.DefaultCultureName);
        var outcomeKeys = Enum.GetValues<AssetOutcomeKind>()
            .Select(static outcome => $"Diagnostic.Outcome.{outcome}")
            .ToArray();
        var reasonKeys = new[]
        {
            "Diagnostic.Reason.DependencyMissing",
            "Diagnostic.Reason.ResourceUnavailable",
            "Diagnostic.Reason.PermissionDenied",
            "Diagnostic.Reason.DeviceFailed",
            "Diagnostic.Reason.DeviceLost",
            "Diagnostic.Reason.RecoveryFailed",
            "Diagnostic.Reason.MemoryPressure",
            "Diagnostic.Reason.TimedOut",
            "Diagnostic.Reason.InvalidData",
            "Diagnostic.Reason.Skipped"
        };

        Assert.Equal(12, outcomeKeys.Length);
        Assert.Equal(10, reasonKeys.Length);

        foreach (var culture in new[] { LocalizationService.DefaultCultureName, LocalizationService.PortugueseBrazilCultureName })
        {
            var registered = localization.GetRegisteredKeys(culture);
            foreach (var key in outcomeKeys.Concat(reasonKeys))
            {
                Assert.Contains(key, registered);
                var value = localization.GetString(key, culture);
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty localization value for '{key}' in '{culture}'.");
                Assert.NotEqual(key, value);
            }
        }

        var allCodes = GetAllAssetDiagnosticCodes();
        Assert.Equal(27, allCodes.Count);
        foreach (var code in allCodes.Values)
        {
            var reason = UnreadableFilesViewModel.ReasonFor(code);
            Assert.False(string.IsNullOrWhiteSpace(reason), $"Empty unreadable reason for '{code}'.");
        }

        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.DependencyMissing));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.ResourceUnavailable));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.PermissionDenied));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.InvalidData));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.DeviceFailed));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.DeviceLost));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.RecoveryFailed));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.MemoryPressure));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.TimedOut));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.Skipped));
        Assert.NotEqual("Could not be read", UnreadableFilesViewModel.ReasonFor(AssetDiagnosticCode.DiskSpaceInsufficient));
    }

    private static Dictionary<string, string> GetAllAssetDiagnosticCodes()
    {
        return typeof(AssetDiagnosticCode)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .ToDictionary(
                static f => f.Name,
                static f => (string)(f.GetRawConstantValue() ?? string.Empty),
                StringComparer.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static PreviewAssetIdentity CreatePreviewIdentity(string uniqueId, ClassIDType classId, string name) =>
        new(
            ProjectSessionId: "proj-diag-test",
            TabId: "tab-diag-test",
            AssetUniqueId: uniqueId,
            PathId: 2048,
            SerializedFileName: "sharedassets0.assets",
            ClassId: classId,
            DisplayName: name);

    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; }

        public TempDirectory(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class StubSurfaceHost : IPreviewSurfaceHost
    {
        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get; private set; }
        public bool IsLoading { get; private set; }

        public bool PostIfCurrent(PreviewSession session, Action action)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return false;
            }

            action();
            return true;
        }

        public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PostIfCurrent(session, action));

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return ValueTask.FromResult(false);
            }

            ActiveSurfaceKind = presentation.SurfaceKind;
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
        {
            ActiveSurfaceKind = PreviewSurfaceKind.None;
            IsLoading = false;
        }

        public void SuspendActiveSurface()
        {
        }

        public void ResumeActiveSurface()
        {
        }

        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
        {
            if (!IsClosingOrClosed && session.IsCurrentAndUsable)
            {
                IsLoading = isLoading;
            }
        }
    }

    private sealed class StubPreviewProvider : IPreviewProvider
    {
        public StubPreviewProvider(
            string providerId,
            int priority,
            PreviewSurfaceKind primarySurface = PreviewSurfaceKind.Texture)
        {
            Descriptor = new PreviewProviderDescriptor(
                ProviderId: providerId,
                DisplayName: providerId,
                Priority: priority,
                SupportedClassIds: new HashSet<ClassIDType>(),
                PrimarySurface: primarySurface,
                FallbackAllowed: true);
        }

        public PreviewProviderDescriptor Descriptor { get; }
        public Func<PreviewPipelineContext, PreviewDependencyBundle, CancellationToken, ValueTask<PreviewDecodedPayload>>? OnDecodeAsync { get; init; }

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) =>
            PreviewCapabilityVerdict.Supported();

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(PreviewDependencyBundle.Empty);

        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
            OnDecodeAsync != null
                ? OnDecodeAsync(context, dependencies, cancellationToken)
                : ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId, data: context.Request.Identity.DisplayName));

        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, Descriptor.PrimarySurface, data: decoded.Data, ownsData: false));

        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
            new()
            {
                SurfaceKind = prepared.SurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = context.Request.Identity.DisplayName,
                Payload = prepared.Data
            };

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(Descriptor.ProviderId, presentation.SurfaceKind);
        }
    }
}
