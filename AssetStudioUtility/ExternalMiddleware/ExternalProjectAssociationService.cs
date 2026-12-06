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
        public IReadOnlyList<string> ReferencedStrings { get; init; } = Array.Empty<string>();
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
                .ThenBy(a => a.ExternalResourcePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.UnityAssetPath, StringComparer.OrdinalIgnoreCase)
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

                // Map pathID -> container path from AssetBundle objects when present
                var containerPaths = new Dictionary<long, string>();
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
                        string name = monoBehaviour.m_Name ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(containerPath))
                        {
                            continue;
                        }

                        refs.Add(new ExternalUnityAssetReference
                        {
                            AssetPath = containerPath ?? name,
                            AssetName = name,
                            AssetType = nameof(MonoBehaviour),
                            PathId = monoBehaviour.m_PathID,
                            SourceFile = sourceFile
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
            ExternalAssociationEvidenceKind primaryKind = ExternalAssociationEvidenceKind.NamingConvention;

            string normalizedAssetPath = (asset.AssetPath ?? string.Empty).Replace('\\', '/');
            string assetName = asset.AssetName ?? string.Empty;
            string assetStem = GetCanonicalStem(string.IsNullOrEmpty(assetName) ? ExtractFileName(normalizedAssetPath) : assetName);
            bool isTextAsset = string.Equals(asset.AssetType, nameof(TextAsset), StringComparison.OrdinalIgnoreCase);
            bool isMonoBehaviour = string.Equals(asset.AssetType, nameof(MonoBehaviour), StringComparison.OrdinalIgnoreCase);

            // 1. Direct relative path reference inside TextAsset content or MonoBehaviour string fields
            if (!string.IsNullOrEmpty(normalizedRelPath))
            {
                if (ContainsReference(asset, normalizedRelPath))
                {
                    confidence = Math.Max(confidence, 0.95);
                    primaryKind = isMonoBehaviour
                        ? ExternalAssociationEvidenceKind.MonoBehaviourField
                        : ExternalAssociationEvidenceKind.TextAssetReference;
                    evidence.Add($"Exact relative path '{normalizedRelPath}' referenced by {asset.AssetType} '{assetName}'.");
                }
            }

            // 2. Direct filename reference inside TextAsset content or MonoBehaviour string fields
            if (!string.IsNullOrEmpty(fileName) && ContainsReference(asset, fileName))
            {
                double score = isStreamingAssets ? 0.90 : 0.85;
                if (score > confidence)
                {
                    confidence = score;
                    primaryKind = isMonoBehaviour
                        ? ExternalAssociationEvidenceKind.MonoBehaviourField
                        : ExternalAssociationEvidenceKind.TextAssetReference;
                }
                evidence.Add($"Filename '{fileName}' referenced by {asset.AssetType} '{assetName}'.");
            }

            // 3. AssetBundle / Unity asset path directly matching external filename or relative path
            if (!string.IsNullOrEmpty(normalizedAssetPath) && !string.IsNullOrEmpty(fileName))
            {
                if ((!string.IsNullOrEmpty(normalizedRelPath)
                     && normalizedAssetPath.EndsWith(normalizedRelPath, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(ExtractFileName(normalizedAssetPath), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    double score = isStreamingAssets ? 0.92 : 0.82;
                    if (score > confidence)
                    {
                        confidence = score;
                        primaryKind = isStreamingAssets
                            ? ExternalAssociationEvidenceKind.StreamingAssetsPath
                            : ExternalAssociationEvidenceKind.AssetBundlePath;
                    }
                    evidence.Add($"Unity asset path '{normalizedAssetPath}' matches external file '{fileName}'.");
                }
            }

            // 4. Companion bank/archive reference (e.g., .awb paired with .acb or .strings.bank paired with .bank)
            foreach (string companion in companionFileNames)
            {
                if (ContainsReference(asset, companion)
                    || string.Equals(ExtractFileName(normalizedAssetPath), companion, StringComparison.OrdinalIgnoreCase))
                {
                    double score = 0.72;
                    if (score > confidence)
                    {
                        confidence = score;
                        primaryKind = ExternalAssociationEvidenceKind.CompanionBankReference;
                    }
                    evidence.Add($"Companion file '{companion}' referenced by {asset.AssetType} '{assetName}'.");
                    break;
                }
            }

            // 5. Stem match (requires minimum stem length to avoid false positives on short names)
            if (stem.Length >= options.MinStemLengthForNamingMatch)
            {
                bool exactStemName = string.Equals(assetStem, stem, StringComparison.OrdinalIgnoreCase);
                bool stemInMonoField = isMonoBehaviour && asset.ReferencedStrings.Any(s =>
                    string.Equals(GetCanonicalStem(ExtractFileName(s)), stem, StringComparison.OrdinalIgnoreCase));

                if (exactStemName || stemInMonoField)
                {
                    double score = isStreamingAssets ? 0.68 : (stemInMonoField ? 0.65 : 0.52);
                    if (score > confidence)
                    {
                        confidence = score;
                        primaryKind = stemInMonoField
                            ? ExternalAssociationEvidenceKind.MonoBehaviourField
                            : (isStreamingAssets
                                ? ExternalAssociationEvidenceKind.StreamingAssetsPath
                                : ExternalAssociationEvidenceKind.NamingConvention);
                    }
                    evidence.Add(isStreamingAssets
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
