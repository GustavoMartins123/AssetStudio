#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.ExternalMiddleware
{
    public sealed class ExternalModuleMatrixEntry
    {
        public string ModuleId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public ExternalModuleCapability Capabilities { get; init; }
        public IReadOnlyList<string> SupportedExtensions { get; init; } = Array.Empty<string>();
        public ExternalModuleLicenseInfo LicenseInfo { get; init; } = new(string.Empty, "UNKNOWN", false, false, string.Empty);
        public bool HasDetector { get; init; }
        public bool HasContainerReader { get; init; }
        public bool HasAudioDecoder { get; init; }
        public bool HasPreviewer { get; init; }
        public bool HasExporter { get; init; }
    }

    public sealed class ExternalScanOptions
    {
        public ExternalResourceLimits? Limits { get; init; }
        public bool Recursive { get; init; } = true;
        public bool InspectMatchedContainers { get; init; } = true;
        public bool ProbeUnknownExtensions { get; init; } = false;
        public int HeaderProbeBytes { get; init; } = ExternalDiscoveryInput.DefaultHeaderProbeBytes;
    }

    public sealed class ExternalDiscoveryReport
    {
        public string RootDirectory { get; init; } = string.Empty;
        public int ScannedFileCount { get; init; }
        public int SkippedFileCount { get; init; }
        public IReadOnlyList<ExternalDetectionResult> Detections { get; init; } = Array.Empty<ExternalDetectionResult>();
        public IReadOnlyList<ExternalResourceDescriptor> Resources { get; init; } = Array.Empty<ExternalResourceDescriptor>();
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public IReadOnlyList<ExternalModuleMatrixEntry> ModuleMatrix { get; init; } = Array.Empty<ExternalModuleMatrixEntry>();
    }

    /// <summary>
    /// Thread-safe registry and fault-isolated execution coordinator for external middleware modules.
    /// Module exceptions are always caught and reported as diagnostics so a failing or missing module
    /// never disrupts Unity asset loading or other registered modules.
    /// </summary>
    public sealed class ExternalMiddlewareRegistry
    {
        private readonly object _sync = new();
        private readonly List<IExternalMiddlewareModule> _modules = new();
        private readonly Dictionary<string, IExternalMiddlewareModule> _modulesById = new(StringComparer.OrdinalIgnoreCase);

        public ExternalMiddlewareRegistry(IEnumerable<IExternalMiddlewareModule>? modules = null)
        {
            if (modules != null)
            {
                foreach (var module in modules)
                {
                    if (module != null)
                    {
                        Register(module);
                    }
                }
            }
        }

        public static ExternalMiddlewareRegistry CreateEmpty() => new();

        private static readonly (string Name, string FullName)[] BuiltInModuleTypeNames =
        {
            ("AuxiliaryDataModule", "AssetStudio.ExternalMiddleware.Auxiliary.AuxiliaryDataModule"),
            ("CriwareAudioModule", "AssetStudio.ExternalMiddleware.Criware.CriwareAudioModule"),
            ("FmodAudioModule", "AssetStudio.ExternalMiddleware.Fmod.FmodAudioModule"),
            ("ExternalVideoModule", "AssetStudio.ExternalMiddleware.Video.ExternalVideoModule"),
            ("WwiseAudioModule", "AssetStudio.ExternalMiddleware.Wwise.WwiseAudioModule")
        };

        /// <summary>
        /// Creates a registry populated with all built-in middleware modules
        /// (such as FMOD, Wwise, and CRIWARE modules) plus any caller-supplied additional modules.
        /// Instantiation failures are isolated so registry creation never throws for a broken module.
        /// </summary>
        public static ExternalMiddlewareRegistry CreateDefault(
            IEnumerable<IExternalMiddlewareModule>? additionalModules = null,
            ICollection<ExternalDiagnostic>? startupDiagnostics = null)
        {
            var registry = new ExternalMiddlewareRegistry();
            var assembly = typeof(ExternalMiddlewareRegistry).Assembly;

            for (int i = 0; i < BuiltInModuleTypeNames.Length; i++)
            {
                var entry = BuiltInModuleTypeNames[i];
                try
                {
                    var moduleType = assembly.GetType(entry.FullName, throwOnError: false);
                    if (moduleType == null)
                    {
                        startupDiagnostics?.Add(new ExternalDiagnostic(
                            "EXT_MODULE_INIT_ERROR",
                            ExternalDiagnosticSeverity.Warning,
                            $"Failed to locate built-in middleware module '{entry.Name}'.",
                            entry.FullName));
                        continue;
                    }

                    if (Activator.CreateInstance(moduleType) is IExternalMiddlewareModule module)
                    {
                        registry.Register(module);
                    }
                }
                catch (Exception ex)
                {
                    startupDiagnostics?.Add(new ExternalDiagnostic(
                        "EXT_MODULE_INIT_ERROR",
                        ExternalDiagnosticSeverity.Warning,
                        $"Failed to initialize built-in middleware module '{entry.Name}': {ex.Message}",
                        entry.FullName));
                }
            }

            if (additionalModules != null)
            {
                foreach (var module in additionalModules)
                {
                    if (module != null)
                    {
                        registry.Register(module);
                    }
                }
            }

            return registry;
        }

        public IReadOnlyList<IExternalMiddlewareModule> Modules
        {
            get
            {
                lock (_sync)
                {
                    return _modules.ToArray();
                }
            }
        }

        public void Register(IExternalMiddlewareModule module)
        {
            ArgumentNullException.ThrowIfNull(module);
            if (string.IsNullOrWhiteSpace(module.ModuleId))
            {
                throw new ArgumentException("ModuleId cannot be null or whitespace.", nameof(module));
            }

            lock (_sync)
            {
                if (_modulesById.TryGetValue(module.ModuleId, out var existing))
                {
                    int idx = _modules.IndexOf(existing);
                    if (idx >= 0)
                    {
                        _modules[idx] = module;
                    }
                    else
                    {
                        _modules.Add(module);
                    }
                    _modulesById[module.ModuleId] = module;
                }
                else
                {
                    _modules.Add(module);
                    _modulesById[module.ModuleId] = module;
                }
            }
        }

        public bool Unregister(string moduleId)
        {
            if (string.IsNullOrWhiteSpace(moduleId))
            {
                return false;
            }

            lock (_sync)
            {
                if (_modulesById.Remove(moduleId, out var existing))
                {
                    _modules.Remove(existing);
                    return true;
                }
                return false;
            }
        }

        public IExternalMiddlewareModule? GetModule(string moduleId)
        {
            if (string.IsNullOrWhiteSpace(moduleId))
            {
                return null;
            }

            lock (_sync)
            {
                return _modulesById.TryGetValue(moduleId, out var module) ? module : null;
            }
        }

        public IReadOnlyList<ExternalModuleMatrixEntry> GetCapabilityAndLicenseMatrix()
        {
            var snapshot = Modules;
            var result = new List<ExternalModuleMatrixEntry>(snapshot.Count);
            foreach (var module in snapshot)
            {
                IReadOnlyList<string> extensions = Array.Empty<string>();
                try
                {
                    var rawExts = module.Detector?.SupportedExtensions;
                    if (rawExts != null && rawExts.Count > 0)
                    {
                        extensions = rawExts
                            .Select(ExternalDiscoveryInput.NormalizeExtension)
                            .Where(e => !string.IsNullOrEmpty(e))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                    }
                }
                catch
                {
                    extensions = Array.Empty<string>();
                }

                result.Add(new ExternalModuleMatrixEntry
                {
                    ModuleId = module.ModuleId,
                    DisplayName = module.DisplayName,
                    Capabilities = module.Capabilities,
                    SupportedExtensions = extensions,
                    LicenseInfo = module.LicenseInfo,
                    HasDetector = module.Detector != null,
                    HasContainerReader = module.ContainerReader != null,
                    HasAudioDecoder = module.AudioDecoder != null,
                    HasPreviewer = module.Previewer != null || module.AudioDecoder != null,
                    HasExporter = module.Exporter != null || module.AudioDecoder != null
                });
            }

            return result;
        }

        public ExternalDetectionResult? Detect(
            ExternalDiscoveryInput input,
            out IReadOnlyList<ExternalDiagnostic> diagnostics)
        {
            ArgumentNullException.ThrowIfNull(input);

            var snapshot = Modules;
            var diagList = new List<ExternalDiagnostic>();
            ExternalDetectionResult? best = null;

            foreach (var module in snapshot)
            {
                var detector = module.Detector;
                if (detector == null)
                {
                    continue;
                }

                ExternalDetectionResult? candidate;
                try
                {
                    candidate = detector.Detect(input);
                }
                catch (Exception ex)
                {
                    diagList.Add(new ExternalDiagnostic(
                        "EXT_MODULE_DETECTION_ERROR",
                        ExternalDiagnosticSeverity.Warning,
                        $"Detector for module '{module.ModuleId}' threw {ex.GetType().Name}: {ex.Message}",
                        input.FilePath));
                    continue;
                }

                if (candidate == null || !candidate.IsMatch)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(candidate.ModuleId))
                {
                    candidate = new ExternalDetectionResult
                    {
                        IsMatch = candidate.IsMatch,
                        ModuleId = module.ModuleId,
                        FormatId = candidate.FormatId,
                        DisplayName = candidate.DisplayName,
                        Kind = candidate.Kind,
                        Confidence = candidate.Confidence,
                        MatchedBySignature = candidate.MatchedBySignature,
                        MatchedByExtension = candidate.MatchedByExtension,
                        Evidence = candidate.Evidence,
                        Diagnostic = candidate.Diagnostic
                    };
                }

                if (best == null || IsBetterDetection(candidate, best))
                {
                    best = candidate;
                }
            }

            diagnostics = diagList;
            return best;
        }

        public ExternalContainerReadResult InspectInput(
            ExternalDiscoveryInput input,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            limits ??= ExternalResourceLimits.Default;

            var diagnostics = new List<ExternalDiagnostic>();

            try
            {
                limits.EnsureWithinSizeLimit(input.FileSizeBytes, input.FileName);
            }
            catch (ExternalResourceLimitException ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_LIMIT_EXCEEDED",
                    ExternalDiagnosticSeverity.Error,
                    ex.Message,
                    input.FilePath));
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = ex.Message
                };
            }

            var detection = Detect(input, out var detectDiags);
            if (detectDiags.Count > 0)
            {
                diagnostics.AddRange(detectDiags);
            }

            if (detection == null || !detection.IsMatch)
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = $"No external middleware module recognized '{input.FileName}'."
                };
            }

            var module = GetModule(detection.ModuleId);
            if (module == null || module.ContainerReader == null)
            {
                var fallback = new ExternalResourceDescriptor
                {
                    ResourceId = input.RelativePath ?? input.FilePath,
                    ModuleId = detection.ModuleId,
                    FormatId = detection.FormatId,
                    DisplayName = string.IsNullOrWhiteSpace(detection.DisplayName) ? input.FileName : detection.DisplayName,
                    Kind = detection.Kind,
                    FilePath = input.FilePath,
                    RelativePath = input.RelativePath,
                    FileSizeBytes = input.FileSizeBytes,
                    DetectionConfidence = detection.Confidence,
                    Diagnostics = diagnostics
                };
                return new ExternalContainerReadResult
                {
                    Success = true,
                    Resource = fallback,
                    Diagnostics = diagnostics
                };
            }

            try
            {
                var readResult = module.ContainerReader.ReadContainer(input, limits, cancellationToken);
                if (readResult.Diagnostics.Count > 0)
                {
                    diagnostics.AddRange(readResult.Diagnostics);
                }

                return new ExternalContainerReadResult
                {
                    Success = readResult.Success,
                    Resource = readResult.Resource,
                    Diagnostics = diagnostics,
                    ErrorMessage = readResult.ErrorMessage
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ExternalResourceLimitException ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_LIMIT_EXCEEDED",
                    ExternalDiagnosticSeverity.Error,
                    ex.Message,
                    input.FilePath));
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = ex.Message
                };
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_MODULE_READ_ERROR",
                    ExternalDiagnosticSeverity.Error,
                    $"Container reader for module '{module.ModuleId}' threw {ex.GetType().Name}: {ex.Message}",
                    input.FilePath));
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = diagnostics,
                    ErrorMessage = ex.Message
                };
            }
        }

        public ExternalContainerReadResult InspectFile(
            string filePath,
            string? projectRoot = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = "File path cannot be empty."
                };
            }

            if (!string.IsNullOrWhiteSpace(projectRoot)
                && !SafePathValidator.TryValidateNoSymlinkEscape(projectRoot, filePath, out string? pathError))
            {
                var diag = new ExternalDiagnostic(
                    "EXT_UNSAFE_PATH",
                    ExternalDiagnosticSeverity.Warning,
                    pathError ?? $"Blocked unsafe file path '{filePath}'.",
                    filePath);
                return new ExternalContainerReadResult
                {
                    Success = false,
                    Diagnostics = new[] { diag },
                    ErrorMessage = diag.Message
                };
            }

            if (!File.Exists(filePath))
            {
                return new ExternalContainerReadResult
                {
                    Success = false,
                    ErrorMessage = $"External file not found: '{filePath}'."
                };
            }

            var input = ExternalDiscoveryInput.FromFile(filePath, projectRoot);
            return InspectInput(input, limits, cancellationToken);
        }

        public ExternalDiscoveryReport ScanDirectory(
            string rootDirectory,
            ExternalScanOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory cannot be null or empty.", nameof(rootDirectory));
            }

            string fullRoot = Path.GetFullPath(rootDirectory);
            options ??= new ExternalScanOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;

            var diagnostics = new List<ExternalDiagnostic>();
            var detections = new List<ExternalDetectionResult>();
            var resources = new List<ExternalResourceDescriptor>();

            if (!Directory.Exists(fullRoot))
            {
                diagnostics.Add(new ExternalDiagnostic(
                    "EXT_SCAN_ROOT_MISSING",
                    ExternalDiagnosticSeverity.Error,
                    $"Scan root directory does not exist: '{fullRoot}'.",
                    fullRoot));

                return new ExternalDiscoveryReport
                {
                    RootDirectory = fullRoot,
                    Diagnostics = diagnostics,
                    ModuleMatrix = GetCapabilityAndLicenseMatrix()
                };
            }

            var registeredExtensions = CollectRegisteredExtensions();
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

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(currentDir);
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
                foreach (string file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Unrelated files (Unity bundles, executables, configs) are never opened, so they are
                    // skipped cheaply and never count against the entry limit: large game folders with
                    // hundreds of thousands of files must still reach their middleware containers.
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
                        diagnostics.Add(new ExternalDiagnostic(
                            "EXT_SCAN_FILE_ERROR",
                            ExternalDiagnosticSeverity.Warning,
                            $"Failed to probe '{file}': {ex.Message}",
                            file));
                        continue;
                    }

                    var detection = Detect(input, out var detectDiags);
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
                        var readResult = InspectInput(input, limits, cancellationToken);
                        if (readResult.Diagnostics.Count > 0)
                        {
                            diagnostics.AddRange(readResult.Diagnostics);
                        }

                        if (readResult.Success && readResult.Resource != null)
                        {
                            resources.Add(readResult.Resource);
                        }
                    }
                }

                if (!options.Recursive || entryLimitReached)
                {
                    continue;
                }

                IEnumerable<string> subDirs;
                try
                {
                    subDirs = Directory.EnumerateDirectories(currentDir);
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

                foreach (string subDir in subDirs)
                {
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

            return new ExternalDiscoveryReport
            {
                RootDirectory = fullRoot,
                ScannedFileCount = scannedFiles,
                SkippedFileCount = skippedFiles,
                Detections = detections,
                Resources = resources,
                Diagnostics = diagnostics,
                ModuleMatrix = GetCapabilityAndLicenseMatrix()
            };
        }

        public ExternalPreviewResult CreatePreview(
            ExternalResourceDescriptor descriptor,
            ExternalStreamDescriptor stream,
            ExternalPreviewOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            ArgumentNullException.ThrowIfNull(stream);

            var module = GetModule(descriptor.ModuleId);
            if (module == null)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"Middleware module '{descriptor.ModuleId}' is not registered."
                };
            }

            IExternalResourcePreviewer? previewer = module.Previewer
                ?? (module.AudioDecoder != null ? new DefaultExternalResourcePreviewer(module.AudioDecoder) : null);

            if (previewer == null)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"Module '{module.ModuleId}' does not support audio preview."
                };
            }

            try
            {
                var input = ExternalDiscoveryInput.FromFile(descriptor.FilePath);
                return previewer.CreatePreview(input, stream, options, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ExternalPreviewResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = $"Preview failed in module '{module.ModuleId}': {ex.Message}",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            "EXT_MODULE_PREVIEW_ERROR",
                            ExternalDiagnosticSeverity.Error,
                            ex.Message,
                            stream.Id)
                    }
                };
            }
        }

        public ExternalExportResult ExportResource(
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(descriptor);

            var module = GetModule(descriptor.ModuleId);
            if (module == null)
            {
                return new ExternalExportResult
                {
                    Success = false,
                    ErrorMessage = $"Middleware module '{descriptor.ModuleId}' is not registered."
                };
            }

            IExternalResourceExporter exporter = module.Exporter
                ?? new DefaultExternalResourceExporter(module.AudioDecoder);

            try
            {
                var input = File.Exists(descriptor.FilePath)
                    ? ExternalDiscoveryInput.FromFile(descriptor.FilePath)
                    : new ExternalDiscoveryInput
                    {
                        FilePath = descriptor.FilePath,
                        RelativePath = descriptor.RelativePath,
                        Extension = ExternalDiscoveryInput.NormalizeExtension(descriptor.FilePath),
                        FileSizeBytes = descriptor.FileSizeBytes
                    };
                return exporter.Export(input, descriptor, outputDirectory, options, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ExternalExportResult
                {
                    Success = false,
                    OutputDirectory = outputDirectory,
                    ErrorMessage = $"Export failed in module '{module.ModuleId}': {ex.Message}",
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic(
                            "EXT_MODULE_EXPORT_ERROR",
                            ExternalDiagnosticSeverity.Error,
                            ex.Message,
                            descriptor.FilePath)
                    }
                };
            }
        }

        private HashSet<string> CollectRegisteredExtensions()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var module in Modules)
            {
                try
                {
                    var exts = module.Detector?.SupportedExtensions;
                    if (exts == null)
                    {
                        continue;
                    }

                    foreach (string ext in exts)
                    {
                        string normalized = ExternalDiscoveryInput.NormalizeExtension(ext);
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            set.Add(normalized);
                        }
                    }
                }
                catch
                {
                    // Ignore broken detector metadata during extension collection
                }
            }
            return set;
        }

        private static bool IsBetterDetection(ExternalDetectionResult candidate, ExternalDetectionResult current)
        {
            if (candidate.MatchedBySignature != current.MatchedBySignature)
            {
                return candidate.MatchedBySignature;
            }

            if (Math.Abs(candidate.Confidence - current.Confidence) > 1e-6)
            {
                return candidate.Confidence > current.Confidence;
            }

            return candidate.Evidence.Count > current.Evidence.Count;
        }
    }

    /// <summary>
    /// Shared directory-walk helpers for external middleware scans. Tracks the resolved identity of every
    /// visited directory so in-root directory symlinks or junctions that point back at an ancestor (or at a
    /// directory that was already scanned) cannot make a scan loop or revisit the same tree repeatedly.
    /// </summary>
    public static class ExternalScanTraversal
    {
        public const string RevisitDiagnosticCode = "EXT_SCAN_DIRECTORY_REVISIT";

        public static HashSet<string> CreateVisitedDirectorySet() => new(SafePathValidator.PathComparer);

        /// <summary>
        /// Records <paramref name="directory"/> as visited using its link-resolved identity.
        /// Returns false when the same physical directory was already visited during this scan.
        /// </summary>
        public static bool TryMarkDirectoryVisited(HashSet<string> visited, string directory)
        {
            ArgumentNullException.ThrowIfNull(visited);
            return visited.Add(GetDirectoryIdentity(directory));
        }

        public static ExternalDiagnostic CreateRevisitDiagnostic(string directory)
        {
            return new ExternalDiagnostic(
                RevisitDiagnosticCode,
                ExternalDiagnosticSeverity.Info,
                $"Skipped directory '{directory}' because it resolves to a directory that was already scanned (directory link cycle or alias).",
                directory);
        }

        /// <summary>
        /// Returns the normalized full path of <paramref name="directory"/>, following a directory symbolic link
        /// or junction to its final target when the directory itself is a link.
        /// </summary>
        public static string GetDirectoryIdentity(string directory)
        {
            string full = Path.GetFullPath(directory);
            try
            {
                var info = new DirectoryInfo(full);
                if (info.LinkTarget != null)
                {
                    FileSystemInfo? finalTarget = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (finalTarget != null)
                    {
                        full = Path.GetFullPath(finalTarget.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to the lexical identity; containment is still enforced by SafePathValidator.
            }

            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && full.Length <= root.Length)
            {
                return full;
            }

            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
