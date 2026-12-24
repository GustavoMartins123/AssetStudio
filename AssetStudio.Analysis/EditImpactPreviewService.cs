#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Editing;

namespace AssetStudio.Analysis;

public enum SourceFileHashCheckStatus
{
    Matched = 0,
    Mismatch = 1,
    FileMissing = 2,
    SkippedNoExpectedHash = 3,
    Unreadable = 4
}

public sealed class SourceFileHashCheckResult
{
    public string FilePath { get; init; } = string.Empty;
    public string? ExpectedSha256 { get; init; }
    public string? ActualSha256 { get; init; }
    public long? ActualByteLength { get; init; }
    public DateTimeOffset? LastWriteTimeUtc { get; init; }
    public SourceFileHashCheckStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;

    public bool IsBlocking => Status is SourceFileHashCheckStatus.Mismatch
        or SourceFileHashCheckStatus.FileMissing
        or SourceFileHashCheckStatus.Unreadable;
}

public sealed class CommandValidationPreview
{
    public string CommandId { get; init; } = string.Empty;
    public AssetEditCommandKind Kind { get; init; }
    public string TargetScopedKey { get; init; } = string.Empty;
    public string TargetAssetName { get; init; } = string.Empty;
    public ClassIDType TargetClassId { get; init; }
    public string FieldPath { get; init; } = string.Empty;
    public ImpactOperationKind MappedImpactOperation { get; init; }
    public EditSupportLevel SupportLevel { get; init; }
    public bool IsValid { get; init; }
    public string CapabilityReason { get; init; } = string.Empty;
    public IReadOnlyList<string> InvariantRequirements { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AssetEditValidationIssue> Issues { get; init; } = Array.Empty<AssetEditValidationIssue>();
}

public sealed class PreWriteEditImpactPreview
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool CanCommit { get; init; }
    public IReadOnlyList<string> BlockingIssues { get; init; } = Array.Empty<string>();
    public IReadOnlyList<CommandValidationPreview> CommandValidations { get; init; } = Array.Empty<CommandValidationPreview>();
    public IReadOnlyList<AssetImpactReport> ImpactReports { get; init; } = Array.Empty<AssetImpactReport>();
    public IReadOnlyList<AssetGraphNode> AllProvenDirectConsumers { get; init; } = Array.Empty<AssetGraphNode>();
    public IReadOnlyList<AssetGraphNode> AllProvenTransitiveConsumers { get; init; } = Array.Empty<AssetGraphNode>();
    public IReadOnlyList<AssetDependencyEdge> AllHeuristicAssociations { get; init; } = Array.Empty<AssetDependencyEdge>();
    public IReadOnlyList<string> AffectedExternalFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SourceFileHashCheckResult> SourceFileHashChecks { get; init; } = Array.Empty<SourceFileHashCheckResult>();
    public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string ToSummaryString()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Pre-Write Edit Impact Preview (Schema v{SchemaVersion}): CanCommit={CanCommit}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Commands validated: {CommandValidations.Count} (valid={CommandValidations.Count(static c => c.IsValid)}, blocked={CommandValidations.Count(static c => !c.IsValid)})"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Source file hash checks: {SourceFileHashChecks.Count} (blocking={SourceFileHashChecks.Count(static h => h.IsBlocking)})"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Proven direct consumers: {AllProvenDirectConsumers.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Proven transitive consumers: {AllProvenTransitiveConsumers.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Heuristic associations (unproven): {AllHeuristicAssociations.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Affected external files: {AffectedExternalFiles.Count}"));

        if (AffectedExternalFiles.Count > 0)
        {
            sb.AppendLine($"    Files: {string.Join(", ", AffectedExternalFiles)}");
        }

        if (BlockingIssues.Count > 0)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  Blocking issues ({BlockingIssues.Count}):"));
            for (int i = 0; i < BlockingIssues.Count; i++)
            {
                sb.AppendLine($"    - {BlockingIssues[i]}");
            }
        }

        for (int i = 0; i < ImpactReports.Count; i++)
        {
            sb.AppendLine(ImpactReports[i].ToSummaryString());
        }

        return sb.ToString().TrimEnd();
    }

    public string ToJson(bool indented = true)
    {
        return JsonSerializer.Serialize(this, indented ? IndentedJsonOptions : CompactJsonOptions);
    }
}

public sealed class EditImpactPreviewOptions
{
    public AssetEditCapabilityRegistry? CapabilityRegistry { get; init; }
    public IReadOnlyDictionary<string, string>? ExpectedSourceFileSha256ByPath { get; init; }
    public string? BaseDirectory { get; init; }
    public bool AllowExperimentalCommands { get; init; }
    public bool TreatMissingGraphTargetAsBlocking { get; init; }
}

/// <summary>
/// Pre-write edit validation, concurrent disk-hash verification, and dependency impact preview
/// service combining <see cref="AssetEditCommand"/>, <see cref="AssetEditCapabilityRegistry"/>,
/// <see cref="AssetDependencyGraph"/>, and <see cref="AssetImpactAnalyzer"/>.
/// </summary>
public static class EditImpactPreviewService
{
    private sealed class LoadedFileIndex
    {
        private readonly Dictionary<string, List<SerializedFile>> _byScope;
        private readonly Dictionary<string, List<SerializedFile>> _byOriginalPath;
        private readonly Dictionary<string, List<SerializedFile>> _byFileName;
        private readonly List<SerializedFile> _allFiles;
        private readonly Dictionary<SerializedFile, string> _graphScopeByFile;

        public LoadedFileIndex(
            IReadOnlyList<SerializedFile> loadedFiles,
            AssetDependencyGraph graph,
            string? baseDirectory,
            StringComparer pathComparer)
        {
            _byScope = new Dictionary<string, List<SerializedFile>>(ScopedAssetKey.ScopeComparer);
            _byOriginalPath = new Dictionary<string, List<SerializedFile>>(pathComparer);
            _byFileName = new Dictionary<string, List<SerializedFile>>(StringComparer.OrdinalIgnoreCase);
            _allFiles = new List<SerializedFile>(loadedFiles.Count);
            _graphScopeByFile = new Dictionary<SerializedFile, string>(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < loadedFiles.Count; i++)
            {
                var sf = loadedFiles[i];
                if (sf == null)
                {
                    continue;
                }

                _allFiles.Add(sf);

                string graphScope = graph.GetFileScopeKey(sf);
                _graphScopeByFile[sf] = graphScope;
                AddUnique(_byScope, graphScope, sf);

                string canonicalScope = AssetEditTarget.ComputeCanonicalFileScopeKey(sf, baseDirectory);
                if (!string.Equals(canonicalScope, graphScope, ScopedAssetKey.ScopeComparison))
                {
                    AddUnique(_byScope, canonicalScope, sf);
                }

                if (!string.IsNullOrWhiteSpace(sf.originalPath))
                {
                    AddUnique(_byOriginalPath, NormalizeDiskPath(sf.originalPath), sf);
                }

                if (!string.IsNullOrWhiteSpace(sf.fileName))
                {
                    AddUnique(_byFileName, sf.fileName, sf);
                }
            }
        }

        public bool TryResolveTargetObject(
            AssetEditTarget target,
            out SerializedFile? matchedFile,
            out Object? matchedObject)
        {
            matchedFile = null;
            matchedObject = null;

            if (ScopedAssetKey.TryParse(target.ScopedKey, out var parsedKey)
                && _byScope.TryGetValue(parsedKey.FileScopeKey, out var scopeMatches))
            {
                for (int i = 0; i < scopeMatches.Count; i++)
                {
                    var sf = scopeMatches[i];
                    if (sf.TryGetObject(target.PathId, out var obj) && obj != null)
                    {
                        matchedFile = sf;
                        matchedObject = obj;
                        return true;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(target.ContainerFilePath))
            {
                string normContainer = NormalizeDiskPath(target.ContainerFilePath);
                if (_byOriginalPath.TryGetValue(normContainer, out var pathMatches))
                {
                    for (int i = 0; i < pathMatches.Count; i++)
                    {
                        var sf = pathMatches[i];
                        bool nameMatches = string.IsNullOrWhiteSpace(target.SerializedFileName)
                            || string.Equals(sf.fileName, target.SerializedFileName, StringComparison.OrdinalIgnoreCase);
                        if (nameMatches && sf.TryGetObject(target.PathId, out var obj) && obj != null)
                        {
                            matchedFile = sf;
                            matchedObject = obj;
                            return true;
                        }
                    }
                }
            }

            List<SerializedFile> candidates = !string.IsNullOrWhiteSpace(target.SerializedFileName)
                ? (_byFileName.TryGetValue(target.SerializedFileName, out var byName) ? byName : new List<SerializedFile>(0))
                : _allFiles;

            SerializedFile? candidateFile = null;
            Object? candidateObj = null;
            int matchCount = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                var sf = candidates[i];
                if (sf.TryGetObject(target.PathId, out var obj) && obj != null)
                {
                    candidateFile = sf;
                    candidateObj = obj;
                    matchCount++;
                    if (matchCount > 1)
                    {
                        return false;
                    }
                }
            }

            if (matchCount == 1)
            {
                matchedFile = candidateFile;
                matchedObject = candidateObj;
                return true;
            }

            return false;
        }

        public ScopedAssetKey ResolveGraphKey(AssetEditTarget target, SerializedFile resolvedFile, Object resolvedObject, AssetDependencyGraph graph)
        {
            if (ScopedAssetKey.TryParse(target.ScopedKey, out var parsed) && graph.TryGetNodeId(parsed, out _))
            {
                return parsed;
            }

            if (_graphScopeByFile.TryGetValue(resolvedFile, out string? scope))
            {
                return new ScopedAssetKey(scope, resolvedObject.m_PathID);
            }

            return graph.GetAssetKey(resolvedObject);
        }

        private static void AddUnique(Dictionary<string, List<SerializedFile>> map, string key, SerializedFile file)
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<SerializedFile>(1) { file };
                map[key] = list;
                return;
            }

            if (!list.Contains(file))
            {
                list.Add(file);
            }
        }
    }

    public static ImpactOperationKind MapCommandKindToImpactOperation(
        AssetEditCommandKind kind,
        AssetEditCommand? command = null)
    {
        if (command?.AfterState.Metadata.TryGetValue("changesIdentity", out string? changesIdentity) == true
            && string.Equals(changesIdentity, "true", StringComparison.OrdinalIgnoreCase))
        {
            return ImpactOperationKind.ChangeIdentity;
        }

        return kind switch
        {
            AssetEditCommandKind.ReplaceTextAsset => ImpactOperationKind.Replace,
            AssetEditCommandKind.ReplaceTexture2D => ImpactOperationKind.Replace,
            AssetEditCommandKind.ReplaceAudioClip => ImpactOperationKind.Replace,
            AssetEditCommandKind.ReplaceRawObjectPayload => ImpactOperationKind.Replace,
            AssetEditCommandKind.ModifyMaterialProperty => ImpactOperationKind.Modify,
            AssetEditCommandKind.ModifyTransform => ImpactOperationKind.Modify,
            AssetEditCommandKind.ModifyMonoBehaviourField => ImpactOperationKind.Modify,
            AssetEditCommandKind.ModifyAnimationClip => ImpactOperationKind.Modify,
            AssetEditCommandKind.GenericSerializedField => ImpactOperationKind.Modify,
            _ => ImpactOperationKind.Modify
        };
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        using var fs = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static Dictionary<string, string> CaptureSourceFileFingerprints(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var map = new Dictionary<string, string>(comparer);
        foreach (string path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(path);
            if (!map.ContainsKey(fullPath))
            {
                map[fullPath] = ComputeFileSha256Hex(fullPath);
            }
        }
        return map;
    }

    public static PreWriteEditImpactPreview GeneratePreview(
        IReadOnlyList<AssetEditCommand> commands,
        IReadOnlyList<SerializedFile> loadedFiles,
        AssetDependencyGraph graph,
        EditImpactPreviewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(loadedFiles);
        ArgumentNullException.ThrowIfNull(graph);

        var effectiveOptions = options ?? new EditImpactPreviewOptions();
        var registry = effectiveOptions.CapabilityRegistry ?? AssetEditCapabilityRegistry.Default;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var blockingIssues = new List<string>();
        var seenBlocking = new HashSet<string>(StringComparer.Ordinal);
        void AddBlocking(string message)
        {
            if (!string.IsNullOrWhiteSpace(message) && seenBlocking.Add(message))
            {
                blockingIssues.Add(message);
            }
        }

        var expectedHashes = new Dictionary<string, string>(pathComparer);
        if (effectiveOptions.ExpectedSourceFileSha256ByPath != null)
        {
            foreach (var kv in effectiveOptions.ExpectedSourceFileSha256ByPath)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    expectedHashes[NormalizeDiskPath(kv.Key)] = kv.Value.Trim().ToLowerInvariant();
                }
            }
        }

        var probeCache = new Dictionary<string, ContainerCapabilityProbeResult>(pathComparer);
        ContainerCapabilityProbeResult? GetProbe(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }
            string normalized = NormalizeDiskPath(path);
            if (!probeCache.TryGetValue(normalized, out var cached))
            {
                cached = AssetEditCapabilityRegistry.ProbeContainerCapabilities(normalized);
                probeCache[normalized] = cached;
            }
            return cached;
        }

        var fileIndex = new LoadedFileIndex(loadedFiles, graph, effectiveOptions.BaseDirectory, pathComparer);
        var commandPreviews = new List<CommandValidationPreview>(commands.Count);
        var targetsByOperation = new Dictionary<ImpactOperationKind, HashSet<ScopedAssetKey>>();
        var referencedContainerPaths = new HashSet<string>(pathComparer);
        foreach (string key in expectedHashes.Keys)
        {
            referencedContainerPaths.Add(key);
        }

        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (cmd == null)
            {
                AddBlocking($"Command at index {i} is null.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(cmd.Target.ContainerFilePath))
            {
                string normContainer = NormalizeDiskPath(cmd.Target.ContainerFilePath);
                referencedContainerPaths.Add(normContainer);

                if (cmd.BeforeState.Metadata.TryGetValue("sourceFileSha256", out string? cmdExpectedHash)
                    && !string.IsNullOrWhiteSpace(cmdExpectedHash)
                    && !expectedHashes.ContainsKey(normContainer))
                {
                    expectedHashes[normContainer] = cmdExpectedHash.Trim().ToLowerInvariant();
                }
            }

            ImpactOperationKind opKind = MapCommandKindToImpactOperation(cmd.Kind, cmd);

            if (!fileIndex.TryResolveTargetObject(cmd.Target, out SerializedFile? sf, out Object? obj))
            {
                string notFoundMsg = $"Command '{cmd.CommandId}' target '{cmd.Target.ScopedKey}' ({cmd.Target.ClassId}#{cmd.Target.PathId}) was not found in loaded SerializedFiles.";
                var missingIssue = new AssetEditValidationIssue(
                    "TARGET_OBJECT_NOT_FOUND",
                    AssetEditValidationSeverity.Error,
                    notFoundMsg,
                    cmd.FieldPath);
                commandPreviews.Add(new CommandValidationPreview
                {
                    CommandId = cmd.CommandId,
                    Kind = cmd.Kind,
                    TargetScopedKey = cmd.Target.ScopedKey,
                    TargetAssetName = cmd.Target.AssetName,
                    TargetClassId = cmd.Target.ClassId,
                    FieldPath = cmd.FieldPath,
                    MappedImpactOperation = opKind,
                    SupportLevel = EditSupportLevel.ReadOnly,
                    IsValid = false,
                    CapabilityReason = notFoundMsg,
                    Issues = new[] { missingIssue }
                });
                AddBlocking(notFoundMsg);

                if (ScopedAssetKey.TryParse(cmd.Target.ScopedKey, out var fallbackKey))
                {
                    AddTargetForOperation(targetsByOperation, opKind, fallbackKey);
                }
                continue;
            }

            string diskPath = !string.IsNullOrWhiteSpace(cmd.Target.ContainerFilePath)
                ? cmd.Target.ContainerFilePath
                : sf!.originalPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                referencedContainerPaths.Add(NormalizeDiskPath(diskPath));
            }

            ContainerCapabilityProbeResult? probe = !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath)
                ? GetProbe(diskPath)
                : null;

            var validation = cmd.Validate(
                obj!,
                sf!,
                registry,
                compressionKind: probe?.CompressionKind,
                storageKind: probe?.StorageKind);

            bool effectivelyValid = validation.IsValid;
            var effectiveIssues = new List<AssetEditValidationIssue>(validation.Issues);

            if (validation.SupportLevel == EditSupportLevel.Experimental
                && !cmd.AllowExperimental
                && !effectiveOptions.AllowExperimentalCommands)
            {
                effectivelyValid = false;
                if (!effectiveIssues.Any(static issue => issue.Code == "CAPABILITY_EXPERIMENTAL" && issue.Severity == AssetEditValidationSeverity.Error))
                {
                    effectiveIssues.Add(new AssetEditValidationIssue(
                        "CAPABILITY_EXPERIMENTAL",
                        AssetEditValidationSeverity.Error,
                        $"Command '{cmd.CommandId}' requires experimental opt-in: {validation.CapabilityAssessment?.Reason}",
                        cmd.FieldPath));
                }
            }
            else if (validation.SupportLevel == EditSupportLevel.Experimental
                     && effectiveOptions.AllowExperimentalCommands
                     && !cmd.AllowExperimental)
            {
                for (int idx = 0; idx < effectiveIssues.Count; idx++)
                {
                    if (effectiveIssues[idx].Code == "CAPABILITY_EXPERIMENTAL"
                        && effectiveIssues[idx].Severity == AssetEditValidationSeverity.Error)
                    {
                        effectiveIssues[idx] = effectiveIssues[idx] with { Severity = AssetEditValidationSeverity.Warning };
                    }
                }
                effectivelyValid = !effectiveIssues.Any(static issue => issue.Severity == AssetEditValidationSeverity.Error);
            }

            if (!effectivelyValid)
            {
                foreach (var issue in effectiveIssues)
                {
                    if (issue.Severity == AssetEditValidationSeverity.Error)
                    {
                        AddBlocking($"[{cmd.CommandId}] {issue.Message}");
                    }
                }
            }

            ScopedAssetKey resolvedGraphKey = fileIndex.ResolveGraphKey(cmd.Target, sf!, obj!, graph);
            AddTargetForOperation(targetsByOperation, opKind, resolvedGraphKey);

            commandPreviews.Add(new CommandValidationPreview
            {
                CommandId = cmd.CommandId,
                Kind = cmd.Kind,
                TargetScopedKey = resolvedGraphKey.FormattedKey,
                TargetAssetName = string.IsNullOrWhiteSpace(cmd.Target.AssetName)
                    ? AssetEditTarget.ExtractAssetName(obj)
                    : cmd.Target.AssetName,
                TargetClassId = cmd.Target.ClassId,
                FieldPath = cmd.FieldPath,
                MappedImpactOperation = opKind,
                SupportLevel = validation.SupportLevel,
                IsValid = effectivelyValid,
                CapabilityReason = validation.CapabilityAssessment?.Reason ?? string.Empty,
                InvariantRequirements = validation.CapabilityAssessment?.InvariantRequirements ?? Array.Empty<string>(),
                Issues = effectiveIssues
            });
        }

        var hashChecks = new List<SourceFileHashCheckResult>(referencedContainerPaths.Count);
        foreach (string containerPath in referencedContainerPaths.OrderBy(static p => p, pathComparer))
        {
            expectedHashes.TryGetValue(containerPath, out string? expectedSha);
            var check = CheckSourceFileHash(containerPath, expectedSha);
            hashChecks.Add(check);
            if (check.IsBlocking)
            {
                AddBlocking(check.Message);
            }
        }

        var impactReports = new List<AssetImpactReport>(targetsByOperation.Count);
        foreach (var opKind in targetsByOperation.Keys.OrderBy(static k => (int)k))
        {
            var keys = targetsByOperation[opKind];
            if (keys.Count == 0)
            {
                continue;
            }

            var report = AssetImpactAnalyzer.Analyze(graph, keys, opKind);
            impactReports.Add(report);

            if (effectiveOptions.TreatMissingGraphTargetAsBlocking)
            {
                foreach (var warning in report.AmbiguousOrBrokenWarnings)
                {
                    if (warning.Kind == ImpactWarningKind.TargetNotFound)
                    {
                        AddBlocking(warning.Message);
                    }
                }
            }
        }

        IReadOnlyList<AssetGraphNode> allDirect;
        IReadOnlyList<AssetGraphNode> allTransitive;
        IReadOnlyList<AssetDependencyEdge> allHeuristics;
        IReadOnlyList<string> affectedExternals;

        if (impactReports.Count == 0)
        {
            allDirect = Array.Empty<AssetGraphNode>();
            allTransitive = Array.Empty<AssetGraphNode>();
            allHeuristics = Array.Empty<AssetDependencyEdge>();
            affectedExternals = Array.Empty<string>();
        }
        else if (impactReports.Count == 1)
        {
            var single = impactReports[0];
            allDirect = single.ProvenDirectConsumers;
            allTransitive = single.ProvenTransitiveConsumers;
            allHeuristics = single.HeuristicAssociations;
            affectedExternals = single.AffectedExternalFiles;
        }
        else
        {
            var directMap = new Dictionary<ScopedAssetKey, AssetGraphNode>();
            var transitiveMap = new Dictionary<ScopedAssetKey, AssetGraphNode>();
            var heuristicList = new List<AssetDependencyEdge>();
            var seenHeuristics = new HashSet<(ScopedAssetKey Source, ScopedAssetKey? Target, string Relation)>();
            var affectedExternalSet = new HashSet<string>(ScopedAssetKey.ScopeComparer);

            for (int i = 0; i < impactReports.Count; i++)
            {
                var report = impactReports[i];
                for (int d = 0; d < report.ProvenDirectConsumers.Count; d++)
                {
                    var node = report.ProvenDirectConsumers[d];
                    directMap.TryAdd(node.Key, node);
                }

                for (int t = 0; t < report.ProvenTransitiveConsumers.Count; t++)
                {
                    var node = report.ProvenTransitiveConsumers[t];
                    transitiveMap.TryAdd(node.Key, node);
                }

                for (int h = 0; h < report.HeuristicAssociations.Count; h++)
                {
                    var edge = report.HeuristicAssociations[h];
                    if (edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch
                        && seenHeuristics.Add((edge.Source, edge.Target, edge.RelationLabel)))
                    {
                        heuristicList.Add(edge);
                    }
                }

                for (int e = 0; e < report.AffectedExternalFiles.Count; e++)
                {
                    affectedExternalSet.Add(report.AffectedExternalFiles[e]);
                }
            }

            allDirect = directMap.Values.OrderBy(static n => n.Key).ToArray();
            allTransitive = transitiveMap.Values.OrderBy(static n => n.Key).ToArray();
            heuristicList.Sort(static (a, b) =>
            {
                int cmp = a.Source.CompareTo(b.Source);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.RelationLabel, b.RelationLabel, StringComparison.Ordinal);
                if (cmp != 0) return cmp;
                if (a.Target.HasValue && b.Target.HasValue)
                {
                    return a.Target.Value.CompareTo(b.Target.Value);
                }
                return a.Target.HasValue.CompareTo(b.Target.HasValue);
            });
            allHeuristics = heuristicList;
            affectedExternals = affectedExternalSet.OrderBy(static s => s, ScopedAssetKey.ScopeComparer).ToArray();
        }

        return new PreWriteEditImpactPreview
        {
            SchemaVersion = PreWriteEditImpactPreview.CurrentSchemaVersion,
            CanCommit = blockingIssues.Count == 0,
            BlockingIssues = blockingIssues,
            CommandValidations = commandPreviews,
            ImpactReports = impactReports,
            AllProvenDirectConsumers = allDirect,
            AllProvenTransitiveConsumers = allTransitive,
            AllHeuristicAssociations = allHeuristics,
            AffectedExternalFiles = affectedExternals,
            SourceFileHashChecks = hashChecks,
            GeneratedUtc = DateTimeOffset.UtcNow
        };
    }

    private static SourceFileHashCheckResult CheckSourceFileHash(string containerPath, string? expectedSha)
    {
        if (!File.Exists(containerPath))
        {
            return new SourceFileHashCheckResult
            {
                FilePath = containerPath,
                ExpectedSha256 = expectedSha,
                Status = SourceFileHashCheckStatus.FileMissing,
                Message = $"Source container file is missing on disk: '{containerPath}'."
            };
        }

        try
        {
            var info = new FileInfo(containerPath);
            string actualSha = ComputeFileSha256Hex(containerPath);

            if (string.IsNullOrWhiteSpace(expectedSha))
            {
                return new SourceFileHashCheckResult
                {
                    FilePath = containerPath,
                    ExpectedSha256 = null,
                    ActualSha256 = actualSha,
                    ActualByteLength = info.Length,
                    LastWriteTimeUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    Status = SourceFileHashCheckStatus.SkippedNoExpectedHash,
                    Message = $"No expected fingerprint provided for '{containerPath}'; live SHA-256 is {actualSha}."
                };
            }

            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                return new SourceFileHashCheckResult
                {
                    FilePath = containerPath,
                    ExpectedSha256 = expectedSha,
                    ActualSha256 = actualSha,
                    ActualByteLength = info.Length,
                    LastWriteTimeUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    Status = SourceFileHashCheckStatus.Mismatch,
                    Message = $"Concurrent modification detected on '{containerPath}': expected SHA-256 {expectedSha}, actual on-disk SHA-256 {actualSha}."
                };
            }

            return new SourceFileHashCheckResult
            {
                FilePath = containerPath,
                ExpectedSha256 = expectedSha,
                ActualSha256 = actualSha,
                ActualByteLength = info.Length,
                LastWriteTimeUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                Status = SourceFileHashCheckStatus.Matched,
                Message = $"Source file '{containerPath}' matches expected SHA-256 {actualSha}."
            };
        }
        catch (Exception ex)
        {
            return new SourceFileHashCheckResult
            {
                FilePath = containerPath,
                ExpectedSha256 = expectedSha,
                Status = SourceFileHashCheckStatus.Unreadable,
                Message = $"Failed to hash source file '{containerPath}': {ex.Message}"
            };
        }
    }

    private static void AddTargetForOperation(
        Dictionary<ImpactOperationKind, HashSet<ScopedAssetKey>> map,
        ImpactOperationKind op,
        ScopedAssetKey key)
    {
        if (!map.TryGetValue(op, out var set))
        {
            set = new HashSet<ScopedAssetKey>();
            map[op] = set;
        }
        set.Add(key);
    }

    private static string NormalizeDiskPath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }
}
