#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.ExternalMiddleware
{
    public sealed class ExternalUnityAssetReference
    {
        public string AssetPath { get; init; } = string.Empty;
        public string AssetName { get; init; } = string.Empty;
        public string AssetType { get; init; } = string.Empty;
        public long? PathId { get; init; }
        public string? SourceFile { get; init; }
        public string? TextPreview { get; init; }
        public string? GameObjectName { get; init; }
        public string? ComponentPath { get; init; }
        public IReadOnlyList<string> ReferencedStrings { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> ReferencedIds { get; init; } = Array.Empty<string>();
    }

    public sealed class ExternalAssociationOptions
    {
        public const double DefaultMinConfidenceThreshold = 0.45;
        public const int DefaultMaxTextScanBytes = 256 * 1024;
        public const int DefaultMinStemLengthForNamingMatch = 4;

        public double MinConfidenceThreshold { get; init; } = DefaultMinConfidenceThreshold;
        public int MaxTextScanBytes { get; init; } = DefaultMaxTextScanBytes;
        public int MinStemLengthForNamingMatch { get; init; } = DefaultMinStemLengthForNamingMatch;
    }

    /// <summary>
    /// Associates discovered external middleware resources (such as FMOD .bank, Wwise .bnk/.wem,
    /// and CRIWARE .acb/.awb) to Unity project assets using explicit, scored evidence.
    /// Never fabricates associations when evidence falls below the configured confidence threshold.
    /// </summary>
    public sealed class ExternalProjectAssociationService
    {
        public IReadOnlyList<ExternalProjectAssociation> Associate(
            IReadOnlyList<ExternalResourceDescriptor> resources,
            AssetsManager assetsManager,
            ExternalAssociationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(assetsManager);

            options ??= new ExternalAssociationOptions();
            var unityRefs = ExtractUnityReferences(assetsManager, options.MaxTextScanBytes);
            return Associate(resources, unityRefs, options);
        }

        public IReadOnlyList<ExternalProjectAssociation> Associate(
            IReadOnlyList<ExternalResourceDescriptor> resources,
            IReadOnlyList<ExternalUnityAssetReference> unityAssets,
            ExternalAssociationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(unityAssets);

            options ??= new ExternalAssociationOptions();
            var results = new List<ExternalProjectAssociation>();

            if (resources.Count == 0 || unityAssets.Count == 0)
            {
                return results;
            }

            foreach (var resource in resources)
            {
                string fileName = ExtractFileName(resource.FilePath);
                string stem = GetCanonicalStem(fileName);
                string? normalizedRel = string.IsNullOrWhiteSpace(resource.RelativePath)
                    ? null
                    : resource.RelativePath.Replace('\\', '/');
                bool isStreamingAssets = normalizedRel != null
                    ? normalizedRel.Contains("StreamingAssets/", StringComparison.OrdinalIgnoreCase)
                    : resource.FilePath.Replace('\\', '/').Contains("/StreamingAssets/", StringComparison.OrdinalIgnoreCase);

                var companionFileNames = resource.CompanionPaths
                    .Select(ExtractFileName)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                foreach (var asset in unityAssets)
                {
                    if (TryScoreAssociation(
                        resource,
                        fileName,
                        stem,
                        normalizedRel,
                        isStreamingAssets,
                        companionFileNames,
                        asset,
                        options,
                        out var association))
                    {
                        results.Add(association);
                    }
                }
            }

            return results
                .OrderByDescending(a => a.Confidence)
                .ThenByDescending(a => a.IsExactMatch)
                .ThenBy(a => a.ExternalResourcePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.UnityAssetPath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.UnityPathId ?? long.MinValue)
                .ThenBy(a => a.UnityAssetName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public IReadOnlyList<ExternalResourceDescriptor> AttachAssociations(
            IReadOnlyList<ExternalResourceDescriptor> resources,
            IReadOnlyList<ExternalProjectAssociation> associations)
        {
            ArgumentNullException.ThrowIfNull(resources);
            ArgumentNullException.ThrowIfNull(associations);

            if (resources.Count == 0 || associations.Count == 0)
            {
                return resources;
            }

            var lookup = associations
                .GroupBy(a => a.ExternalResourcePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<ExternalProjectAssociation>)g.ToArray(), StringComparer.OrdinalIgnoreCase);

            var updated = new List<ExternalResourceDescriptor>(resources.Count);
            foreach (var res in resources)
            {
                if (!lookup.TryGetValue(res.FilePath, out var matched) || matched.Count == 0)
                {
                    updated.Add(res);
                    continue;
                }

                updated.Add(new ExternalResourceDescriptor
                {
                    ResourceId = res.ResourceId,
                    ModuleId = res.ModuleId,
                    FormatId = res.FormatId,
                    DisplayName = res.DisplayName,
                    Kind = res.Kind,
                    FilePath = res.FilePath,
                    RelativePath = res.RelativePath,
                    FileSizeBytes = res.FileSizeBytes,
                    DetectionConfidence = res.DetectionConfidence,
                    IsEncrypted = res.IsEncrypted,
                    ProtectionStatus = res.ProtectionStatus,
                    CompanionPaths = res.CompanionPaths,
                    Streams = res.Streams,
                    Events = res.Events,
                    Associations = matched,
                    Metadata = res.Metadata,
                    Diagnostics = res.Diagnostics
                });
            }

            return updated;
        }

        public static IReadOnlyList<ExternalUnityAssetReference> ExtractUnityReferences(
            AssetsManager assetsManager,
            int maxTextScanBytes = ExternalAssociationOptions.DefaultMaxTextScanBytes)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);

            var refs = new List<ExternalUnityAssetReference>();
            foreach (var file in assetsManager.assetsFileList)
            {
                if (file?.Objects == null)
                {
                    continue;
                }

                string sourceFile = file.fullName ?? file.fileName ?? string.Empty;

                // Map pathID -> container path from AssetBundle objects, plus GameObject / Transform hierarchy
                var containerPaths = new Dictionary<long, string>();
                var gameObjectsByPathId = new Dictionary<long, GameObject>();
                var transformByGameObject = new Dictionary<long, Transform>();
                var transformByPathId = new Dictionary<long, Transform>();
                foreach (var obj in file.Objects)
                {
                    if (obj is AssetBundle bundle && bundle.m_Container != null)
                    {
                        foreach (var kvp in bundle.m_Container)
                        {
                            if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value?.asset != null)
                            {
                                containerPaths[kvp.Value.asset.m_PathID] = kvp.Key;
                            }
                        }
                    }
                    else if (obj is GameObject go)
                    {
                        gameObjectsByPathId[go.m_PathID] = go;
                    }
                    else if (obj is Transform tr)
                    {
                        transformByPathId[tr.m_PathID] = tr;
                        if (tr.m_GameObject != null && !tr.m_GameObject.IsNull)
                        {
                            transformByGameObject[tr.m_GameObject.m_PathID] = tr;
                        }
                    }
                }

                foreach (var obj in file.Objects)
                {
                    if (obj is TextAsset textAsset)
                    {
                        string? preview = DecodeBoundedUtf8(textAsset.m_Script, maxTextScanBytes);
                        containerPaths.TryGetValue(textAsset.m_PathID, out string? containerPath);
                        string assetPath = !string.IsNullOrWhiteSpace(containerPath)
                            ? containerPath
                            : (!string.IsNullOrWhiteSpace(textAsset.m_PathName) ? textAsset.m_PathName : textAsset.m_Name);

                        refs.Add(new ExternalUnityAssetReference
                        {
                            AssetPath = assetPath ?? string.Empty,
                            AssetName = textAsset.m_Name ?? string.Empty,
                            AssetType = nameof(TextAsset),
                            PathId = textAsset.m_PathID,
                            SourceFile = sourceFile,
                            TextPreview = preview
                        });
                    }
                    else if (obj is MonoBehaviour monoBehaviour)
                    {
                        containerPaths.TryGetValue(monoBehaviour.m_PathID, out string? containerPath);
                        string displayName = monoBehaviour.GetDisplayName();
                        string name = !string.IsNullOrWhiteSpace(monoBehaviour.m_Name) ? monoBehaviour.m_Name : displayName;

                        string? goName = null;
                        string? hierarchyPath = null;
                        if (monoBehaviour.m_GameObject != null
                            && !monoBehaviour.m_GameObject.IsNull
                            && gameObjectsByPathId.TryGetValue(monoBehaviour.m_GameObject.m_PathID, out var ownerGo))
                        {
                            goName = ownerGo.m_Name;
                            hierarchyPath = BuildGameObjectHierarchyPath(ownerGo, gameObjectsByPathId, transformByGameObject, transformByPathId);
                        }

                        var fieldStrings = new List<string>();
                        var fieldIds = new List<string>();
                        ExtractMonoBehaviourFields(monoBehaviour, maxTextScanBytes, fieldStrings, fieldIds);

                        if (string.IsNullOrWhiteSpace(name)
                            && string.IsNullOrWhiteSpace(containerPath)
                            && string.IsNullOrWhiteSpace(hierarchyPath)
                            && fieldStrings.Count == 0
                            && fieldIds.Count == 0)
                        {
                            continue;
                        }

                        string assetPath = !string.IsNullOrWhiteSpace(containerPath)
                            ? containerPath
                            : (!string.IsNullOrWhiteSpace(hierarchyPath)
                                ? (string.IsNullOrWhiteSpace(name) ? hierarchyPath : $"{hierarchyPath}/{name}")
                                : name);

                        refs.Add(new ExternalUnityAssetReference
                        {
                            AssetPath = assetPath,
                            AssetName = name,
                            AssetType = nameof(MonoBehaviour),
                            PathId = monoBehaviour.m_PathID,
                            SourceFile = sourceFile,
                            GameObjectName = goName,
                            ComponentPath = hierarchyPath,
                            ReferencedStrings = fieldStrings.Count > 0 ? fieldStrings.ToArray() : Array.Empty<string>(),
                            ReferencedIds = fieldIds.Count > 0 ? fieldIds.ToArray() : Array.Empty<string>()
                        });
                    }
                    else if (obj is GameObject gameObject)
                    {
                        if (string.IsNullOrWhiteSpace(gameObject.m_Name))
                        {
                            continue;
                        }

                        containerPaths.TryGetValue(gameObject.m_PathID, out string? containerPath);
                        string hierarchyPath = BuildGameObjectHierarchyPath(gameObject, gameObjectsByPathId, transformByGameObject, transformByPathId);
                        refs.Add(new ExternalUnityAssetReference
                        {
                            AssetPath = !string.IsNullOrWhiteSpace(containerPath) ? containerPath : hierarchyPath,
                            AssetName = gameObject.m_Name,
                            AssetType = nameof(GameObject),
                            PathId = gameObject.m_PathID,
                            SourceFile = sourceFile,
                            GameObjectName = gameObject.m_Name,
                            ComponentPath = hierarchyPath
                        });
                    }
                    else if (obj is AssetBundle bundle && bundle.m_Container != null)
                    {
                        foreach (var kvp in bundle.m_Container)
                        {
                            if (string.IsNullOrWhiteSpace(kvp.Key))
                            {
                                continue;
                            }

                            refs.Add(new ExternalUnityAssetReference
                            {
                                AssetPath = kvp.Key,
                                AssetName = ExtractFileName(kvp.Key),
                                AssetType = nameof(AssetBundle),
                                PathId = kvp.Value?.asset?.m_PathID,
                                SourceFile = sourceFile
                            });
                        }
                    }
                }
            }

            return refs;
        }

        private static bool TryScoreAssociation(
            ExternalResourceDescriptor resource,
            string fileName,
            string stem,
            string? normalizedRelPath,
            bool isStreamingAssets,
            string[] companionFileNames,
            ExternalUnityAssetReference asset,
            ExternalAssociationOptions options,
            out ExternalProjectAssociation association)
        {
            association = null!;
            var evidence = new List<string>();
            double confidence = 0.0;
            bool isExactMatch = false;
            string matchTier = "name-heuristic";
            ExternalAssociationEvidenceKind primaryKind = ExternalAssociationEvidenceKind.NamingConvention;

            string normalizedAssetPath = (asset.AssetPath ?? string.Empty).Replace('\\', '/');
            string assetName = asset.AssetName ?? string.Empty;
            string assetStem = GetCanonicalStem(string.IsNullOrEmpty(assetName) ? ExtractFileName(normalizedAssetPath) : assetName);
            bool isMonoBehaviour = string.Equals(asset.AssetType, nameof(MonoBehaviour), StringComparison.OrdinalIgnoreCase);

            void RecordMatch(double score, ExternalAssociationEvidenceKind kind, bool exact, string tier, string detail)
            {
                if (exact && !isExactMatch)
                {
                    isExactMatch = true;
                    matchTier = tier;
                    primaryKind = kind;
                    confidence = Math.Max(confidence, score);
                }
                else if (exact == isExactMatch && score > confidence)
                {
                    confidence = score;
                    primaryKind = kind;
                    matchTier = tier;
                }
                evidence.Add(detail);
            }

            // 1. Direct relative path reference inside TextAsset content or MonoBehaviour string fields
            if (!string.IsNullOrEmpty(normalizedRelPath) && ContainsReference(asset, normalizedRelPath))
            {
                RecordMatch(
                    0.95,
                    isMonoBehaviour ? ExternalAssociationEvidenceKind.MonoBehaviourField : ExternalAssociationEvidenceKind.TextAssetReference,
                    exact: true,
                    "exact-path",
                    $"Exact relative path '{normalizedRelPath}' referenced by {asset.AssetType} '{assetName}'.");
            }

            // 2. Direct filename reference inside TextAsset content or MonoBehaviour string fields
            if (!string.IsNullOrEmpty(fileName) && ContainsReference(asset, fileName))
            {
                RecordMatch(
                    isStreamingAssets ? 0.90 : 0.85,
                    isMonoBehaviour ? ExternalAssociationEvidenceKind.MonoBehaviourField : ExternalAssociationEvidenceKind.TextAssetReference,
                    exact: true,
                    "exact-path",
                    $"Filename '{fileName}' referenced by {asset.AssetType} '{assetName}'.");
            }

            // 3. Exact FMOD/Wwise/CRIWARE GUID, event path, CPK entry path, and numeric bank/event/WEM/cue ID matches
            MatchStructuredIdentifiers(resource, asset, isMonoBehaviour, RecordMatch);

            // 4. AssetBundle / Unity asset path directly matching external filename or relative path
            if (!string.IsNullOrEmpty(normalizedAssetPath) && !string.IsNullOrEmpty(fileName))
            {
                if ((!string.IsNullOrEmpty(normalizedRelPath)
                     && normalizedAssetPath.EndsWith(normalizedRelPath, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(ExtractFileName(normalizedAssetPath), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(
                        isStreamingAssets ? 0.92 : 0.82,
                        isStreamingAssets ? ExternalAssociationEvidenceKind.StreamingAssetsPath : ExternalAssociationEvidenceKind.AssetBundlePath,
                        exact: true,
                        "exact-path",
                        $"Unity asset path '{normalizedAssetPath}' matches external file '{fileName}'.");
                }
            }

            // 5. Companion bank/archive reference (e.g., .awb paired with .acb or .strings.bank paired with .bank)
            foreach (string companion in companionFileNames)
            {
                if (ContainsReference(asset, companion)
                    || string.Equals(ExtractFileName(normalizedAssetPath), companion, StringComparison.OrdinalIgnoreCase))
                {
                    RecordMatch(
                        0.72,
                        ExternalAssociationEvidenceKind.CompanionBankReference,
                        exact: true,
                        "companion-ref",
                        $"Companion file '{companion}' referenced by {asset.AssetType} '{assetName}'.");
                    break;
                }
            }

            // 6. Event/cue name heuristic (distinct from exact GUID/ID/path matches)
            if (TryMatchEventOrCueNameHeuristic(resource, asset, options.MinStemLengthForNamingMatch, out string? matchedName))
            {
                RecordMatch(
                    isMonoBehaviour ? 0.76 : 0.68,
                    isMonoBehaviour ? ExternalAssociationEvidenceKind.MonoBehaviourField : ExternalAssociationEvidenceKind.NamingConvention,
                    exact: false,
                    "name-heuristic",
                    $"Event/cue name '{matchedName}' heuristically matched in {asset.AssetType} '{assetName}'.");
            }

            // 7. Stem match (requires minimum stem length to avoid false positives on short names)
            if (stem.Length >= options.MinStemLengthForNamingMatch)
            {
                bool exactStemName = string.Equals(assetStem, stem, StringComparison.OrdinalIgnoreCase);
                bool stemInMonoField = isMonoBehaviour && asset.ReferencedStrings.Any(s =>
                    string.Equals(GetCanonicalStem(ExtractFileName(s)), stem, StringComparison.OrdinalIgnoreCase));

                if (exactStemName || stemInMonoField)
                {
                    RecordMatch(
                        isStreamingAssets ? 0.68 : (stemInMonoField ? 0.65 : 0.52),
                        stemInMonoField
                            ? ExternalAssociationEvidenceKind.MonoBehaviourField
                            : (isStreamingAssets
                                ? ExternalAssociationEvidenceKind.StreamingAssetsPath
                                : ExternalAssociationEvidenceKind.NamingConvention),
                        exact: false,
                        "name-heuristic",
                        isStreamingAssets
                            ? $"StreamingAssets resource stem '{stem}' matches {asset.AssetType} '{assetName}'."
                            : $"Resource stem '{stem}' matches {asset.AssetType} '{assetName}'.");
                }
            }

            // Boost slightly when multiple independent evidence signals agree
            if (evidence.Count > 1)
            {
                confidence = Math.Min(1.0, confidence + 0.04 * (evidence.Count - 1));
            }

            if (evidence.Count == 0 || confidence < options.MinConfidenceThreshold)
            {
                return false;
            }

            association = new ExternalProjectAssociation
            {
                EvidenceKind = primaryKind,
                Confidence = Math.Round(confidence, 4),
                IsExactMatch = isExactMatch,
                MatchTier = matchTier,
                UnityAssetPath = normalizedAssetPath,
                UnityAssetName = assetName,
                UnityAssetType = asset.AssetType,
                UnityPathId = asset.PathId,
                SourceFile = asset.SourceFile,
                ExternalResourcePath = resource.FilePath,
                EvidenceDetails = evidence
            };
            return true;
        }

        private static void MatchStructuredIdentifiers(
            ExternalResourceDescriptor resource,
            ExternalUnityAssetReference asset,
            bool isMonoBehaviour,
            Action<double, ExternalAssociationEvidenceKind, bool, string, string> recordMatch)
        {
            var idKind = isMonoBehaviour
                ? ExternalAssociationEvidenceKind.MonoBehaviourField
                : ExternalAssociationEvidenceKind.TextAssetReference;
            var matchedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // FMOD event GUIDs & event paths; Wwise event IDs; CRIWARE cue IDs
            for (int i = 0; i < resource.Events.Count; i++)
            {
                var evt = resource.Events[i];
                if (evt.Metadata.TryGetValue("guid", out string? guid) && !string.IsNullOrWhiteSpace(guid))
                {
                    string bareGuid = guid.Trim().Trim('{', '}');
                    if (bareGuid.Length >= 8
                        && matchedExact.Add("guid:" + bareGuid)
                        && (ContainsReference(asset, guid.Trim()) || ContainsReference(asset, bareGuid)))
                    {
                        recordMatch(0.96, idKind, true, "exact-guid", $"Exact GUID '{bareGuid}' for event '{evt.Name}' referenced by {asset.AssetType} '{asset.AssetName}'.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(evt.Path)
                    && (evt.Path.Contains('/') || evt.Path.Contains(':') || evt.Path.Contains('\\')))
                {
                    string normEvtPath = evt.Path.Replace('\\', '/');
                    if (matchedExact.Add("epath:" + normEvtPath) && ContainsReference(asset, normEvtPath))
                    {
                        recordMatch(0.93, idKind, true, "exact-path", $"Exact event path '{normEvtPath}' referenced by {asset.AssetType} '{asset.AssetName}'.");
                    }
                }

                if (evt.Metadata.TryGetValue("objectId", out string? objId)
                    && IsSignificantNumericId(objId)
                    && matchedExact.Add("oid:" + objId)
                    && ContainsExactId(asset, objId!))
                {
                    recordMatch(0.91, idKind, true, "exact-id", $"Exact event object ID '{objId}' ('{evt.Name}') referenced by {asset.AssetType} '{asset.AssetName}'.");
                }

                if (evt.Metadata.TryGetValue("cueId", out string? cueId)
                    && IsSignificantNumericId(cueId)
                    && matchedExact.Add("cue:" + cueId)
                    && ContainsExactId(asset, cueId!))
                {
                    recordMatch(0.91, idKind, true, "exact-id", $"Exact CRIWARE cue ID '{cueId}' ('{evt.Name}') referenced by {asset.AssetType} '{asset.AssetName}'.");
                }
            }

            // Wwise bank ID
            if (resource.Metadata.TryGetValue("bankId", out string? bankId)
                && IsSignificantNumericId(bankId)
                && matchedExact.Add("bank:" + bankId)
                && ContainsExactId(asset, bankId!))
            {
                recordMatch(0.91, idKind, true, "exact-id", $"Exact bank ID '{bankId}' referenced by {asset.AssetType} '{asset.AssetName}'.");
            }

            // Wwise WEM media IDs & CRIWARE CPK entry full paths
            for (int i = 0; i < resource.Streams.Count; i++)
            {
                var st = resource.Streams[i];
                if (st.Metadata.TryGetValue("mediaId", out string? mediaId)
                    && IsSignificantNumericId(mediaId)
                    && matchedExact.Add("wem:" + mediaId)
                    && ContainsExactId(asset, mediaId!))
                {
                    recordMatch(0.91, idKind, true, "exact-id", $"Exact Wwise media ID '{mediaId}' ('{st.Name}') referenced by {asset.AssetType} '{asset.AssetName}'.");
                }

                if (st.Metadata.TryGetValue("cpkFullPath", out string? cpkPath) && !string.IsNullOrWhiteSpace(cpkPath))
                {
                    string normCpk = cpkPath.Replace('\\', '/');
                    if (matchedExact.Add("cpk:" + normCpk) && ContainsReference(asset, normCpk))
                    {
                        recordMatch(0.93, idKind, true, "exact-path", $"Exact CPK entry path '{normCpk}' referenced by {asset.AssetType} '{asset.AssetName}'.");
                    }
                }
            }
        }

        private static bool TryMatchEventOrCueNameHeuristic(
            ExternalResourceDescriptor resource,
            ExternalUnityAssetReference asset,
            int minLength,
            out string? matchedName)
        {
            matchedName = null;
            int minLen = Math.Max(4, minLength);
            for (int i = 0; i < resource.Events.Count; i++)
            {
                string name = resource.Events[i].Name;
                if (string.IsNullOrWhiteSpace(name) || name.Length < minLen)
                {
                    continue;
                }

                for (int s = 0; s < asset.ReferencedStrings.Count; s++)
                {
                    if (string.Equals(asset.ReferencedStrings[s]?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        matchedName = name;
                        return true;
                    }
                }

                if (!string.IsNullOrEmpty(asset.TextPreview)
                    && asset.TextPreview.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    matchedName = name;
                    return true;
                }
            }

            return false;
        }

        private static bool IsSignificantNumericId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length < 2)
            {
                return false;
            }

            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch < '0' || ch > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ContainsExactId(ExternalUnityAssetReference asset, string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            for (int i = 0; i < asset.ReferencedIds.Count; i++)
            {
                if (string.Equals(asset.ReferencedIds[i]?.Trim(), id, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            for (int i = 0; i < asset.ReferencedStrings.Count; i++)
            {
                string val = asset.ReferencedStrings[i];
                if (string.Equals(val?.Trim(), id, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(asset.TextPreview))
            {
                int idx = 0;
                while ((idx = asset.TextPreview.IndexOf(id, idx, StringComparison.Ordinal)) >= 0)
                {
                    bool leftBoundary = idx == 0 || !char.IsAsciiLetterOrDigit(asset.TextPreview[idx - 1]);
                    int end = idx + id.Length;
                    bool rightBoundary = end >= asset.TextPreview.Length || !char.IsAsciiLetterOrDigit(asset.TextPreview[end]);
                    if (leftBoundary && rightBoundary)
                    {
                        return true;
                    }

                    idx = end;
                }
            }

            return false;
        }

        private static string BuildGameObjectHierarchyPath(
            GameObject go,
            Dictionary<long, GameObject> gameObjectsByPathId,
            Dictionary<long, Transform> transformByGameObject,
            Dictionary<long, Transform> transformByPathId)
        {
            var segments = new Stack<string>();
            var visited = new HashSet<long>();
            GameObject? current = go;
            while (current != null && visited.Add(current.m_PathID) && segments.Count < 64)
            {
                segments.Push(string.IsNullOrWhiteSpace(current.m_Name) ? $"GameObject_{current.m_PathID}" : current.m_Name);
                if (!transformByGameObject.TryGetValue(current.m_PathID, out var tr)
                    || tr.m_Father == null
                    || tr.m_Father.IsNull
                    || !transformByPathId.TryGetValue(tr.m_Father.m_PathID, out var parentTr)
                    || parentTr.m_GameObject == null
                    || parentTr.m_GameObject.IsNull
                    || !gameObjectsByPathId.TryGetValue(parentTr.m_GameObject.m_PathID, out current))
                {
                    break;
                }
            }

            return string.Join("/", segments);
        }

        private static void ExtractMonoBehaviourFields(
            MonoBehaviour monoBehaviour,
            int maxTextScanBytes,
            List<string> strings,
            List<string> ids)
        {
            if (monoBehaviour.serializedType?.m_Type == null)
            {
                return;
            }

            try
            {
                var dict = monoBehaviour.ToType();
                if (dict == null)
                {
                    return;
                }

                int charBudget = Math.Max(4096, maxTextScanBytes);
                CollectFieldValues(dict, ref charBudget, depth: 0, strings, ids);
            }
            catch
            {
                // Stripped or custom MonoBehaviours without usable TypeTree layout must not fail scanning.
            }
        }

        private static void CollectFieldValues(
            object? value,
            ref int charBudget,
            int depth,
            List<string> strings,
            List<string> ids)
        {
            if (value == null || depth > 8 || charBudget <= 0 || (strings.Count >= 512 && ids.Count >= 512))
            {
                return;
            }

            switch (value)
            {
                case string s:
                    if (!string.IsNullOrWhiteSpace(s) && s.Length <= 1024 && strings.Count < 512)
                    {
                        strings.Add(s);
                        charBudget -= s.Length;
                        if (IsSignificantNumericId(s) && ids.Count < 512)
                        {
                            ids.Add(s.Trim());
                        }
                    }
                    break;
                case uint u32 when u32 >= 10 && ids.Count < 512:
                    ids.Add(u32.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case int i32 when i32 >= 10 && ids.Count < 512:
                    ids.Add(i32.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case ulong u64 when u64 >= 10 && ids.Count < 512:
                    ids.Add(u64.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case long i64 when i64 >= 10 && ids.Count < 512:
                    ids.Add(i64.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case System.Collections.Specialized.OrderedDictionary od:
                    foreach (System.Collections.DictionaryEntry entry in od)
                    {
                        string key = entry.Key?.ToString() ?? string.Empty;
                        if (key is "m_GameObject" or "m_Script" or "m_Enabled" or "m_EditorHideFlags" or "m_EditorClassIdentifier")
                        {
                            continue;
                        }
                        CollectFieldValues(entry.Value, ref charBudget, depth + 1, strings, ids);
                    }
                    break;
                case System.Collections.IList list when value is not byte[]:
                    int limit = Math.Min(list.Count, 256);
                    for (int i = 0; i < limit; i++)
                    {
                        CollectFieldValues(list[i], ref charBudget, depth + 1, strings, ids);
                    }
                    break;
            }
        }

        private static bool ContainsReference(ExternalUnityAssetReference asset, string needle)
        {
            if (string.IsNullOrEmpty(needle))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(asset.TextPreview)
                && asset.TextPreview.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            for (int i = 0; i < asset.ReferencedStrings.Count; i++)
            {
                string value = asset.ReferencedStrings[i];
                if (!string.IsNullOrEmpty(value)
                    && value.Replace('\\', '/').IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static string ExtractFileName(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string normalized = path.Replace('\\', '/').TrimEnd('/');
            int lastSlash = normalized.LastIndexOf('/');
            return lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        }

        private static string GetCanonicalStem(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return string.Empty;
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            // Normalize double extensions like "Master.strings.bank" -> "Master"
            if (stem.EndsWith(".strings", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem.Substring(0, stem.Length - ".strings".Length);
            }

            return stem;
        }

        private static string? DecodeBoundedUtf8(byte[]? data, int maxBytes)
        {
            if (data == null || data.Length == 0 || maxBytes <= 0)
            {
                return null;
            }

            int length = Math.Min(data.Length, maxBytes);
            // Skip clearly binary payloads (excessive NUL bytes in first 128 bytes)
            int probe = Math.Min(length, 128);
            int nulCount = 0;
            for (int i = 0; i < probe; i++)
            {
                if (data[i] == 0)
                {
                    nulCount++;
                }
            }

            if (probe > 0 && nulCount > probe / 4)
            {
                return null;
            }

            return Encoding.UTF8.GetString(data, 0, length);
        }
    }
}
