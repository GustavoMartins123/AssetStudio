using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.BatchExport;
using AssetStudio.Interchange;

namespace AssetStudio.Avalonia.Services.Export;

public sealed record ExportFilePickerPlan(
    string Title,
    string SuggestedFileName,
    string DefaultExtension,
    IReadOnlyList<FileTypeFilterSpec> Filters);

public sealed record BatchPresetExecutionPreparation(
    ExportPreset PreparedPreset,
    IReadOnlyList<string> ValidationErrors)
{
    public bool IsValid => ValidationErrors.Count == 0;
}

public sealed class ExportPresetCoordinator
{
    public static int GetExportThreadCount(int requestedDegreeOfParallelism = 0)
        => AssetExportService.GetExportThreadCount(requestedDegreeOfParallelism);

    public static int GetExtractionThreadCount(int requestedDegreeOfParallelism = 0)
        => AssetExportService.GetExtractionThreadCount(requestedDegreeOfParallelism);

    public ExportOptionsState PrepareAnimationExportOptions(
        ExportOptionsState baseOptions,
        ExportOptionsState? optionsOverride = null)
    {
        var effectiveOptions = (optionsOverride ?? baseOptions).Clone();
        effectiveOptions.ExportAnimations = true;
        return effectiveOptions;
    }

    public ExportOptionsState PrepareBatchAnimationOptions(
        ExportOptionsState baseOptions,
        bool splitAnimations,
        ModelExportFormat modelFormat)
    {
        var effectiveOptions = baseOptions.Clone();
        effectiveOptions.ExportAnimations = true;
        effectiveOptions.ExportAnimationsSplit = splitAnimations;
        effectiveOptions.ModelFormat = modelFormat;
        return effectiveOptions;
    }

    public SceneConversionOptions BuildSceneConversionOptions(SceneExportOptions sceneExportOptions)
    {
        ArgumentNullException.ThrowIfNull(sceneExportOptions);
        return new SceneConversionOptions
        {
            LodExportMode = sceneExportOptions.LodMode,
            IncludeCamerasAndLights = sceneExportOptions.ExportCamerasAndLights,
            SkipDisabledCamerasAndLights = true,
            IncludeNodeProvenanceExtras = true,
            HideAuxiliaryAndShadowOnlyRenderers = sceneExportOptions.HideAuxiliaryAndShadowOnlyRenderers,
            EnableTempSpillStorage = true
        };
    }

    public ExportFilePickerPlan BuildModelSavePickerPlan(
        string title,
        string suggestedFileName,
        ExportOptionsState exportOptions)
    {
        var defaultExt = AssetExportService.GetModelFileExtension(exportOptions).TrimStart('.');
        FileTypeFilterSpec[] filters = exportOptions.ModelFormat switch
        {
            ModelExportFormat.Glb =>
            [
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf"),
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx")
            ],
            ModelExportFormat.Gltf =>
            [
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf"),
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx")
            ],
            _ =>
            [
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx"),
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf")
            ]
        };

        return new ExportFilePickerPlan(title, suggestedFileName, defaultExt, filters);
    }

    public string ResolveAnimatorSubfolderName(BatchAnimationSelectionKind kind)
    {
        return kind switch
        {
            BatchAnimationSelectionKind.ExplicitAnimator => "Animator",
            BatchAnimationSelectionKind.ExplicitAvatar => "Avatar",
            BatchAnimationSelectionKind.ExplicitMesh => "Mesh",
            BatchAnimationSelectionKind.ExplicitSkinnedMeshRenderer => "Model",
            BatchAnimationSelectionKind.ExplicitGameObject => "GameObject",
            _ => "AnimatedModel"
        };
    }

    public string ResolveExportFilePath(
        string exportDirectoryOrFilePath,
        string? baseName,
        string fallbackBaseName,
        ExportOptionsState effectiveOptions)
    {
        var modelExt = AssetExportService.GetModelFileExtension(effectiveOptions);
        var ext = Path.GetExtension(exportDirectoryOrFilePath);
        var isExplicitFile = string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".gltf", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".fbx", StringComparison.OrdinalIgnoreCase);

        if (isExplicitFile)
        {
            var dir = Path.GetDirectoryName(exportDirectoryOrFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return exportDirectoryOrFilePath;
        }

        Directory.CreateDirectory(exportDirectoryOrFilePath);
        var safeName = AssetExportService.FixFileName(string.IsNullOrWhiteSpace(baseName) ? fallbackBaseName : baseName);
        return AssetExportService.GetUniqueFilePath(Path.Combine(exportDirectoryOrFilePath, safeName + modelExt));
    }

    public IReadOnlyList<ExportPresetLibraryEntry> ListPresets(string? presetDirectory = null)
        => BatchExportUseCases.ListPresets(presetDirectory);

    public ExportPreset LoadPreset(string nameOrPath, string? presetDirectory = null)
        => BatchExportUseCases.LoadPreset(nameOrPath, presetDirectory);

    public IReadOnlyList<string> ValidatePreset(ExportPreset preset)
        => BatchExportUseCases.ValidatePreset(preset);

    public string ComputeOptionsFingerprint(ExportPreset preset)
        => BatchExportUseCases.ComputeOptionsFingerprint(preset);

    public BatchPresetExecutionPreparation PreparePresetForExecution(ExportPreset preset, bool forceResume)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var prepared = preset.Clone();
        if (forceResume)
        {
            prepared.Execution.ResumeEnabled = true;
            if (prepared.Execution.OverwritePolicy == ExportOverwritePolicy.OverwriteAll)
            {
                prepared.Execution.OverwritePolicy = ExportOverwritePolicy.SkipValidResume;
            }
        }

        var errors = BatchExportUseCases.ValidatePreset(prepared);
        return new BatchPresetExecutionPreparation(prepared, errors);
    }

    public string ResolveCheckpointManifestPath(
        string outputDirectory,
        ExportPreset preset,
        string? explicitManifestPath = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!string.IsNullOrWhiteSpace(explicitManifestPath))
        {
            return explicitManifestPath;
        }

        var fileName = string.IsNullOrWhiteSpace(preset.Execution.ManifestFileName)
            ? "export-manifest.json"
            : preset.Execution.ManifestFileName;
        return Path.Combine(outputDirectory, fileName);
    }

    public bool CanResumeFromCheckpoint(
        string outputDirectory,
        ExportPreset preset,
        string? explicitManifestPath = null)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return false;
        }

        var manifestPath = ResolveCheckpointManifestPath(outputDirectory, preset, explicitManifestPath);
        return File.Exists(manifestPath);
    }

    public BatchExportRequest BuildBatchExportRequest(
        string inputPath,
        string outputDirectory,
        string? manifestPath,
        IBatchDependencyResolver? dependencyResolver,
        Action<BatchExportProgress>? progressCallback,
        CancellationToken cancellationToken)
    {
        return new BatchExportRequest
        {
            InputPath = inputPath,
            OutputDirectory = outputDirectory,
            ManifestPath = string.IsNullOrWhiteSpace(manifestPath) ? null : manifestPath,
            DependencyResolver = dependencyResolver,
            CancellationToken = cancellationToken,
            ProgressCallback = progressCallback
        };
    }

    public Task<BatchExportResult> ExecuteBatchPresetAsync(
        AssetsManager assetsManager,
        ExportPreset preset,
        BatchExportRequest request,
        bool forceResume = false)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(request);

        var prep = PreparePresetForExecution(preset, forceResume);
        if (!prep.IsValid)
        {
            throw new InvalidOperationException("Export preset is invalid: " + string.Join("; ", prep.ValidationErrors));
        }

        return BatchExportUseCases.ExecuteBatchExportAsync(assetsManager, prep.PreparedPreset, request);
    }

    public UsdCapabilityAssessment AssessUsdCapabilities(AssetsManager? assetsManager, ModelExportFormat modelFormat)
    {
        var targetFormat = modelFormat == ModelExportFormat.Usda ? "USDA" : "USDZ";
        return assetsManager != null
            ? BatchExportUseCases.AssessUsdCapabilities(assetsManager, targetFormat)
            : BatchExportUseCases.GetUsdBaselineCapabilities(targetFormat);
    }

    public string FormatBatchExportResultSummary(BatchExportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var s = result.Manifest.Summary;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{result.OutcomeStatus}: {s.ExportedCount} exported, {s.ResumedSkippedCount} resumed-skipped, {s.SkippedCount} skipped, {s.FailedCount} failed ({result.ElapsedMs} ms)");
    }
}
