#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.BatchExport;
using AssetStudio.Interchange;

namespace AssetStudio.UseCases;

/// <summary>
/// Shared headless facade for versioned batch export presets, shared GUI/CLI preset library management,
/// resumable streaming batch execution, model post-export validation, and USD/USDZ capability evaluation.
/// </summary>
public static class BatchExportUseCases
{
    public static string GetDefaultPresetLibraryDirectory() =>
        ExportPresetLibrary.GetDefaultDirectory();

    public static ExportPresetLibrary CreatePresetLibrary(string? presetDirectory = null) =>
        new(presetDirectory);

    public static IReadOnlyList<ExportPresetLibraryEntry> ListPresets(string? presetDirectory = null) =>
        CreatePresetLibrary(presetDirectory).ListPresets();

    public static IReadOnlyList<string> GetBuiltInPresetNames() =>
        ExportPresetLibrary.GetBuiltInPresetNames();

    public static bool IsBuiltInPresetName(string? name) =>
        ExportPresetLibrary.IsBuiltInName(name);

    public static bool TryResolvePreset(
        string nameOrPath,
        string? presetDirectory,
        out ExportPreset? preset,
        out bool isBuiltIn,
        out string? resolvedPath)
    {
        return CreatePresetLibrary(presetDirectory).TryResolvePreset(
            nameOrPath,
            out preset,
            out isBuiltIn,
            out resolvedPath);
    }

    public static ExportPreset LoadPreset(string nameOrPath, string? presetDirectory = null) =>
        CreatePresetLibrary(presetDirectory).LoadPreset(nameOrPath);

    public static string SaveUserPreset(
        ExportPreset preset,
        string? presetDirectory = null,
        bool overwrite = true)
    {
        return CreatePresetLibrary(presetDirectory).SaveUserPreset(preset, overwrite);
    }

    public static string SavePresetToLibraryOrFile(
        ExportPreset preset,
        string nameOrFilePath,
        string? presetDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(nameOrFilePath))
        {
            throw new ArgumentException("Preset name or file path must not be empty.", nameof(nameOrFilePath));
        }

        string trimmed = nameOrFilePath.Trim();
        if (ExportPresetLibrary.LooksLikeFilePath(trimmed))
        {
            return ExportPresetLibrary.ExportPresetToFile(preset, trimmed);
        }

        var clone = preset.Clone();
        clone.Name = trimmed;
        return CreatePresetLibrary(presetDirectory).SaveUserPreset(clone, overwrite: true);
    }

    public static bool DeleteUserPreset(string presetName, string? presetDirectory = null) =>
        CreatePresetLibrary(presetDirectory).DeleteUserPreset(presetName);

    public static ExportPreset ImportPresetFromFile(
        string filePath,
        string? presetDirectory = null,
        string? overrideName = null,
        bool saveToLibrary = false)
    {
        return CreatePresetLibrary(presetDirectory).ImportPresetFromFile(filePath, overrideName, saveToLibrary);
    }

    public static string ExportPresetToFile(ExportPreset preset, string destinationFilePath) =>
        ExportPresetLibrary.ExportPresetToFile(preset, destinationFilePath);

    public static IReadOnlyList<string> ValidatePreset(ExportPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.Validate();
    }

    public static string ComputeOptionsFingerprint(ExportPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.ComputeOptionsFingerprint();
    }

    public static BatchExportResult ExecuteBatchExport(
        AssetsManager assetsManager,
        ExportPreset preset,
        BatchExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(request);

        var engine = new BatchExportEngine(assetsManager, preset);
        return engine.Execute(request);
    }

    public static Task<BatchExportResult> ExecuteBatchExportAsync(
        AssetsManager assetsManager,
        ExportPreset preset,
        BatchExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(() => ExecuteBatchExport(assetsManager, preset, request), request.CancellationToken);
    }

    public static UsdCapabilityAssessment GetUsdBaselineCapabilities(string targetFormat = "USDZ") =>
        UsdCapabilityEvaluator.EvaluateBaselineMatrix(targetFormat);

    public static UsdCapabilityAssessment AssessUsdCapabilities(IImported imported, string targetFormat = "USDZ") =>
        UsdCapabilityEvaluator.Evaluate(imported, targetFormat);

    public static UsdCapabilityAssessment AssessUsdCapabilities(AssetsManager assetsManager, string targetFormat = "USDZ") =>
        UsdCapabilityEvaluator.EvaluateAssetsManager(assetsManager, targetFormat);

    public static IReadOnlyList<ModelExportProfile> GetBuiltInModelProfiles() =>
        ModelExportProfile.GetBuiltInProfiles();

    public static BatchModelValidationInfo ValidateModelFile(string filePath, ModelExportFormat? explicitFormat = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Model file path must not be empty.", nameof(filePath));
        }

        ModelExportFormat format = explicitFormat ?? InferModelFormatFromExtension(filePath);
        return BatchExportEngine.ValidateModelFile(filePath, format);
    }

    private static ModelExportFormat InferModelFormatFromExtension(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".glb" => ModelExportFormat.Glb,
            ".gltf" => ModelExportFormat.Gltf,
            ".usda" => ModelExportFormat.Usda,
            ".usdz" => ModelExportFormat.Usdz,
            _ => ModelExportFormat.Fbx
        };
    }
}
