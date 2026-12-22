#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;

namespace AssetStudio.UseCases;

public sealed class ExternalProjectAssociationReport
{
    public int TotalAssociations { get; init; }
    public int AssociatedResourceCount { get; init; }
    public int InspectedUnityAssetCount { get; init; }
    public IReadOnlyList<ExternalProjectAssociation> Associations { get; init; } = Array.Empty<ExternalProjectAssociation>();
}

public sealed class ExternalFailedInspection
{
    public string FilePath { get; init; } = string.Empty;
    public string? RelativePath { get; init; }
    public string ModuleId { get; init; } = string.Empty;
    public string FormatId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
}

public sealed class ExternalMiddlewareScanResult
{
    public ExternalDiscoveryReport DiscoveryReport { get; init; } = new();
    public ExternalProjectAssociationReport? AssociationReport { get; init; }
    public IReadOnlyList<ExternalResourceDescriptor> Resources { get; init; } = Array.Empty<ExternalResourceDescriptor>();
    public IReadOnlyList<ExternalFailedInspection> FailedInspections { get; init; } = Array.Empty<ExternalFailedInspection>();
    public int ScannedFileCount { get; init; }
    public int SkippedFileCount { get; init; }
    public int DetectedCount { get; init; }
    public int ResourceCount { get; init; }
    public int FailedInspectionCount { get; init; }
    public int TotalStreamCount { get; init; }
    public int DecodableStreamCount { get; init; }
    public int EncryptedResourceCount { get; init; }
    public int DiagnosticCount { get; init; }
    public IReadOnlyDictionary<string, int> ResourceCountsByModule { get; init; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, int> ResourceCountsByFormat { get; init; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
}

public sealed class ExternalVideoPreviewResult
{
    public bool Success { get; init; }
    public string? PreviewFilePath { get; init; }
    public bool IsTemporaryFile { get; init; }
    public string FormatId { get; init; } = string.Empty;
    public string? TrackId { get; init; }
    public string? Codec { get; init; }
    public bool IsProtectedOrEncrypted { get; init; }
    public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    public string? ErrorMessage { get; init; }
}

public sealed class ExternalBatchExportProgress
{
    public int CompletedCount { get; init; }
    public int TotalCount { get; init; }
    public string CurrentResourceId { get; init; } = string.Empty;
    public string CurrentDisplayName { get; init; } = string.Empty;
    public bool LastResourceSucceeded { get; init; }
    public string? LastErrorMessage { get; init; }
}

public sealed class ExternalBatchResourceExportEntry
{
    public string ResourceId { get; init; } = string.Empty;
    public string ModuleId { get; init; } = string.Empty;
    public string FormatId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string? RelativePath { get; init; }
    public bool Success { get; init; }
    public int ExportedFileCount { get; init; }
    public int ExportedStreamCount { get; init; }
    public string? OutputDirectory { get; init; }
    public string? MetadataSidecarPath { get; init; }
    public IReadOnlyList<ExternalExportedStreamEntry> Streams { get; init; } = Array.Empty<ExternalExportedStreamEntry>();
    public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    public string? ErrorMessage { get; init; }
}

public sealed class ExternalBatchExportResult
{
    public bool Success { get; init; }
    public string OutputDirectory { get; init; } = string.Empty;
    public int SucceededCount { get; init; }
    public int FailedCount { get; init; }
    public int TotalFilesExported { get; init; }
    public int TotalStreamsExported { get; init; }
    public string? ManifestPath { get; init; }
    public IReadOnlyList<ExternalBatchResourceExportEntry> PerResourceResults { get; init; } = Array.Empty<ExternalBatchResourceExportEntry>();
    public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
}

/// <summary>
/// Headless application facade coordinating external middleware discovery, inspection,
/// audio/video preview preparation, project association, and fault-isolated single/batch export.
/// </summary>
public sealed class ExternalMiddlewareUseCases
{
    public const string BatchExportManifestFileName = "external-export-manifest.json";

    private static readonly HashSet<string> StandardVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4",
        ".m4v",
        ".mov",
        ".webm",
        ".mkv",
        ".ogv"
    };

    private static readonly HashSet<string> StandardVideoFormatIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ExternalVideoModule.IsoBmffMp4FormatId,
        ExternalVideoModule.IsoBmffMovFormatId,
        ExternalVideoModule.WebmFormatId,
        ExternalVideoModule.MatroskaFormatId,
        ExternalVideoModule.OggVideoFormatId
    };

    private static readonly JsonSerializerOptions DeterministicJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ExternalMiddlewareRegistry _registry;
    private readonly ExternalProjectAssociationService _associationService;
    private readonly IReadOnlyList<ExternalDiagnostic> _startupDiagnostics;
    private ExternalMiddlewareKeyProfileSet _keyProfiles = ExternalMiddlewareKeyProfileSet.Empty;

    public ExternalMiddlewareUseCases(
        ExternalMiddlewareRegistry? registry = null,
        ExternalProjectAssociationService? associationService = null,
        ExternalMiddlewareKeyProfileSet? keyProfiles = null)
    {
        if (registry != null)
        {
            _registry = registry;
            _startupDiagnostics = Array.Empty<ExternalDiagnostic>();
        }
        else
        {
            var startupDiags = new List<ExternalDiagnostic>();
            _registry = ExternalMiddlewareRegistry.CreateDefault(startupDiagnostics: startupDiags);
            _startupDiagnostics = startupDiags;
        }

        _associationService = associationService ?? new ExternalProjectAssociationService();
        if (keyProfiles != null && keyProfiles.HasAnyKeys)
        {
            SetKeyProfiles(keyProfiles);
        }
    }

    public ExternalMiddlewareRegistry Registry => _registry;

    public IReadOnlyList<ExternalDiagnostic> StartupDiagnostics => _startupDiagnostics;

    public ExternalMiddlewareKeyProfileSet KeyProfiles => _keyProfiles;

    public void SetKeyProfiles(ExternalMiddlewareKeyProfileSet? keyProfiles)
    {
        _keyProfiles = keyProfiles ?? ExternalMiddlewareKeyProfileSet.Empty;
        ApplyKeyProfilesToRegisteredModules(_keyProfiles);
    }

    public void ClearKeyProfiles()
    {
        SetKeyProfiles(ExternalMiddlewareKeyProfileSet.Empty);
    }

    public bool TryLoadKeyProfilesFromJson(string json, out string? error)
    {
        if (!ExternalMiddlewareKeyProfileSet.TryLoadFromJson(json, out var profileSet, out error) || profileSet == null)
        {
            return false;
        }

        SetKeyProfiles(profileSet);
        return true;
    }

    public bool TryLoadKeyProfilesFromFile(string filePath, out string? error)
    {
        if (!ExternalMiddlewareKeyProfileSet.TryLoadFromFile(filePath, out var profileSet, out error) || profileSet == null)
        {
            return false;
        }

        SetKeyProfiles(profileSet);
        return true;
    }

    public int LoadKeyProfilesFromLoadedDecryptionProfiles()
    {
        return MergeKeyProfilesFromFiles(DecryptionHelper.GetLoadedProfileFilePaths());
    }

    public int MergeKeyProfilesFromFiles(IEnumerable<string>? filePaths)
    {
        if (filePaths == null)
        {
            return 0;
        }

        ExternalMiddlewareKeyProfileSet merged = _keyProfiles;
        int addedProfiles = 0;

        foreach (string path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            if (ExternalMiddlewareKeyProfileSet.TryLoadFromFile(path, out var parsed, out _)
                && parsed != null
                && parsed.HasAnyKeys)
            {
                merged = merged.Merge(parsed);
                addedProfiles += parsed.TotalProfileCount;
            }
        }

        if (addedProfiles > 0)
        {
            SetKeyProfiles(merged);
        }

        return addedProfiles;
    }

    private void ApplyKeyProfilesToRegisteredModules(ExternalMiddlewareKeyProfileSet profiles)
    {
        var effective = profiles.HasAnyKeys ? profiles : null;
        if (_registry.GetModule(CriwareAudioModule.DefaultModuleId) is CriwareAudioModule criModule)
        {
            criModule.KeyProfiles = effective;
        }

        if (_registry.GetModule(FmodAudioModule.DefaultModuleId) is FmodAudioModule fmodModule)
        {
            fmodModule.KeyProfiles = effective;
        }

        if (_registry.GetModule(WwiseAudioModule.DefaultModuleId) is WwiseAudioModule wwiseModule)
        {
            wwiseModule.KeyProfiles = effective;
        }
    }

    public IReadOnlyList<ExternalModuleMatrixEntry> ListModules()
    {
        return _registry.GetCapabilityAndLicenseMatrix()
            .OrderBy(m => m.ModuleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.ModuleId, StringComparer.Ordinal)
            .ToArray();
    }

    public ExternalMiddlewareScanResult ScanDirectory(
        string rootDirectory,
        ExternalScanOptions? options = null,
        AssetsManager? loadedAssets = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory cannot be null or empty.", nameof(rootDirectory));
        }

        string fullRoot = Path.GetFullPath(rootDirectory);
        options ??= new ExternalScanOptions();
        var limits = options.Limits ?? ExternalResourceLimits.Default;
        var moduleMatrix = ListModules();

        var diagnostics = new List<ExternalDiagnostic>();
        var detections = new List<ExternalDetectionResult>();
        var resources = new List<ExternalResourceDescriptor>();
        var failedInspections = new List<ExternalFailedInspection>();

        if (!Directory.Exists(fullRoot))
        {
            diagnostics.Add(new ExternalDiagnostic(
                "EXT_SCAN_ROOT_MISSING",
                ExternalDiagnosticSeverity.Error,
                $"Scan root directory does not exist: '{fullRoot}'.",
                fullRoot));

            var missingReport = new ExternalDiscoveryReport
            {
                RootDirectory = fullRoot,
                Diagnostics = diagnostics,
                ModuleMatrix = moduleMatrix
            };

            return BuildScanResult(missingReport, associationReport: null, failedInspections);
        }

        var registeredExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < moduleMatrix.Count; i++)
        {
            var exts = moduleMatrix[i].SupportedExtensions;
            for (int j = 0; j < exts.Count; j++)
            {
                string norm = ExternalDiscoveryInput.NormalizeExtension(exts[j]);
                if (!string.IsNullOrEmpty(norm))
                {
                    registeredExtensions.Add(norm);
                }
            }
        }

        int scannedFiles = 0;
        int skippedFiles = 0;

        var pendingDirs = new Stack<(string Dir, int Depth)>();
        var visitedDirs = ExternalScanTraversal.CreateVisitedDirectorySet();
        pendingDirs.Push((fullRoot, 0));

        while (pendingDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentDir, depth) = pendingDirs.Pop();

            if (!ExternalScanTraversal.TryMarkDirectoryVisited(visitedDirs, currentDir))
            {
                diagnostics.Add(ExternalScanTraversal.CreateRevisitDiagnostic(currentDir));
                continue;
            }

            try
            {
                limits.EnsureWithinNestingLimit(depth, currentDir);
            }
            catch (ExternalResourceLimitException ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_LIMIT_EXCEEDED",
                    ExternalDiagnosticSeverity.Warning,
                    ex.Message,
                    currentDir));
                continue;
            }

            string[] files;
            try
            {
                files = Directory.EnumerateFiles(currentDir)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_SCAN_IO_ERROR",
                    ExternalDiagnosticSeverity.Warning,
                    $"Unable to enumerate files in '{currentDir}': {ex.Message}",
                    currentDir));
                continue;
            }

            bool entryLimitReached = false;
            for (int i = 0; i < files.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string file = files[i];

                // Unrelated files are never opened, so they are skipped cheaply and never count against the
                // entry limit: large game folders must still reach their middleware containers.
                string ext = ExternalDiscoveryInput.NormalizeExtension(file);
                if (!options.ProbeUnknownExtensions && !registeredExtensions.Contains(ext))
                {
                    skippedFiles++;
                    continue;
                }

                if (!SafePathValidator.TryValidateNoSymlinkEscape(fullRoot, file, out string? pathError))
                {
                    skippedFiles++;
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_UNSAFE_PATH",
                        ExternalDiagnosticSeverity.Warning,
                        pathError ?? $"Skipped path escaping root: '{file}'.",
                        file));
                    continue;
                }

                try
                {
                    limits.EnsureWithinEntryLimit(scannedFiles + 1L, fullRoot);
                }
                catch (ExternalResourceLimitException ex)
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_LIMIT_EXCEEDED",
                        ExternalDiagnosticSeverity.Warning,
                        ex.Message,
                        fullRoot));
                    pendingDirs.Clear();
                    entryLimitReached = true;
                    break;
                }

                scannedFiles++;
                ExternalDiscoveryInput input;
                try
                {
                    input = ExternalDiscoveryInput.FromFile(file, fullRoot, options.HeaderProbeBytes);
                }
                catch (Exception ex)
                {
                    var probeDiag = new ExternalDiagnostic(
                        "EXT_SCAN_FILE_ERROR",
                        ExternalDiagnosticSeverity.Error,
                        $"Failed to probe '{file}': {ex.Message}",
                        file);
                    diagnostics.Add(probeDiag);
                    failedInspections.Add(new ExternalFailedInspection
                    {
                        FilePath = Path.GetFullPath(file),
                        RelativePath = TryComputeRelativePosixPath(fullRoot, file),
                        DisplayName = Path.GetFileName(file),
                        ErrorMessage = probeDiag.Message,
                        Diagnostics = new[] { probeDiag }
                    });
                    continue;
                }

                var detection = _registry.Detect(input, out var detectDiags);
                if (detectDiags.Count > 0)
                {
                    diagnostics.AddRange(detectDiags);
                }

                if (detection == null || !detection.IsMatch)
                {
                    continue;
                }

                detections.Add(detection);

                if (options.InspectMatchedContainers)
                {
                    var readResult = _registry.InspectInput(input, limits, cancellationToken);
                    if (readResult.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(readResult.Diagnostics);
                    }

                    if (readResult.Success && readResult.Resource != null)
                    {
                        resources.Add(readResult.Resource);
                    }
                    else
                    {
                        string errorMsg = !string.IsNullOrWhiteSpace(readResult.ErrorMessage)
                            ? readResult.ErrorMessage
                            : $"Failed to inspect external middleware container '{input.FileName}'.";

                        var failureDiags = new List<ExternalDiagnostic>(readResult.Diagnostics);
                        if (!failureDiags.Any(d => d.Severity == ExternalDiagnosticSeverity.Error))
                        {
                            var errDiag = new ExternalDiagnostic(
                                "EXT_INSPECT_FAILED",
                                ExternalDiagnosticSeverity.Error,
                                errorMsg,
                                input.RelativePath ?? input.FilePath);
                            failureDiags.Add(errDiag);
                            diagnostics.Add(errDiag);
                        }

                        failedInspections.Add(new ExternalFailedInspection
                        {
                            FilePath = input.FilePath,
                            RelativePath = input.RelativePath,
                            ModuleId = detection.ModuleId,
                            FormatId = detection.FormatId,
                            DisplayName = string.IsNullOrWhiteSpace(detection.DisplayName) ? input.FileName : detection.DisplayName,
                            ErrorMessage = errorMsg,
                            Diagnostics = failureDiags
                        });
                    }
                }
            }

            if (!options.Recursive || entryLimitReached)
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_SCAN_IO_ERROR",
                    ExternalDiagnosticSeverity.Warning,
                    $"Unable to enumerate subdirectories in '{currentDir}': {ex.Message}",
                    currentDir));
                continue;
            }

            for (int i = subDirs.Length - 1; i >= 0; i--)
            {
                string subDir = subDirs[i];
                if (!SafePathValidator.TryValidateNoSymlinkEscape(fullRoot, subDir, out string? dirError))
                {
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_UNSAFE_PATH",
                        ExternalDiagnosticSeverity.Warning,
                        dirError ?? $"Skipped subdirectory escaping root: '{subDir}'.",
                        subDir));
                    continue;
                }

                pendingDirs.Push((subDir, depth + 1));
            }
        }

        IReadOnlyList<ExternalResourceDescriptor> orderedResources = resources
            .OrderBy(r => r.RelativePath ?? r.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ResourceId, StringComparer.Ordinal)
            .ToArray();

        IReadOnlyList<ExternalFailedInspection> orderedFailures = failedInspections
            .OrderBy(f => f.RelativePath ?? f.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.FilePath, StringComparer.Ordinal)
            .ToArray();

        ExternalProjectAssociationReport? associationReport = null;
        if (loadedAssets != null)
        {
            var unityRefs = ExternalProjectAssociationService.ExtractUnityReferences(loadedAssets);
            var associations = _associationService.Associate(orderedResources, unityRefs);
            orderedResources = _associationService.AttachAssociations(orderedResources, associations);
            associationReport = new ExternalProjectAssociationReport
            {
                TotalAssociations = associations.Count,
                AssociatedResourceCount = orderedResources.Count(r => r.Associations.Count > 0),
                InspectedUnityAssetCount = unityRefs.Count,
                Associations = associations
            };
        }

        var discoveryReport = new ExternalDiscoveryReport
        {
            RootDirectory = fullRoot,
            ScannedFileCount = scannedFiles,
            SkippedFileCount = skippedFiles,
            Detections = detections,
            Resources = orderedResources,
            Diagnostics = diagnostics,
            ModuleMatrix = moduleMatrix
        };

        return BuildScanResult(discoveryReport, associationReport, orderedFailures);
    }

    public ExternalContainerReadResult InspectFile(
        string filePath,
        string? projectRoot = null,
        ExternalResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        return _registry.InspectFile(filePath, projectRoot, limits, cancellationToken);
    }

    public ExternalPreviewResult CreateAudioPreview(
        ExternalResourceDescriptor descriptor,
        ExternalStreamDescriptor stream,
        ExternalPreviewOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(stream);

        ExternalPreviewOptions effectiveOptions = MergePreviewOptionsWithKeyProfiles(options);

        if (IsCriUsmContainer(descriptor) && ExternalVideoModule.SupportsUsmAudioPreview(descriptor, stream))
        {
            return CriUsmParser.CreateAudioPreview(descriptor.FilePath, stream.Id, effectiveOptions, cancellationToken);
        }

        return _registry.CreatePreview(descriptor, stream, effectiveOptions, cancellationToken);
    }

    private ExternalPreviewOptions MergePreviewOptionsWithKeyProfiles(ExternalPreviewOptions? options)
    {
        options ??= new ExternalPreviewOptions();
        if (!_keyProfiles.HasAnyKeys)
        {
            return options;
        }

        var merged = options.KeyProfiles != null && options.KeyProfiles.HasAnyKeys
            ? options.KeyProfiles.Merge(_keyProfiles)
            : _keyProfiles;

        return new ExternalPreviewOptions
        {
            MaxDurationSeconds = options.MaxDurationSeconds,
            MaxPreviewBytes = options.MaxPreviewBytes,
            Limits = options.Limits,
            DecryptionKey = options.DecryptionKey,
            DecryptionSubkey = options.DecryptionSubkey,
            FsbDecryptionKey = options.FsbDecryptionKey,
            FsbCipherMode = options.FsbCipherMode,
            KeyProfiles = merged
        };
    }

    private ExternalExportOptions MergeExportOptionsWithKeyProfiles(ExternalExportOptions? options)
    {
        options ??= new ExternalExportOptions();
        if (!_keyProfiles.HasAnyKeys)
        {
            return options;
        }

        var merged = options.KeyProfiles != null && options.KeyProfiles.HasAnyKeys
            ? options.KeyProfiles.Merge(_keyProfiles)
            : _keyProfiles;

        return new ExternalExportOptions
        {
            WriteMetadataSidecar = options.WriteMetadataSidecar,
            InjectWavSmplLoopChunk = options.InjectWavSmplLoopChunk,
            OverwriteExisting = options.OverwriteExisting,
            DecodeAudioToWav = options.DecodeAudioToWav,
            DecodeVideoAudioToWav = options.DecodeVideoAudioToWav,
            DecryptionKey = options.DecryptionKey,
            DecryptionSubkey = options.DecryptionSubkey,
            FsbDecryptionKey = options.FsbDecryptionKey,
            FsbCipherMode = options.FsbCipherMode,
            KeyProfiles = merged,
            Limits = options.Limits
        };
    }

    public VideoStreamExtractionResult DemuxVideoResource(
        ExternalResourceDescriptor descriptor,
        string outputDirectory,
        VideoStreamExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return new VideoStreamExtractionResult
            {
                Success = false,
                ErrorMessage = "Output directory cannot be empty."
            };
        }

        if (string.IsNullOrWhiteSpace(descriptor.FilePath) || !File.Exists(descriptor.FilePath))
        {
            return new VideoStreamExtractionResult
            {
                Success = false,
                OutputDirectory = Path.GetFullPath(outputDirectory),
                ErrorMessage = $"Video source file not found: '{descriptor.FilePath}'."
            };
        }

        var extractor = ResolveVideoStreamExtractor();
        if (!extractor.CanExtractFormat(descriptor.FormatId) && !IsCriUsmContainer(descriptor))
        {
            return new VideoStreamExtractionResult
            {
                Success = false,
                OutputDirectory = Path.GetFullPath(outputDirectory),
                ErrorMessage = $"Elementary stream demuxing is not supported for format '{descriptor.FormatId}'."
            };
        }

        var mergedProfiles = _keyProfiles.HasAnyKeys
            ? (options?.KeyProfiles != null && options.KeyProfiles.HasAnyKeys
                ? options.KeyProfiles.Merge(_keyProfiles)
                : _keyProfiles)
            : options?.KeyProfiles;
        var effectiveOptions = new VideoStreamExtractionOptions
        {
            Limits = options?.Limits,
            OverwriteExisting = options?.OverwriteExisting ?? false,
            TrackIds = options?.TrackIds,
            WriteMetadataSidecar = options?.WriteMetadataSidecar ?? true,
            DecodeAudioToWav = options?.DecodeAudioToWav ?? false,
            DecryptionKey = options?.DecryptionKey,
            DecryptionSubkey = options?.DecryptionSubkey,
            KeyProfiles = mergedProfiles
        };
        return extractor.ExtractStreams(descriptor.FilePath, outputDirectory, effectiveOptions, cancellationToken);
    }

    public ExternalVideoPreviewResult PrepareVideoPreviewFile(
        ExternalResourceDescriptor descriptor,
        ExternalStreamDescriptor? stream,
        string tempOutputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(descriptor.FilePath) || !File.Exists(descriptor.FilePath))
        {
            string msg = $"Video file not found: '{descriptor.FilePath}'.";
            return new ExternalVideoPreviewResult
            {
                Success = false,
                FormatId = descriptor.FormatId,
                TrackId = stream?.Id,
                Codec = stream?.Codec,
                ErrorMessage = msg,
                Diagnostics = new[]
                {
                    new ExternalDiagnostic("EXT_VIDEO_PREVIEW_MISSING_FILE", ExternalDiagnosticSeverity.Error, msg, descriptor.FilePath)
                }
            };
        }

        if (IsStandardVideoContainer(descriptor))
        {
            bool isProtected = descriptor.IsEncrypted
                || descriptor.ProtectionStatus != ExternalProtectionStatus.None
                || (stream != null && (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None));

            if (isProtected)
            {
                string msg = $"Video container '{descriptor.DisplayName}' is encrypted or protected ({descriptor.ProtectionStatus}) and cannot be previewed without bypassing protection.";
                return new ExternalVideoPreviewResult
                {
                    Success = false,
                    FormatId = descriptor.FormatId,
                    TrackId = stream?.Id,
                    Codec = stream?.Codec,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("VID_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream?.Id ?? descriptor.FilePath)
                    }
                };
            }

            return new ExternalVideoPreviewResult
            {
                Success = true,
                PreviewFilePath = Path.GetFullPath(descriptor.FilePath),
                IsTemporaryFile = false,
                FormatId = descriptor.FormatId,
                TrackId = stream?.Id,
                Codec = stream?.Codec,
                Diagnostics = Array.Empty<ExternalDiagnostic>()
            };
        }

        if (IsCriUsmContainer(descriptor))
        {
            return PrepareCriUsmPreviewFile(descriptor, stream, tempOutputDirectory, cancellationToken);
        }

        string unsupportedMsg = $"Resource '{descriptor.DisplayName}' (format '{descriptor.FormatId}') is not a supported video preview container.";
        return new ExternalVideoPreviewResult
        {
            Success = false,
            FormatId = descriptor.FormatId,
            TrackId = stream?.Id,
            Codec = stream?.Codec,
            ErrorMessage = unsupportedMsg,
            Diagnostics = new[]
            {
                new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED", ExternalDiagnosticSeverity.Loss, unsupportedMsg, descriptor.FilePath)
            }
        };
    }

    public ExternalExportResult ExportResource(
        ExternalResourceDescriptor descriptor,
        string outputDirectory,
        ExternalExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ExportResource(descriptor, outputDirectory, options, streamIdFilter: null, exportRaw: false, cancellationToken);
    }

    public ExternalExportResult ExportResource(
        ExternalResourceDescriptor descriptor,
        string outputDirectory,
        ExternalExportOptions? options,
        string? streamIdFilter,
        bool exportRaw,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return new ExternalExportResult
            {
                Success = false,
                ErrorMessage = "Output directory cannot be empty."
            };
        }

        if (string.IsNullOrWhiteSpace(descriptor.FilePath) || !File.Exists(descriptor.FilePath))
        {
            string msg = $"External resource source file not found: '{descriptor.FilePath}'.";
            return new ExternalExportResult
            {
                Success = false,
                OutputDirectory = Path.GetFullPath(outputDirectory),
                ErrorMessage = msg,
                Diagnostics = new[]
                {
                    new ExternalDiagnostic("EXT_EXPORT_SOURCE_MISSING", ExternalDiagnosticSeverity.Error, msg, descriptor.FilePath)
                }
            };
        }

        options = MergeExportOptionsWithKeyProfiles(options);
        ExternalResourceDescriptor effectiveDescriptor = descriptor;

        if (!string.IsNullOrWhiteSpace(streamIdFilter))
        {
            var matched = FilterStreamsByIdOrName(descriptor.Streams, streamIdFilter);
            if (matched.Count == 0)
            {
                string msg = $"Stream '{streamIdFilter}' was not found in resource '{descriptor.DisplayName}'.";
                return new ExternalExportResult
                {
                    Success = false,
                    OutputDirectory = Path.GetFullPath(outputDirectory),
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_STREAM_NOT_FOUND", ExternalDiagnosticSeverity.Error, msg, streamIdFilter)
                    }
                };
            }

            effectiveDescriptor = CloneDescriptorWithStreams(descriptor, matched);
        }

        if (IsCriUsmContainer(effectiveDescriptor))
        {
            return ExportCriUsmResource(effectiveDescriptor, outputDirectory, options, streamIdFilter, cancellationToken);
        }

        if (exportRaw)
        {
            return ExportRawResource(effectiveDescriptor, outputDirectory, options, cancellationToken);
        }

        return _registry.ExportResource(effectiveDescriptor, outputDirectory, options, cancellationToken);
    }

    public ExternalBatchExportResult ExportBatch(
        IReadOnlyList<ExternalResourceDescriptor> resources,
        string outputDirectory,
        ExternalExportOptions? options = null,
        IProgress<ExternalBatchExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return ExportBatch(
            resources,
            outputDirectory,
            options,
            streamIdFilter: null,
            exportRaw: false,
            progress,
            cancellationToken);
    }

    public ExternalBatchExportResult ExportBatch(
        IReadOnlyList<ExternalResourceDescriptor> resources,
        string outputDirectory,
        ExternalExportOptions? options,
        string? streamIdFilter,
        bool exportRaw,
        IProgress<ExternalBatchExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return ExportBatchCore(
            resources,
            preFailedInspections: null,
            outputDirectory,
            options,
            streamIdFilter,
            exportRaw,
            progress,
            cancellationToken);
    }

    public ExternalBatchExportResult ExportDirectory(
        string rootDirectory,
        string outputDirectory,
        ExternalScanOptions? scanOptions = null,
        ExternalExportOptions? exportOptions = null,
        string? streamIdFilter = null,
        bool exportRaw = false,
        IProgress<ExternalBatchExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var scanResult = ScanDirectory(rootDirectory, scanOptions, loadedAssets: null, cancellationToken);
        return ExportBatchCore(
            scanResult.Resources,
            scanResult.FailedInspections,
            outputDirectory,
            exportOptions,
            streamIdFilter,
            exportRaw,
            progress,
            cancellationToken);
    }

    private ExternalBatchExportResult ExportBatchCore(
        IReadOnlyList<ExternalResourceDescriptor> resources,
        IReadOnlyList<ExternalFailedInspection>? preFailedInspections,
        string outputDirectory,
        ExternalExportOptions? options,
        string? streamIdFilter,
        bool exportRaw,
        IProgress<ExternalBatchExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory cannot be null or empty.", nameof(outputDirectory));
        }

        options ??= new ExternalExportOptions();
        string fullRoot = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullRoot);

        int preFailedCount = preFailedInspections?.Count ?? 0;
        int totalWorkItems = resources.Count + preFailedCount;

        var perResourceResults = new List<ExternalBatchResourceExportEntry>(totalWorkItems);
        var batchDiagnostics = new List<ExternalDiagnostic>();
        var reservedSubdirs = SafePathValidator.CreateReservedPathSet();

        int succeededCount = 0;
        int failedCount = 0;
        int totalFilesExported = 0;
        int totalStreamsExported = 0;
        int completed = 0;

        for (int i = 0; i < resources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resource = resources[i];

            if (resource == null)
            {
                failedCount++;
                completed++;
                var diag = new ExternalDiagnostic(
                    "EXT_BATCH_NULL_RESOURCE",
                    ExternalDiagnosticSeverity.Error,
                    $"Batch entry #{i} is null and cannot be exported.");
                batchDiagnostics.Add(diag);
                perResourceResults.Add(new ExternalBatchResourceExportEntry
                {
                    ResourceId = $"null_{i}",
                    DisplayName = $"null_{i}",
                    Success = false,
                    ErrorMessage = diag.Message,
                    Diagnostics = new[] { diag }
                });
                progress?.Report(new ExternalBatchExportProgress
                {
                    CompletedCount = completed,
                    TotalCount = totalWorkItems,
                    CurrentResourceId = $"null_{i}",
                    CurrentDisplayName = $"null_{i}",
                    LastResourceSucceeded = false,
                    LastErrorMessage = diag.Message
                });
                continue;
            }

            string targetSubdir = ResolveUniqueBatchSubdirectory(fullRoot, resource, i, reservedSubdirs);
            ExternalExportResult exportResult;

            try
            {
                exportResult = ExportResource(resource, targetSubdir, options, streamIdFilter, exportRaw, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var errDiag = new ExternalDiagnostic(
                    "EXT_BATCH_EXPORT_ERROR",
                    ExternalDiagnosticSeverity.Error,
                    $"Unhandled export exception for '{resource.DisplayName}': {ex.Message}",
                    resource.RelativePath ?? resource.FilePath);
                exportResult = new ExternalExportResult
                {
                    Success = false,
                    OutputDirectory = targetSubdir,
                    ErrorMessage = ex.Message,
                    Diagnostics = new[] { errDiag }
                };
            }

            int exportedStreamCount = exportResult.Streams.Count(s => s.Exported);
            int exportedFileCount = CountDistinctExportedFiles(exportResult);

            if (exportResult.Diagnostics.Count > 0)
            {
                batchDiagnostics.AddRange(exportResult.Diagnostics);
            }

            if (exportResult.Success)
            {
                succeededCount++;
                totalFilesExported += exportedFileCount;
                totalStreamsExported += exportedStreamCount;
            }
            else
            {
                failedCount++;
                if (exportResult.Diagnostics.Count == 0 && !string.IsNullOrWhiteSpace(exportResult.ErrorMessage))
                {
                    batchDiagnostics.Add(new ExternalDiagnostic(
                        "EXT_BATCH_EXPORT_ERROR",
                        ExternalDiagnosticSeverity.Error,
                        exportResult.ErrorMessage,
                        resource.RelativePath ?? resource.FilePath));
                }
            }

            perResourceResults.Add(new ExternalBatchResourceExportEntry
            {
                ResourceId = resource.ResourceId,
                ModuleId = resource.ModuleId,
                FormatId = resource.FormatId,
                DisplayName = resource.DisplayName,
                SourcePath = resource.FilePath,
                RelativePath = resource.RelativePath,
                Success = exportResult.Success,
                ExportedFileCount = exportedFileCount,
                ExportedStreamCount = exportedStreamCount,
                OutputDirectory = exportResult.OutputDirectory,
                MetadataSidecarPath = exportResult.MetadataSidecarPath,
                Streams = exportResult.Streams,
                Diagnostics = exportResult.Diagnostics,
                ErrorMessage = exportResult.ErrorMessage
            });

            completed++;
            progress?.Report(new ExternalBatchExportProgress
            {
                CompletedCount = completed,
                TotalCount = totalWorkItems,
                CurrentResourceId = resource.ResourceId,
                CurrentDisplayName = resource.DisplayName,
                LastResourceSucceeded = exportResult.Success,
                LastErrorMessage = exportResult.ErrorMessage
            });
        }

        if (preFailedInspections != null)
        {
            for (int i = 0; i < preFailedInspections.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var failed = preFailedInspections[i];
                failedCount++;
                if (failed.Diagnostics.Count > 0)
                {
                    batchDiagnostics.AddRange(failed.Diagnostics);
                }

                string resourceId = failed.RelativePath ?? Path.GetFileName(failed.FilePath);
                perResourceResults.Add(new ExternalBatchResourceExportEntry
                {
                    ResourceId = resourceId,
                    ModuleId = failed.ModuleId,
                    FormatId = failed.FormatId,
                    DisplayName = failed.DisplayName,
                    SourcePath = failed.FilePath,
                    RelativePath = failed.RelativePath,
                    Success = false,
                    ExportedFileCount = 0,
                    ExportedStreamCount = 0,
                    Diagnostics = failed.Diagnostics,
                    ErrorMessage = failed.ErrorMessage
                });

                completed++;
                progress?.Report(new ExternalBatchExportProgress
                {
                    CompletedCount = completed,
                    TotalCount = totalWorkItems,
                    CurrentResourceId = resourceId,
                    CurrentDisplayName = failed.DisplayName,
                    LastResourceSucceeded = false,
                    LastErrorMessage = failed.ErrorMessage
                });
            }
        }

        string manifestPath = WriteDeterministicBatchManifest(
            fullRoot,
            exportRaw,
            streamIdFilter,
            options.WriteMetadataSidecar,
            succeededCount,
            failedCount,
            totalFilesExported,
            totalStreamsExported,
            perResourceResults,
            batchDiagnostics);

        return new ExternalBatchExportResult
        {
            Success = failedCount == 0,
            OutputDirectory = fullRoot,
            SucceededCount = succeededCount,
            FailedCount = failedCount,
            TotalFilesExported = totalFilesExported,
            TotalStreamsExported = totalStreamsExported,
            ManifestPath = manifestPath,
            PerResourceResults = perResourceResults,
            Diagnostics = batchDiagnostics
        };
    }

    private ExternalVideoPreviewResult PrepareCriUsmPreviewFile(
        ExternalResourceDescriptor descriptor,
        ExternalStreamDescriptor? stream,
        string tempOutputDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tempOutputDirectory))
        {
            const string msg = "Temporary output directory is required to demux CRIWARE USM preview streams.";
            return new ExternalVideoPreviewResult
            {
                Success = false,
                FormatId = ExternalVideoModule.CriUsmFormatId,
                TrackId = stream?.Id,
                Codec = stream?.Codec,
                ErrorMessage = msg,
                Diagnostics = new[]
                {
                    new ExternalDiagnostic("EXT_VIDEO_PREVIEW_INVALID_OUTPUT", ExternalDiagnosticSeverity.Error, msg, descriptor.FilePath)
                }
            };
        }

        string? selectedTrackId = null;

        if (stream != null)
        {
            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                string msg = $"CRIWARE USM stream '{stream.Id}' is encrypted or obfuscated ({stream.ProtectionStatus}); preview demux is skipped without bypassing protection.";
                return new ExternalVideoPreviewResult
                {
                    Success = false,
                    FormatId = ExternalVideoModule.CriUsmFormatId,
                    TrackId = stream.Id,
                    Codec = stream.Codec,
                    IsProtectedOrEncrypted = true,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("VID_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            selectedTrackId = stream.Id;
        }
        else if (descriptor.Streams.Count > 0)
        {
            var candidate = SelectPreferredPreviewStream(descriptor.Streams);
            if (candidate == null)
            {
                bool anyEncrypted = descriptor.IsEncrypted
                    || descriptor.ProtectionStatus != ExternalProtectionStatus.None
                    || descriptor.Streams.Any(s => s.IsEncrypted || s.ProtectionStatus != ExternalProtectionStatus.None);
                string msg = anyEncrypted
                    ? $"All streams in CRIWARE USM '{descriptor.DisplayName}' are encrypted or protected; decryption is not performed."
                    : $"No previewable video or audio stream was found in CRIWARE USM '{descriptor.DisplayName}'.";
                return new ExternalVideoPreviewResult
                {
                    Success = false,
                    FormatId = ExternalVideoModule.CriUsmFormatId,
                    IsProtectedOrEncrypted = anyEncrypted,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            anyEncrypted ? "VID_PREVIEW_PROTECTED" : "EXT_VIDEO_PREVIEW_NO_STREAM",
                            ExternalDiagnosticSeverity.Warning,
                            msg,
                            descriptor.FilePath)
                    }
                };
            }

            selectedTrackId = candidate.Id;
        }
        else
        {
            // Minimal descriptor with no pre-populated streams: inspect header first to pick a single track.
            try
            {
                using var probeFs = new FileStream(descriptor.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var usmDoc = CriUsmParser.Inspect(probeFs, Path.GetFileName(descriptor.FilePath), ExternalResourceLimits.Default, cancellationToken);
                if (usmDoc.IsEncrypted && usmDoc.Tracks.All(t => t.IsEncrypted || t.ProtectionStatus != ExternalProtectionStatus.None))
                {
                    string msg = $"CRIWARE USM '{descriptor.DisplayName}' is encrypted or obfuscated ({usmDoc.ProtectionStatus}); preview demux is skipped without bypassing protection.";
                    var diags = new List<ExternalDiagnostic>(usmDoc.Diagnostics)
                    {
                        new("VID_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, descriptor.FilePath)
                    };
                    return new ExternalVideoPreviewResult
                    {
                        Success = false,
                        FormatId = ExternalVideoModule.CriUsmFormatId,
                        IsProtectedOrEncrypted = true,
                        ErrorMessage = msg,
                        Diagnostics = diags
                    };
                }

                var preferredTrack = usmDoc.Tracks.FirstOrDefault(t => !t.IsEncrypted && t.ProtectionStatus == ExternalProtectionStatus.None && t.Kind == VideoTrackKind.Video && t.PayloadSizeBytes > 0)
                    ?? usmDoc.Tracks.FirstOrDefault(t => !t.IsEncrypted && t.ProtectionStatus == ExternalProtectionStatus.None && t.Kind == VideoTrackKind.Audio && t.PayloadSizeBytes > 0)
                    ?? usmDoc.Tracks.FirstOrDefault(t => !t.IsEncrypted && t.ProtectionStatus == ExternalProtectionStatus.None && t.PayloadSizeBytes > 0);
                selectedTrackId = preferredTrack?.TrackId;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ExternalVideoPreviewResult
                {
                    Success = false,
                    FormatId = ExternalVideoModule.CriUsmFormatId,
                    ErrorMessage = ex.Message,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("CRI_USM_PREVIEW_INSPECT_ERROR", ExternalDiagnosticSeverity.Error, ex.Message, descriptor.FilePath)
                    }
                };
            }
        }

        string fullTempDir = Path.GetFullPath(tempOutputDirectory);
        Directory.CreateDirectory(fullTempDir);

        var extractor = ResolveVideoStreamExtractor();
        var extractOptions = new VideoStreamExtractionOptions
        {
            TrackIds = selectedTrackId != null ? new[] { selectedTrackId } : null,
            WriteMetadataSidecar = false,
            OverwriteExisting = false
        };

        var extractResult = extractor.ExtractStreams(descriptor.FilePath, fullTempDir, extractOptions, cancellationToken);
        if (!extractResult.Success)
        {
            return new ExternalVideoPreviewResult
            {
                Success = false,
                FormatId = ExternalVideoModule.CriUsmFormatId,
                TrackId = selectedTrackId,
                ErrorMessage = extractResult.ErrorMessage ?? "Failed to demux CRIWARE USM stream for preview.",
                Diagnostics = extractResult.Diagnostics
            };
        }

        VideoExtractedTrackEntry? chosen = selectedTrackId != null
            ? extractResult.Tracks.FirstOrDefault(t => string.Equals(t.TrackId, selectedTrackId, StringComparison.OrdinalIgnoreCase))
            : (extractResult.Tracks.FirstOrDefault(t => t.Extracted && t.Kind == VideoTrackKind.Video)
                ?? extractResult.Tracks.FirstOrDefault(t => t.Extracted && t.Kind == VideoTrackKind.Audio)
                ?? extractResult.Tracks.FirstOrDefault(t => t.Extracted)
                ?? extractResult.Tracks.FirstOrDefault());

        if (chosen != null && chosen.Extracted && !string.IsNullOrWhiteSpace(chosen.OutputPath))
        {
            return new ExternalVideoPreviewResult
            {
                Success = true,
                PreviewFilePath = chosen.OutputPath,
                IsTemporaryFile = true,
                FormatId = ExternalVideoModule.CriUsmFormatId,
                TrackId = chosen.TrackId,
                Codec = chosen.Codec,
                Diagnostics = extractResult.Diagnostics
            };
        }

        bool protectedFailure = extractResult.Diagnostics.Any(d =>
                string.Equals(d.Code, "VID_EXTRACT_PROTECTED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.Code, "CRI_USM_OBFUSCATED_TABLE", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(chosen?.SkippedReason)
                && (chosen.SkippedReason.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
                    || chosen.SkippedReason.Contains("obfuscated", StringComparison.OrdinalIgnoreCase)));

        string errorMsg = !string.IsNullOrWhiteSpace(chosen?.SkippedReason)
            ? chosen.SkippedReason
            : (protectedFailure
                ? $"CRIWARE USM '{descriptor.DisplayName}' stream is encrypted or obfuscated and cannot be demuxed."
                : (selectedTrackId != null
                    ? $"Track '{selectedTrackId}' was not found or contained no demuxable stream data in '{descriptor.DisplayName}'."
                    : $"No extractable elementary video or audio stream was found in '{descriptor.DisplayName}'."));

        var finalDiags = new List<ExternalDiagnostic>(extractResult.Diagnostics);
        if (finalDiags.Count == 0)
        {
            finalDiags.Add(new ExternalDiagnostic(
                protectedFailure ? "VID_PREVIEW_PROTECTED" : "CRI_USM_PREVIEW_NO_TRACK",
                ExternalDiagnosticSeverity.Warning,
                errorMsg,
                selectedTrackId ?? descriptor.FilePath));
        }

        return new ExternalVideoPreviewResult
        {
            Success = false,
            FormatId = ExternalVideoModule.CriUsmFormatId,
            TrackId = chosen?.TrackId ?? selectedTrackId,
            Codec = chosen?.Codec ?? stream?.Codec,
            IsProtectedOrEncrypted = protectedFailure,
            ErrorMessage = errorMsg,
            Diagnostics = finalDiags
        };
    }

    private ExternalExportResult ExportCriUsmResource(
        ExternalResourceDescriptor descriptor,
        string outputDirectory,
        ExternalExportOptions options,
        string? streamIdFilter,
        CancellationToken cancellationToken)
    {
        var extractor = ResolveVideoStreamExtractor();
        IReadOnlyCollection<string>? trackIds = !string.IsNullOrWhiteSpace(streamIdFilter)
            ? descriptor.Streams.Select(s => s.Id).ToArray()
            : null;

        var extractResult = extractor.ExtractStreams(
            descriptor.FilePath,
            outputDirectory,
            new VideoStreamExtractionOptions
            {
                Limits = options.Limits,
                OverwriteExisting = options.OverwriteExisting,
                TrackIds = trackIds,
                WriteMetadataSidecar = options.WriteMetadataSidecar,
                DecodeAudioToWav = options.DecodeAudioToWav || options.DecodeVideoAudioToWav,
                DecryptionKey = options.DecryptionKey,
                DecryptionSubkey = options.DecryptionSubkey,
                KeyProfiles = options.KeyProfiles
            },
            cancellationToken);

        var streamEntries = new List<ExternalExportedStreamEntry>(extractResult.Tracks.Count);
        for (int i = 0; i < extractResult.Tracks.Count; i++)
        {
            var track = extractResult.Tracks[i];
            streamEntries.Add(new ExternalExportedStreamEntry
            {
                StreamId = track.TrackId,
                StreamName = track.TrackId,
                Codec = track.Codec,
                Exported = track.Extracted,
                OutputPath = track.OutputPath,
                OutputSizeBytes = track.OutputSizeBytes,
                SkippedReason = track.SkippedReason
            });

            if (track.Extracted
                && !string.IsNullOrWhiteSpace(track.DecodedAudioOutputPath)
                && track.DecodedAudioSizeBytes > 0)
            {
                streamEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = track.TrackId + "_wav",
                    StreamName = track.TrackId + "_wav",
                    Codec = "WAV",
                    Exported = true,
                    OutputPath = track.DecodedAudioOutputPath,
                    OutputSizeBytes = track.DecodedAudioSizeBytes
                });
            }
        }

        return new ExternalExportResult
        {
            Success = extractResult.Success,
            OutputDirectory = extractResult.OutputDirectory,
            MetadataSidecarPath = extractResult.MetadataSidecarPath,
            Streams = streamEntries,
            Diagnostics = extractResult.Diagnostics,
            ErrorMessage = extractResult.ErrorMessage
        };
    }

    private ExternalExportResult ExportRawResource(
        ExternalResourceDescriptor descriptor,
        string outputDirectory,
        ExternalExportOptions options,
        CancellationToken cancellationToken)
    {
        var limits = options.Limits ?? ExternalResourceLimits.Default;
        string fullRoot = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullRoot);

        var fileInfo = new FileInfo(descriptor.FilePath);
        limits.EnsureWithinSizeLimit(fileInfo.Length, Path.GetFileName(descriptor.FilePath));

        var reservedPaths = SafePathValidator.CreateReservedPathSet();
        var exportedEntries = new List<ExternalExportedStreamEntry>();
        var diagnostics = new List<ExternalDiagnostic>();

        if (string.Equals(descriptor.FormatId, WwiseAudioModule.BnkFormatId, StringComparison.OrdinalIgnoreCase)
            && descriptor.Streams.Count > 0)
        {
            ExportRawWwiseBankStreams(descriptor, fullRoot, options, limits, reservedPaths, exportedEntries, diagnostics, cancellationToken);
        }
        else if (string.Equals(descriptor.FormatId, CriwareAudioModule.AcbFormatId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(descriptor.FormatId, CriwareAudioModule.AwbFormatId, StringComparison.OrdinalIgnoreCase))
        {
            ExportRawCriwareAudioStreams(descriptor, fullRoot, options, limits, reservedPaths, exportedEntries, diagnostics, cancellationToken);
        }
        else if (string.Equals(descriptor.FormatId, CriwareAudioModule.CpkFormatId, StringComparison.OrdinalIgnoreCase)
            && descriptor.Streams.Count > 0)
        {
            ExportRawCriwareCpkEntries(descriptor, fullRoot, options, limits, reservedPaths, exportedEntries, diagnostics, cancellationToken);
        }
        else if ((string.Equals(descriptor.FormatId, FmodAudioModule.BankFormatId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(descriptor.FormatId, FmodAudioModule.Fsb5FormatId, StringComparison.OrdinalIgnoreCase))
            && descriptor.Streams.Count > 0)
        {
            ExportRawFmodBankStreams(descriptor, fullRoot, options, limits, reservedPaths, exportedEntries, diagnostics, cancellationToken);
        }
        else
        {
            ExportRawContainerCopy(descriptor, fullRoot, options, reservedPaths, exportedEntries, diagnostics, cancellationToken);
        }

        string? sidecarPath = null;
        if (options.WriteMetadataSidecar)
        {
            sidecarPath = WriteResourceMetadataSidecar(descriptor, fullRoot, options.OverwriteExisting, reservedPaths, exportedEntries, diagnostics);
        }

        ExternalDiagnostic? cpkError = diagnostics.FirstOrDefault(
            d => d.Severity == ExternalDiagnosticSeverity.Error
                && (d.Code == "CRI_CPK_UNSAFE_PATH" || d.Code == "CRI_CPK_RAW_EXPORT_ERROR"));
        return new ExternalExportResult
        {
            Success = cpkError == null,
            OutputDirectory = fullRoot,
            MetadataSidecarPath = sidecarPath,
            Streams = exportedEntries,
            Diagnostics = diagnostics,
            ErrorMessage = cpkError?.Message
        };
    }

    private static void ExportRawCriwareCpkEntries(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        ExternalExportOptions options,
        ExternalResourceLimits limits,
        HashSet<string> reservedPaths,
        List<ExternalExportedStreamEntry> exportedEntries,
        List<ExternalDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(descriptor.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
        var archive = CriwareCpkArchiveReader.Read(fs, limits, options.KeyProfiles, options.DecryptionKey, cancellationToken);
        var allowedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < descriptor.Streams.Count; i++)
        {
            allowedIds.Add(descriptor.Streams[i].Id);
        }

        for (int i = 0; i < archive.Entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.Entries[i];
            string streamId = $"cpk_{entry.Index:D4}_{entry.Id}";
            if (allowedIds.Count > 0 && !allowedIds.Contains(streamId))
            {
                continue;
            }

            string targetPath;
            try
            {
                string validatedPosix = CriwareCpkArchiveReader.ValidateEntryPath(entry);
                string relPath = validatedPosix.Replace('/', Path.DirectorySeparatorChar);
                targetPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, relPath, validateNoSymlinkEscape: true)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, relPath, reservedPaths, checkExistingOnDisk: true);
            }
            catch (InvalidDataException ex)
            {
                string reason = $"Blocked unsafe CPK entry path '{entry.FullPath}': {ex.Message}";
                diagnostics.Add(new ExternalDiagnostic("CRI_CPK_UNSAFE_PATH", ExternalDiagnosticSeverity.Error, reason, streamId));
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = streamId,
                    StreamName = entry.FullPath,
                    Codec = entry.IsCompressed ? "CRILAYLA" : "RAW",
                    Exported = false,
                    SkippedReason = reason
                });
                continue;
            }

            string? parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                SafePathValidator.ValidateTargetWithinRoot(fullRoot, parentDir, allowEqualToRoot: true);
                Directory.CreateDirectory(parentDir);
                SafePathValidator.ValidateTargetWithinRoot(fullRoot, targetPath, allowEqualToRoot: false);
            }

            try
            {
                using var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                long written = CriwareCpkArchiveReader.ExtractEntryToStream(
                    fs,
                    entry,
                    outFs,
                    decompressCrilayla: false,
                    contentXorKey: options.DecryptionKey,
                    cancellationToken: cancellationToken);
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = streamId,
                    StreamName = entry.FullPath,
                    Codec = entry.IsCompressed ? "CRILAYLA" : "RAW",
                    Exported = true,
                    OutputPath = targetPath,
                    OutputSizeBytes = written
                });
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                try
                {
                    if (File.Exists(targetPath))
                    {
                        File.Delete(targetPath);
                    }
                }
                catch
                {
                }

                string reason = $"Failed raw CPK entry extraction for '{entry.FullPath}': {ex.Message}";
                diagnostics.Add(new ExternalDiagnostic("CRI_CPK_RAW_EXPORT_ERROR", ExternalDiagnosticSeverity.Error, reason, streamId));
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = streamId,
                    StreamName = entry.FullPath,
                    Codec = entry.IsCompressed ? "CRILAYLA" : "RAW",
                    Exported = false,
                    SkippedReason = reason
                });
            }
        }
    }

    private static void ExportRawWwiseBankStreams(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        ExternalExportOptions options,
        ExternalResourceLimits limits,
        HashSet<string> reservedPaths,
        List<ExternalExportedStreamEntry> exportedEntries,
        List<ExternalDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(descriptor.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long fileLen = fs.Length;

        for (int i = 0; i < descriptor.Streams.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = descriptor.Streams[i];

            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                string reason = $"Protected stream ({stream.ProtectionStatus}) was not exported.";
                diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                exportedEntries.Add(CreateSkippedEntry(stream, reason));
                continue;
            }

            if (stream.Metadata.TryGetValue("companionWemPath", out var compWemPath)
                && !string.IsNullOrWhiteSpace(compWemPath))
            {
                if (!File.Exists(compWemPath))
                {
                    string reason = $"Companion external WEM file not found: '{compWemPath}'.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_RAW_COMPANION_MISSING", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(CreateSkippedEntry(stream, reason));
                    continue;
                }

                using var compFs = new FileStream(compWemPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
                limits.EnsureWithinSizeLimit(compFs.Length, stream.Id);
                string compStem = BuildSafeStreamStem(stream, i);
                string compTarget = ResolveSafeExportPath(fullRoot, compStem + ".wem", options.OverwriteExisting, reservedPaths);
                CopyFileSlice(compFs, 0, compFs.Length, compTarget, cancellationToken);
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = stream.Id,
                    StreamName = stream.Name,
                    Codec = stream.Codec,
                    Exported = true,
                    OutputPath = compTarget,
                    OutputSizeBytes = compFs.Length
                });
                continue;
            }

            long offset = stream.OffsetBytes;
            long length = stream.SizeBytes;
            if (stream.Metadata.TryGetValue("wemOffset", out var offStr)
                && stream.Metadata.TryGetValue("wemLength", out var lenStr)
                && long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedOff)
                && long.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLen))
            {
                offset = parsedOff;
                length = parsedLen;
            }

            if (offset < 0 || length <= 0 || offset + length > fileLen)
            {
                string reason = $"Wwise stream '{stream.Id}' has invalid raw slice bounds (offset={offset}, length={length}).";
                diagnostics.Add(new ExternalDiagnostic("EXT_RAW_SLICE_INVALID", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                exportedEntries.Add(CreateSkippedEntry(stream, reason));
                continue;
            }

            limits.EnsureWithinSizeLimit(length, stream.Id);
            string stem = BuildSafeStreamStem(stream, i);
            string targetPath = ResolveSafeExportPath(fullRoot, stem + ".wem", options.OverwriteExisting, reservedPaths);
            CopyFileSlice(fs, offset, length, targetPath, cancellationToken);

            exportedEntries.Add(new ExternalExportedStreamEntry
            {
                StreamId = stream.Id,
                StreamName = stream.Name,
                Codec = stream.Codec,
                Exported = true,
                OutputPath = targetPath,
                OutputSizeBytes = length
            });
        }
    }

    private static void ExportRawCriwareAudioStreams(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        ExternalExportOptions options,
        ExternalResourceLimits limits,
        HashSet<string> reservedPaths,
        List<ExternalExportedStreamEntry> exportedEntries,
        List<ExternalDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var openFiles = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        long resolvedEmbeddedAwbOffset = -1;
        long resolvedEmbeddedAwbSize = -1;
        bool probedEmbeddedAwb = false;

        try
        {
            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stream = descriptor.Streams[i];

                if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
                {
                    string reason = $"Protected stream ({stream.ProtectionStatus}) was not exported.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(CreateSkippedEntry(stream, reason));
                    continue;
                }

                if (stream.SizeBytes <= 0 || stream.OffsetBytes < 0)
                {
                    string reason = $"CRIWARE stream '{stream.Id}' has no raw payload slice.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_RAW_SLICE_INVALID", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(CreateSkippedEntry(stream, reason));
                    continue;
                }

                limits.EnsureWithinSizeLimit(stream.SizeBytes, stream.Name);
                string ext = GetCriwareRawExtension(stream.Codec);
                string stem = BuildSafeStreamStem(stream, i);
                stream.Metadata.TryGetValue("awbSource", out string? awbSource);

                if (string.Equals(awbSource, nameof(CriAwbSourceKind.Embedded), StringComparison.OrdinalIgnoreCase))
                {
                    if (!openFiles.TryGetValue(descriptor.FilePath, out var acbFs))
                    {
                        acbFs = new FileStream(descriptor.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
                        openFiles[descriptor.FilePath] = acbFs;
                    }

                    long embOff = -1;
                    long embSize = -1;
                    if (stream.Metadata.TryGetValue("embeddedAwbFileOffset", out string? offStr)
                        && long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedOff)
                        && parsedOff >= 0)
                    {
                        embOff = parsedOff;
                        if (stream.Metadata.TryGetValue("embeddedAwbFileSize", out string? szStr)
                            && long.TryParse(szStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSz)
                            && parsedSz > 0)
                        {
                            embSize = parsedSz;
                        }
                    }
                    else
                    {
                        if (!probedEmbeddedAwb)
                        {
                            probedEmbeddedAwb = true;
                            acbFs.Seek(0, SeekOrigin.Begin);
                            var captured = new Dictionary<string, (long FileOffset, long Length)>(StringComparer.OrdinalIgnoreCase);
                            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AwbFile" };
                            CriUtfTableReader.Read(acbFs, limits, skip, captured, currentDepth: 0);
                            if (captured.TryGetValue("AwbFile", out var range) && range.Length > 0)
                            {
                                resolvedEmbeddedAwbOffset = range.FileOffset;
                                resolvedEmbeddedAwbSize = range.Length;
                            }
                        }

                        embOff = resolvedEmbeddedAwbOffset;
                        embSize = resolvedEmbeddedAwbSize;
                    }

                    if (embOff < 0
                        || (embSize > 0 && stream.OffsetBytes + stream.SizeBytes > embSize)
                        || embOff + stream.OffsetBytes + stream.SizeBytes > acbFs.Length)
                    {
                        string reason = $"Embedded AWB payload slice for '{stream.Id}' is unavailable or out of bounds.";
                        diagnostics.Add(new ExternalDiagnostic("EXT_RAW_SLICE_INVALID", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                        exportedEntries.Add(CreateSkippedEntry(stream, reason));
                        continue;
                    }

                    string targetPath = ResolveSafeExportPath(fullRoot, stem + ext, options.OverwriteExisting, reservedPaths);
                    CopyFileSlice(acbFs, embOff + stream.OffsetBytes, stream.SizeBytes, targetPath, cancellationToken);

                    exportedEntries.Add(new ExternalExportedStreamEntry
                    {
                        StreamId = stream.Id,
                        StreamName = stream.Name,
                        Codec = stream.Codec,
                        Exported = true,
                        OutputPath = targetPath,
                        OutputSizeBytes = stream.SizeBytes
                    });
                    continue;
                }

                string sourceFile = descriptor.FilePath;
                if (string.Equals(awbSource, nameof(CriAwbSourceKind.ExternalCompanion), StringComparison.OrdinalIgnoreCase)
                    && stream.Metadata.TryGetValue("companionAwbPath", out string? companionPath)
                    && !string.IsNullOrWhiteSpace(companionPath))
                {
                    sourceFile = companionPath;
                }

                if (!File.Exists(sourceFile))
                {
                    string reason = $"Companion AWB source file not found: '{sourceFile}'.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_RAW_COMPANION_MISSING", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(CreateSkippedEntry(stream, reason));
                    continue;
                }

                if (!openFiles.TryGetValue(sourceFile, out var srcFs))
                {
                    srcFs = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
                    openFiles[sourceFile] = srcFs;
                }

                if (stream.OffsetBytes + stream.SizeBytes > srcFs.Length)
                {
                    string reason = $"AWB payload slice for '{stream.Id}' exceeds source file length.";
                    diagnostics.Add(new ExternalDiagnostic("EXT_RAW_SLICE_INVALID", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                    exportedEntries.Add(CreateSkippedEntry(stream, reason));
                    continue;
                }

                string outPath = ResolveSafeExportPath(fullRoot, stem + ext, options.OverwriteExisting, reservedPaths);
                CopyFileSlice(srcFs, stream.OffsetBytes, stream.SizeBytes, outPath, cancellationToken);
                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = stream.Id,
                    StreamName = stream.Name,
                    Codec = stream.Codec,
                    Exported = true,
                    OutputPath = outPath,
                    OutputSizeBytes = stream.SizeBytes
                });
            }
        }
        finally
        {
            foreach (var fs in openFiles.Values)
            {
                fs.Dispose();
            }
        }
    }

    private static void ExportRawFmodBankStreams(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        ExternalExportOptions options,
        ExternalResourceLimits limits,
        HashSet<string> reservedPaths,
        List<ExternalExportedStreamEntry> exportedEntries,
        List<ExternalDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(descriptor.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long fileLen = fs.Length;
        var writtenFsbSlices = new Dictionary<(long Offset, long Length), string>();

        for (int i = 0; i < descriptor.Streams.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = descriptor.Streams[i];

            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                string reason = $"Protected stream ({stream.ProtectionStatus}) was not exported.";
                diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                exportedEntries.Add(CreateSkippedEntry(stream, reason));
                continue;
            }

            if (!stream.Metadata.TryGetValue("fsbOffset", out var offStr)
                || !stream.Metadata.TryGetValue("fsbLength", out var lenStr)
                || !long.TryParse(offStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fsbOffset)
                || !long.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fsbLength)
                || fsbOffset < 0
                || fsbLength <= 0
                || fsbOffset + fsbLength > fileLen)
            {
                string reason = $"FMOD stream '{stream.Id}' has invalid raw FSB5 slice bounds.";
                diagnostics.Add(new ExternalDiagnostic("EXT_RAW_SLICE_INVALID", ExternalDiagnosticSeverity.Warning, reason, stream.Id));
                exportedEntries.Add(CreateSkippedEntry(stream, reason));
                continue;
            }

            limits.EnsureWithinSizeLimit(fsbLength, stream.Id);
            var key = (fsbOffset, fsbLength);
            if (!writtenFsbSlices.TryGetValue(key, out string? targetPath))
            {
                string stem = BuildSafeStreamStem(stream, i);
                targetPath = ResolveSafeExportPath(fullRoot, stem + ".fsb", options.OverwriteExisting, reservedPaths);
                CopyFileSlice(fs, fsbOffset, fsbLength, targetPath, cancellationToken);
                writtenFsbSlices[key] = targetPath;
            }

            exportedEntries.Add(new ExternalExportedStreamEntry
            {
                StreamId = stream.Id,
                StreamName = stream.Name,
                Codec = stream.Codec,
                Exported = true,
                OutputPath = targetPath,
                OutputSizeBytes = fsbLength
            });
        }
    }

    private static void ExportRawContainerCopy(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        ExternalExportOptions options,
        HashSet<string> reservedPaths,
        List<ExternalExportedStreamEntry> exportedEntries,
        List<ExternalDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (descriptor.IsEncrypted || descriptor.ProtectionStatus != ExternalProtectionStatus.None)
        {
            string reason = $"Protected resource '{descriptor.DisplayName}' ({descriptor.ProtectionStatus}) was not exported.";
            diagnostics.Add(new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, reason, descriptor.ResourceId));
            exportedEntries.Add(new ExternalExportedStreamEntry
            {
                StreamId = descriptor.ResourceId,
                StreamName = descriptor.DisplayName,
                Codec = descriptor.FormatId,
                Exported = false,
                SkippedReason = reason
            });
            return;
        }

        string fileName = Path.GetFileName(descriptor.FilePath);
        string ext = ExternalDiscoveryInput.NormalizeExtension(fileName);
        string stem = DefaultExternalResourceExporter.SanitizeFileNameSegment(
            !string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(fileName))
                ? Path.GetFileNameWithoutExtension(fileName)
                : descriptor.DisplayName);
        string safeFileName = string.IsNullOrEmpty(ext) ? stem + ".bin" : stem + ext;
        string targetPath = ResolveSafeExportPath(fullRoot, safeFileName, options.OverwriteExisting, reservedPaths);

        long writtenBytes;
        using (var src = new FileStream(descriptor.FilePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 131072,
            Options = FileOptions.SequentialScan
        }))
        using (var dst = new FileStream(targetPath, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 131072,
            Options = FileOptions.SequentialScan
        }))
        {
            src.CopyTo(dst, 131072);
            writtenBytes = dst.Length;
        }
        exportedEntries.Add(new ExternalExportedStreamEntry
        {
            StreamId = descriptor.Streams.Count == 1 ? descriptor.Streams[0].Id : descriptor.ResourceId,
            StreamName = descriptor.Streams.Count == 1 ? descriptor.Streams[0].Name : fileName,
            Codec = descriptor.Streams.Count == 1 ? descriptor.Streams[0].Codec : descriptor.FormatId,
            Exported = true,
            OutputPath = targetPath,
            OutputSizeBytes = writtenBytes
        });
    }

    private IExternalVideoStreamExtractor ResolveVideoStreamExtractor()
    {
        if (_registry.GetModule(ExternalVideoModule.DefaultModuleId) is ExternalVideoModule registeredVideo)
        {
            return registeredVideo.StreamExtractor;
        }

        return new ExternalVideoModule().StreamExtractor;
    }

    private static string WriteResourceMetadataSidecar(
        ExternalResourceDescriptor descriptor,
        string fullRoot,
        bool overwriteExisting,
        HashSet<string> reservedPaths,
        IReadOnlyList<ExternalExportedStreamEntry> exportedEntries,
        IReadOnlyList<ExternalDiagnostic> diagnostics)
    {
        string baseName = !string.IsNullOrWhiteSpace(descriptor.DisplayName)
            ? descriptor.DisplayName
            : Path.GetFileNameWithoutExtension(descriptor.FilePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "external_resource";
        }

        string sidecarName = DefaultExternalResourceExporter.SanitizeFileNameSegment(baseName) + ".metadata.json";
        string sidecarPath = ResolveSafeExportPath(fullRoot, sidecarName, overwriteExisting, reservedPaths);

        var payload = new
        {
            schemaVersion = 1,
            resource = descriptor,
            exportedStreams = exportedEntries,
            diagnostics
        };

        WriteNormalizedJson(sidecarPath, payload);
        return sidecarPath;
    }

    private static string WriteDeterministicBatchManifest(
        string fullRoot,
        bool exportRaw,
        string? streamIdFilter,
        bool writeMetadataSidecar,
        int succeededCount,
        int failedCount,
        int totalFilesExported,
        int totalStreamsExported,
        IReadOnlyList<ExternalBatchResourceExportEntry> entries,
        IReadOnlyList<ExternalDiagnostic> diagnostics)
    {
        string manifestPath = SafePathValidator.ResolveSafeOutputPath(fullRoot, BatchExportManifestFileName);

        var manifestResources = new List<object>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var streamRows = new List<object>(entry.Streams.Count);
            for (int s = 0; s < entry.Streams.Count; s++)
            {
                var st = entry.Streams[s];
                streamRows.Add(new
                {
                    streamId = st.StreamId,
                    streamName = st.StreamName,
                    codec = st.Codec,
                    exported = st.Exported,
                    relativeOutputPath = string.IsNullOrWhiteSpace(st.OutputPath)
                        ? null
                        : TryComputeRelativePosixPath(fullRoot, st.OutputPath),
                    loopChunkWritten = st.LoopChunkWritten,
                    outputSizeBytes = st.OutputSizeBytes,
                    skippedReason = st.SkippedReason
                });
            }

            manifestResources.Add(new
            {
                resourceId = entry.ResourceId,
                moduleId = entry.ModuleId,
                formatId = entry.FormatId,
                displayName = entry.DisplayName,
                sourceRelativePath = !string.IsNullOrWhiteSpace(entry.RelativePath)
                    ? entry.RelativePath.Replace('\\', '/')
                    : Path.GetFileName(entry.SourcePath),
                success = entry.Success,
                exportedFileCount = entry.ExportedFileCount,
                exportedStreamCount = entry.ExportedStreamCount,
                relativeOutputDirectory = string.IsNullOrWhiteSpace(entry.OutputDirectory)
                    ? null
                    : TryComputeRelativePosixPath(fullRoot, entry.OutputDirectory),
                relativeMetadataSidecarPath = string.IsNullOrWhiteSpace(entry.MetadataSidecarPath)
                    ? null
                    : TryComputeRelativePosixPath(fullRoot, entry.MetadataSidecarPath),
                errorMessage = entry.ErrorMessage,
                streams = streamRows,
                diagnostics = entry.Diagnostics
            });
        }

        var payload = new
        {
            schemaVersion = 1,
            exportRaw,
            streamIdFilter,
            writeMetadataSidecar,
            succeededCount,
            failedCount,
            totalFilesExported,
            totalStreamsExported,
            resources = manifestResources,
            diagnostics
        };

        WriteNormalizedJson(manifestPath, payload);
        return manifestPath;
    }

    private static void WriteNormalizedJson(string targetPath, object payload)
    {
        string json = JsonSerializer.Serialize(payload, DeterministicJsonOptions)
            .Replace("\r\n", "\n")
            .Replace("\r", "\n");
        File.WriteAllText(targetPath, json, Utf8NoBom);
    }

    private static ExternalMiddlewareScanResult BuildScanResult(
        ExternalDiscoveryReport report,
        ExternalProjectAssociationReport? associationReport,
        IReadOnlyList<ExternalFailedInspection> failedInspections)
    {
        var byModule = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byFormat = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalStreams = 0;
        int decodableStreams = 0;
        int encryptedResources = 0;

        for (int i = 0; i < report.Resources.Count; i++)
        {
            var res = report.Resources[i];
            if (!string.IsNullOrEmpty(res.ModuleId))
            {
                byModule[res.ModuleId] = byModule.TryGetValue(res.ModuleId, out int mc) ? mc + 1 : 1;
            }

            if (!string.IsNullOrEmpty(res.FormatId))
            {
                byFormat[res.FormatId] = byFormat.TryGetValue(res.FormatId, out int fc) ? fc + 1 : 1;
            }

            if (res.IsEncrypted || res.ProtectionStatus != ExternalProtectionStatus.None)
            {
                encryptedResources++;
            }

            totalStreams += res.Streams.Count;
            for (int s = 0; s < res.Streams.Count; s++)
            {
                if (res.Streams[s].IsDecodable && !res.Streams[s].IsEncrypted)
                {
                    decodableStreams++;
                }
            }
        }

        return new ExternalMiddlewareScanResult
        {
            DiscoveryReport = report,
            AssociationReport = associationReport,
            Resources = report.Resources,
            FailedInspections = failedInspections,
            ScannedFileCount = report.ScannedFileCount,
            SkippedFileCount = report.SkippedFileCount,
            DetectedCount = report.Detections.Count,
            ResourceCount = report.Resources.Count,
            FailedInspectionCount = failedInspections.Count,
            TotalStreamCount = totalStreams,
            DecodableStreamCount = decodableStreams,
            EncryptedResourceCount = encryptedResources,
            DiagnosticCount = report.Diagnostics.Count,
            ResourceCountsByModule = byModule,
            ResourceCountsByFormat = byFormat
        };
    }

    private static bool IsStandardVideoContainer(ExternalResourceDescriptor descriptor)
    {
        if (!string.IsNullOrWhiteSpace(descriptor.FormatId) && StandardVideoFormatIds.Contains(descriptor.FormatId))
        {
            return true;
        }

        string ext = ExternalDiscoveryInput.NormalizeExtension(descriptor.FilePath);
        return !string.IsNullOrEmpty(ext) && StandardVideoExtensions.Contains(ext);
    }

    private static bool IsCriUsmContainer(ExternalResourceDescriptor descriptor)
    {
        if (string.Equals(descriptor.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(ExternalDiscoveryInput.NormalizeExtension(descriptor.FilePath), ".usm", StringComparison.OrdinalIgnoreCase);
    }

    private static ExternalStreamDescriptor? SelectPreferredPreviewStream(IReadOnlyList<ExternalStreamDescriptor> streams)
    {
        ExternalStreamDescriptor? firstAudio = null;
        ExternalStreamDescriptor? firstOther = null;

        for (int i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            if (s.IsEncrypted || s.ProtectionStatus != ExternalProtectionStatus.None)
            {
                continue;
            }

            s.Metadata.TryGetValue("trackKind", out string? trackKind);
            bool isVideo = string.Equals(trackKind, nameof(VideoTrackKind.Video), StringComparison.OrdinalIgnoreCase)
                || s.Id.StartsWith("video_", StringComparison.OrdinalIgnoreCase);
            if (isVideo)
            {
                return s;
            }

            bool isAudio = string.Equals(trackKind, nameof(VideoTrackKind.Audio), StringComparison.OrdinalIgnoreCase)
                || s.Id.StartsWith("audio_", StringComparison.OrdinalIgnoreCase);
            if (isAudio && firstAudio == null)
            {
                firstAudio = s;
            }
            else if (firstOther == null)
            {
                firstOther = s;
            }
        }

        return firstAudio ?? firstOther;
    }

    private static IReadOnlyList<ExternalStreamDescriptor> FilterStreamsByIdOrName(
        IReadOnlyList<ExternalStreamDescriptor> streams,
        string streamIdFilter)
    {
        var byId = streams
            .Where(s => string.Equals(s.Id, streamIdFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (byId.Length > 0)
        {
            return byId;
        }

        return streams
            .Where(s => string.Equals(s.Name, streamIdFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static ExternalResourceDescriptor CloneDescriptorWithStreams(
        ExternalResourceDescriptor source,
        IReadOnlyList<ExternalStreamDescriptor> streams)
    {
        return new ExternalResourceDescriptor
        {
            ResourceId = source.ResourceId,
            ModuleId = source.ModuleId,
            FormatId = source.FormatId,
            DisplayName = source.DisplayName,
            Kind = source.Kind,
            FilePath = source.FilePath,
            RelativePath = source.RelativePath,
            FileSizeBytes = source.FileSizeBytes,
            DetectionConfidence = source.DetectionConfidence,
            IsEncrypted = source.IsEncrypted,
            ProtectionStatus = source.ProtectionStatus,
            CompanionPaths = source.CompanionPaths,
            Streams = streams,
            Events = source.Events,
            Associations = source.Associations,
            Metadata = source.Metadata,
            Diagnostics = source.Diagnostics
        };
    }

    private static string ResolveUniqueBatchSubdirectory(
        string fullRoot,
        ExternalResourceDescriptor resource,
        int index,
        HashSet<string> reservedSubdirs)
    {
        string relativeCandidate;
        if (!string.IsNullOrWhiteSpace(resource.RelativePath))
        {
            string normalized = resource.RelativePath.Replace('\\', '/');
            string[] rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var safeSegments = new List<string>(rawSegments.Length);
            for (int i = 0; i < rawSegments.Length; i++)
            {
                string seg = i == rawSegments.Length - 1
                    ? Path.GetFileNameWithoutExtension(rawSegments[i])
                    : rawSegments[i];
                if (string.IsNullOrWhiteSpace(seg))
                {
                    seg = rawSegments[i];
                }

                safeSegments.Add(DefaultExternalResourceExporter.SanitizeFileNameSegment(seg));
            }

            relativeCandidate = safeSegments.Count > 0
                ? string.Join('/', safeSegments)
                : $"resource_{index:D4}";
        }
        else
        {
            string stem = !string.IsNullOrWhiteSpace(resource.DisplayName)
                ? resource.DisplayName
                : Path.GetFileNameWithoutExtension(resource.FilePath);
            relativeCandidate = DefaultExternalResourceExporter.SanitizeFileNameSegment(
                string.IsNullOrWhiteSpace(stem) ? $"resource_{index:D4}" : stem);
        }

        return SafePathValidator.ReserveUniqueSafeOutputPath(
            fullRoot,
            relativeCandidate,
            reservedSubdirs,
            checkExistingOnDisk: false);
    }

    private static int CountDistinctExportedFiles(ExternalExportResult result)
    {
        var files = new HashSet<string>(SafePathValidator.PathComparer);
        for (int i = 0; i < result.Streams.Count; i++)
        {
            var st = result.Streams[i];
            if (st.Exported && !string.IsNullOrWhiteSpace(st.OutputPath))
            {
                files.Add(Path.GetFullPath(st.OutputPath));
            }
        }

        if (!string.IsNullOrWhiteSpace(result.MetadataSidecarPath))
        {
            files.Add(Path.GetFullPath(result.MetadataSidecarPath));
        }

        return files.Count;
    }

    private static string BuildSafeStreamStem(ExternalStreamDescriptor stream, int index)
    {
        string raw = !string.IsNullOrWhiteSpace(stream.Name)
            ? stream.Name
            : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"stream_{index:D4}");
        return DefaultExternalResourceExporter.SanitizeFileNameSegment(raw);
    }

    private static string GetCriwareRawExtension(string codec)
    {
        if (string.Equals(codec, "ADX", StringComparison.OrdinalIgnoreCase)) return ".adx";
        if (string.Equals(codec, "HCA", StringComparison.OrdinalIgnoreCase)) return ".hca";
        if (string.Equals(codec, "WAV", StringComparison.OrdinalIgnoreCase)) return ".wav";
        return ".bin";
    }

    private static string ResolveSafeExportPath(
        string fullRoot,
        string safeFileName,
        bool overwriteExisting,
        HashSet<string> reservedPaths)
    {
        return overwriteExisting
            ? SafePathValidator.ResolveSafeOutputPath(fullRoot, safeFileName)
            : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, safeFileName, reservedPaths, checkExistingOnDisk: true);
    }

    private static void CopyFileSlice(
        FileStream source,
        long offset,
        long length,
        string targetPath,
        CancellationToken cancellationToken)
    {
        source.Seek(offset, SeekOrigin.Begin);
        int bufLen = (int)Math.Min(Math.Max(length, 1L), 64 * 1024);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufLen);
        long remaining = length;

        try
        {
            using var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(remaining, buffer.Length);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of file while exporting raw external middleware slice.");
                }

                dst.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ExternalExportedStreamEntry CreateSkippedEntry(ExternalStreamDescriptor stream, string reason) => new()
    {
        StreamId = stream.Id,
        StreamName = stream.Name,
        Codec = stream.Codec,
        Exported = false,
        SkippedReason = reason
    };

    private static string? TryComputeRelativePosixPath(string fullRoot, string candidatePath)
    {
        try
        {
            string fullCandidate = Path.GetFullPath(candidatePath);
            if (SafePathValidator.IsPathWithinRoot(fullRoot, fullCandidate, allowEqualToRoot: true))
            {
                return Path.GetRelativePath(fullRoot, fullCandidate).Replace('\\', '/');
            }
        }
        catch
        {
        }

        return Path.GetFileName(candidatePath);
    }
}
