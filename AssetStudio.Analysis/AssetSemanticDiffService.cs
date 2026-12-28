using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;
using SkiaSharp;

namespace AssetStudio.Analysis
{
    public enum SemanticFieldChangeKind
    {
        Added = 0,
        Removed = 1,
        Modified = 2
    }

    public sealed record SemanticFieldDiffEntry(
        string Path,
        SemanticFieldChangeKind ChangeKind,
        string? BeforeValue,
        string? AfterValue,
        string? ValueType = null,
        bool IsPPtr = false);

    public sealed class StructuralDiffResult
    {
        public string BaselineLabel { get; init; } = string.Empty;
        public string TargetLabel { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
        public int ModifiedCount { get; init; }
        public bool HasChanges => AddedCount > 0 || RemovedCount > 0 || ModifiedCount > 0;
        public IReadOnlyList<SemanticFieldDiffEntry> Entries { get; init; } = Array.Empty<SemanticFieldDiffEntry>();
    }

    public enum TextDiffLineKind
    {
        Context = 0,
        Added = 1,
        Removed = 2
    }

    public sealed record TextDiffLine(
        TextDiffLineKind Kind,
        int BaselineLineNumber,
        int TargetLineNumber,
        string Text);

    public sealed class TextDiffHunk
    {
        public int BaselineStartLine { get; init; }
        public int BaselineLineCount { get; init; }
        public int TargetStartLine { get; init; }
        public int TargetLineCount { get; init; }
        public IReadOnlyList<TextDiffLine> Lines { get; init; } = Array.Empty<TextDiffLine>();
    }

    public sealed class TextualDiffResult
    {
        public string BaselineLabel { get; init; } = string.Empty;
        public string TargetLabel { get; init; } = string.Empty;
        public string MediaKind { get; init; } = "PlainText";
        public int BaselineLineCount { get; init; }
        public int TargetLineCount { get; init; }
        public int AddedLines { get; init; }
        public int RemovedLines { get; init; }
        public int UnchangedLines { get; init; }
        public bool HasChanges => AddedLines > 0 || RemovedLines > 0;
        public IReadOnlyList<TextDiffHunk> Hunks { get; init; } = Array.Empty<TextDiffHunk>();

        public string FormatUnifiedDiff()
        {
            if (!HasChanges || Hunks.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(512);
            sb.Append("--- a/").AppendLine(BaselineLabel);
            sb.Append("+++ b/").AppendLine(TargetLabel);
            for (int i = 0; i < Hunks.Count; i++)
            {
                var hunk = Hunks[i];
                sb.Append("@@ -")
                    .Append(hunk.BaselineStartLine.ToString(CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(hunk.BaselineLineCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" +")
                    .Append(hunk.TargetStartLine.ToString(CultureInfo.InvariantCulture))
                    .Append(',')
                    .Append(hunk.TargetLineCount.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(" @@");

                for (int j = 0; j < hunk.Lines.Count; j++)
                {
                    var line = hunk.Lines[j];
                    char prefix = line.Kind switch
                    {
                        TextDiffLineKind.Added => '+',
                        TextDiffLineKind.Removed => '-',
                        _ => ' '
                    };
                    sb.Append(prefix).AppendLine(line.Text);
                }
            }

            return sb.ToString();
        }
    }

    public enum ReferenceDeltaKind
    {
        Added = 0,
        Removed = 1,
        Retargeted = 2
    }

    public sealed class ReferenceGraphDeltaEntry
    {
        public ReferenceDeltaKind ChangeKind { get; init; }
        public string SourceKey { get; init; } = string.Empty;
        public string SourceName { get; init; } = string.Empty;
        public ClassIDType SourceType { get; init; }
        public string RelationLabel { get; init; } = string.Empty;
        public string? BaselineTargetKey { get; init; }
        public string? BaselineTargetName { get; init; }
        public ClassIDType? BaselineTargetType { get; init; }
        public string? TargetTargetKey { get; init; }
        public string? TargetTargetName { get; init; }
        public ClassIDType? TargetTargetType { get; init; }
        public string Detail { get; init; } = string.Empty;
    }

    public sealed class AffectedGroupSummary
    {
        public AssetGroupingKind GroupingKind { get; init; }
        public string GroupKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public int AddedEdgeCount { get; init; }
        public int RemovedEdgeCount { get; init; }
        public int RetargetedEdgeCount { get; init; }
        public int AffectedNodeCount { get; init; }
    }

    public sealed class ReferenceGraphDiffResult
    {
        public int BaselineNodeCount { get; init; }
        public int TargetNodeCount { get; init; }
        public int BaselineEdgeCount { get; init; }
        public int TargetEdgeCount { get; init; }
        public int AddedEdgeCount { get; init; }
        public int RemovedEdgeCount { get; init; }
        public int RetargetedEdgeCount { get; init; }
        public bool HasChanges => AddedEdgeCount > 0 || RemovedEdgeCount > 0 || RetargetedEdgeCount > 0;
        public IReadOnlyList<ReferenceGraphDeltaEntry> OutgoingDeltas { get; init; } = Array.Empty<ReferenceGraphDeltaEntry>();
        public IReadOnlyList<ReferenceGraphDeltaEntry> IncomingDeltas { get; init; } = Array.Empty<ReferenceGraphDeltaEntry>();
        public IReadOnlyList<AffectedGroupSummary> AffectedGroups { get; init; } = Array.Empty<AffectedGroupSummary>();
    }

    public sealed record TextureDiffBoundingBox(int MinX, int MinY, int MaxX, int MaxY)
    {
        public int Width => MaxX - MinX + 1;
        public int Height => MaxY - MinY + 1;
    }

    public sealed record ChannelDiffMetrics(double MeanAbsoluteError, byte MaxDelta, long ChangedPixels);

    public sealed class TextureVisualDiffResult
    {
        public string BaselineName { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public int BaselineWidth { get; init; }
        public int BaselineHeight { get; init; }
        public TextureFormat BaselineFormat { get; init; }
        public int BaselineMipCount { get; init; }
        public int TargetWidth { get; init; }
        public int TargetHeight { get; init; }
        public TextureFormat TargetFormat { get; init; }
        public int TargetMipCount { get; init; }
        public bool DimensionsMatch { get; init; }
        public bool DecodedSuccessfully { get; init; }
        public string DiagnosticNote { get; init; } = string.Empty;
        public long TotalPixels { get; init; }
        public long ChangedPixels { get; init; }
        public double ChangedPixelPercent { get; init; }
        public double MeanAbsoluteError { get; init; }
        public byte MaxChannelDelta { get; init; }
        public double PsnrDb { get; init; }
        public bool IsPixelIdentical { get; init; }
        public ChannelDiffMetrics Red { get; init; } = new(0, 0, 0);
        public ChannelDiffMetrics Green { get; init; } = new(0, 0, 0);
        public ChannelDiffMetrics Blue { get; init; } = new(0, 0, 0);
        public ChannelDiffMetrics Alpha { get; init; } = new(0, 0, 0);
        public TextureDiffBoundingBox? ChangedBounds { get; init; }
        public int DiffHighlightWidth { get; init; }
        public int DiffHighlightHeight { get; init; }

        [JsonIgnore]
        public byte[]? DiffHighlightRgba { get; init; }

        public bool HasVisualDifferences { get; init; }
        public bool DecodedBuffersReleased { get; init; }
    }

    public sealed record MeshSubMeshDiffEntry(
        int SubMeshIndex,
        SemanticFieldChangeKind ChangeKind,
        string Detail);

    public sealed record MeshChannelDiffEntry(
        int ChannelIndex,
        SemanticFieldChangeKind ChangeKind,
        string Detail);

    public sealed class MeshSemanticDiffResult
    {
        public string BaselineName { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public bool HasChanges { get; init; }
        public int BaselineVertexCount { get; init; }
        public int TargetVertexCount { get; init; }
        public int VertexCountDelta => TargetVertexCount - BaselineVertexCount;
        public int BaselineIndexCount { get; init; }
        public int TargetIndexCount { get; init; }
        public int IndexCountDelta => TargetIndexCount - BaselineIndexCount;
        public int BaselineSubMeshCount { get; init; }
        public int TargetSubMeshCount { get; init; }
        public int BaselineBlendShapeCount { get; init; }
        public int TargetBlendShapeCount { get; init; }
        public int BaselineBindPoseCount { get; init; }
        public int TargetBindPoseCount { get; init; }
        public IReadOnlyList<string> BaselineAttributes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> TargetAttributes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> AddedAttributes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> RemovedAttributes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<MeshSubMeshDiffEntry> SubMeshDeltas { get; init; } = Array.Empty<MeshSubMeshDiffEntry>();
        public IReadOnlyList<MeshChannelDiffEntry> ChannelDeltas { get; init; } = Array.Empty<MeshChannelDiffEntry>();
        public float[] BaselineBoundsMin { get; init; } = new float[3];
        public float[] BaselineBoundsMax { get; init; } = new float[3];
        public float[] TargetBoundsMin { get; init; } = new float[3];
        public float[] TargetBoundsMax { get; init; } = new float[3];
        public double BoundsMaxCornerDelta { get; init; }
        public double MaxVertexPositionDelta { get; init; }
        public bool BaselineProcessedDataReleased { get; init; }
        public bool TargetProcessedDataReleased { get; init; }
    }

    public sealed record AnimationCurveDescriptor(
        string Path,
        string PropertyName,
        string CurveKind,
        int KeyframeCount,
        ClassIDType TargetType);

    public sealed record AnimationCurveDiffEntry(
        string Path,
        string PropertyName,
        string CurveKind,
        SemanticFieldChangeKind ChangeKind,
        int? BaselineKeyframeCount,
        int? TargetKeyframeCount,
        string Detail);

    public sealed class AnimationClipSemanticDiffResult
    {
        public string BaselineName { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public bool HasChanges { get; init; }
        public float BaselineDuration { get; init; }
        public float TargetDuration { get; init; }
        public float DurationDelta => TargetDuration - BaselineDuration;
        public float BaselineSampleRate { get; init; }
        public float TargetSampleRate { get; init; }
        public int BaselineWrapMode { get; init; }
        public int TargetWrapMode { get; init; }
        public bool BaselineLoopTime { get; init; }
        public bool TargetLoopTime { get; init; }
        public bool BaselineLoopBlend { get; init; }
        public bool TargetLoopBlend { get; init; }
        public bool BaselineLegacy { get; init; }
        public bool TargetLegacy { get; init; }
        public int BaselineTotalCurveCount { get; init; }
        public int TargetTotalCurveCount { get; init; }
        public int BaselineEventCount { get; init; }
        public int TargetEventCount { get; init; }
        public IReadOnlyList<AnimationCurveDiffEntry> CurveDeltas { get; init; } = Array.Empty<AnimationCurveDiffEntry>();
        public IReadOnlyList<SemanticFieldDiffEntry> MetadataDeltas { get; init; } = Array.Empty<SemanticFieldDiffEntry>();
        public bool MaterializedDenseKeyframes { get; init; }
    }

    public sealed class AssetPairSemanticDiff
    {
        public string BaselineRelativePath { get; init; } = string.Empty;
        public string TargetRelativePath { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public long BaselinePathId { get; init; }
        public long TargetPathId { get; init; }
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public SnapshotAssetChangeKind SnapshotChangeKind { get; init; }
        public SnapshotSemanticChangeKind SemanticChangeKind { get; init; }
        public bool IsSemanticallyModified { get; init; }
        public StructuralDiffResult? StructuralDiff { get; init; }
        public TextualDiffResult? TextualDiff { get; init; }
        public TextureVisualDiffResult? TextureDiff { get; init; }
        public MeshSemanticDiffResult? MeshDiff { get; init; }
        public AnimationClipSemanticDiffResult? AnimationClipDiff { get; init; }
        public string Summary { get; init; } = string.Empty;
    }

    public sealed class SemanticBuildDiffOptions
    {
        public int TextContextLines { get; set; } = 3;
        public bool IncludeTextureDiffHighlightBuffers { get; set; }
        public bool IncludeReferenceGraphDiff { get; set; } = true;
        public bool ReleaseMeshProcessedDataAfterDiff { get; set; } = true;
        public DateTimeOffset? GeneratedUtcOverride { get; set; }
    }

    public sealed class SemanticBuildDiffReport
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string BaselineLabel { get; init; } = string.Empty;
        public string TargetLabel { get; init; } = string.Empty;
        public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
        public SnapshotBuildComparisonReport? SnapshotComparison { get; init; }
        public ReferenceGraphDiffResult? ReferenceGraphDiff { get; init; }
        public IReadOnlyList<AssetPairSemanticDiff> AssetDiffs { get; init; } = Array.Empty<AssetPairSemanticDiff>();
        public int SemanticallyModifiedCount { get; init; }
        public int RepackagedIdenticalCount { get; init; }
        public int RelocatedCount { get; init; }
        public int RepackedCount { get; init; }
        public int CompressionOnlyCount { get; init; }
        public int MetadataOnlyCount { get; init; }
        public int UnchangedCount { get; init; }
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
    }

    public static class AssetSemanticDiffService
    {
        private const int MaxStructuralRecursionDepth = 64;
        private const int MaxMyersStepsPerSplit = 4096;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");
        private static readonly SearchValues<char> PathSeparators = SearchValues.Create("/\\");
        private const int CompactArrayThreshold = 16;
        private const int HashChunkBytes = 128 * 1024;

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        // =====================================================================
        // 1. Structural Diff (TypeTree, MonoBehaviour, Material, Shader, PPtrs)
        // =====================================================================

        public static StructuralDiffResult DiffObjectsStructurally(
            Object baseline,
            Object target,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();

            var entries = new List<SemanticFieldDiffEntry>();
            var baseMap = ExtractStructuralFields(baseline, ct);
            var targetMap = ExtractStructuralFields(target, ct);

            DiffFieldMaps(baseMap, targetMap, entries, ct);

            entries.Sort(static (a, b) =>
            {
                int cmp = StringComparer.Ordinal.Compare(a.Path, b.Path);
                return cmp != 0 ? cmp : a.ChangeKind.CompareTo(b.ChangeKind);
            });

            int added = 0;
            int removed = 0;
            int modified = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                switch (entries[i].ChangeKind)
                {
                    case SemanticFieldChangeKind.Added:
                        added++;
                        break;
                    case SemanticFieldChangeKind.Removed:
                        removed++;
                        break;
                    case SemanticFieldChangeKind.Modified:
                        modified++;
                        break;
                }
            }

            return new StructuralDiffResult
            {
                BaselineLabel = FormatObjectLabel(baseline),
                TargetLabel = FormatObjectLabel(target),
                AssetType = target.type,
                AddedCount = added,
                RemovedCount = removed,
                ModifiedCount = modified,
                Entries = entries
            };
        }

        private readonly record struct StructuralFieldValue(string Value, string ValueType, bool IsPPtr);

        private static Dictionary<string, StructuralFieldValue> ExtractStructuralFields(Object obj, CancellationToken ct)
        {
            var map = new Dictionary<string, StructuralFieldValue>(StringComparer.Ordinal);
            var ownerFile = obj.assetsFile;

            if (obj is Material mat)
            {
                ExtractMaterialFields(mat, map);
                return map;
            }

            if (obj is Shader shader)
            {
                ExtractShaderFields(shader, map);
                return map;
            }

            if (obj is MonoBehaviour mb)
            {
                map["m_Name"] = new StructuralFieldValue(mb.m_Name ?? string.Empty, "string", false);
                map["m_Enabled"] = new StructuralFieldValue(mb.m_Enabled != 0 ? "true" : "false", "bool", false);
                map["m_GameObject"] = FormatPPtrField(mb.m_GameObject, ownerFile);
                map["m_Script"] = FormatMonoScriptPPtrField(mb.m_Script, ownerFile);
            }

            var typeTreeDict = TryReadTypeTreeSafely(obj);
            if (typeTreeDict != null)
            {
                FlattenOrderedDictionary(typeTreeDict, string.Empty, ownerFile, map, depth: 0, ct);
                return map;
            }

            if (map.Count > 0)
            {
                return map;
            }

            if (obj is NamedObject named)
            {
                map["m_Name"] = new StructuralFieldValue(named.m_Name ?? string.Empty, "string", false);
            }

            switch (obj)
            {
                case TextAsset textAsset:
                    var bytes = textAsset.m_Script ?? Array.Empty<byte>();
                    map["m_Script.Length"] = new StructuralFieldValue(bytes.Length.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_Script.Sha256"] = new StructuralFieldValue(ComputeSha256Hex(bytes), "sha256", false);
                    break;

                case Texture2D tex:
                    map["m_Width"] = new StructuralFieldValue(tex.m_Width.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_Height"] = new StructuralFieldValue(tex.m_Height.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_TextureFormat"] = new StructuralFieldValue(tex.m_TextureFormat.ToString(), "TextureFormat", false);
                    map["m_MipCount"] = new StructuralFieldValue(tex.m_MipCount.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_ColorSpace"] = new StructuralFieldValue(tex.m_ColorSpace.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_IsReadable"] = new StructuralFieldValue(tex.m_IsReadable ? "true" : "false", "bool", false);
                    if (tex.m_TextureSettings != null)
                    {
                        map["m_TextureSettings.m_FilterMode"] = new StructuralFieldValue(tex.m_TextureSettings.m_FilterMode.ToString(CultureInfo.InvariantCulture), "int", false);
                        map["m_TextureSettings.m_Aniso"] = new StructuralFieldValue(tex.m_TextureSettings.m_Aniso.ToString(CultureInfo.InvariantCulture), "int", false);
                        map["m_TextureSettings.m_WrapMode"] = new StructuralFieldValue(tex.m_TextureSettings.m_WrapMode.ToString(CultureInfo.InvariantCulture), "int", false);
                    }
                    break;

                case GameObject go:
                    map["m_Name"] = new StructuralFieldValue(go.m_Name ?? string.Empty, "string", false);
                    map["m_Layer"] = new StructuralFieldValue(go.m_Layer.ToString(CultureInfo.InvariantCulture), "int", false);
                    map["m_Tag"] = new StructuralFieldValue(go.m_Tag.ToString(CultureInfo.InvariantCulture), "ushort", false);
                    map["m_IsActive"] = new StructuralFieldValue(go.m_IsActive ? "true" : "false", "bool", false);
                    if (go.m_Components != null)
                    {
                        for (int i = 0; i < go.m_Components.Length; i++)
                        {
                            map[$"m_Components[{i}]"] = FormatPPtrField(go.m_Components[i], ownerFile);
                        }
                    }
                    break;

                case Transform tr:
                    map["m_GameObject"] = FormatPPtrField(tr.m_GameObject, ownerFile);
                    map["m_Father"] = FormatPPtrField(tr.m_Father, ownerFile);
                    map["m_LocalPosition"] = new StructuralFieldValue(FormatVector3(tr.m_LocalPosition), "Vector3", false);
                    map["m_LocalRotation"] = new StructuralFieldValue(FormatQuaternion(tr.m_LocalRotation), "Quaternion", false);
                    map["m_LocalScale"] = new StructuralFieldValue(FormatVector3(tr.m_LocalScale), "Vector3", false);
                    if (tr.m_Children != null)
                    {
                        for (int i = 0; i < tr.m_Children.Length; i++)
                        {
                            map[$"m_Children[{i}]"] = FormatPPtrField(tr.m_Children[i], ownerFile);
                        }
                    }
                    break;

                default:
                    map["byteSize"] = new StructuralFieldValue(obj.byteSize.ToString(CultureInfo.InvariantCulture), "uint", false);
                    break;
            }

            return map;
        }

        private static void ExtractMaterialFields(Material mat, Dictionary<string, StructuralFieldValue> map)
        {
            var ownerFile = mat.assetsFile;
            map["m_Name"] = new StructuralFieldValue(mat.m_Name ?? string.Empty, "string", false);
            map["m_Shader"] = FormatPPtrField(mat.m_Shader, ownerFile);
            map["m_Parent"] = FormatPPtrField(mat.m_Parent, ownerFile);
            map["m_CustomRenderQueue"] = new StructuralFieldValue(mat.m_CustomRenderQueue.ToString(CultureInfo.InvariantCulture), "int", false);
            map["m_EnableInstancingVariants"] = new StructuralFieldValue(mat.m_EnableInstancingVariants ? "true" : "false", "bool", false);
            map["m_DoubleSidedGI"] = new StructuralFieldValue(mat.m_DoubleSidedGI ? "true" : "false", "bool", false);
            map["m_LightmapFlags"] = new StructuralFieldValue(mat.m_LightmapFlags.ToString(CultureInfo.InvariantCulture), "uint", false);

            var validKeywords = (mat.m_ValidKeywords ?? Array.Empty<string>())
                .Where(static k => !string.IsNullOrEmpty(k))
                .OrderBy(static k => k, StringComparer.Ordinal)
                .ToArray();
            map["m_ValidKeywords"] = new StructuralFieldValue(string.Join(", ", validKeywords), "string[]", false);

            var invalidKeywords = (mat.m_InvalidKeywords ?? Array.Empty<string>())
                .Where(static k => !string.IsNullOrEmpty(k))
                .OrderBy(static k => k, StringComparer.Ordinal)
                .ToArray();
            if (invalidKeywords.Length > 0)
            {
                map["m_InvalidKeywords"] = new StructuralFieldValue(string.Join(", ", invalidKeywords), "string[]", false);
            }

            if (mat.stringTagMap != null)
            {
                for (int i = 0; i < mat.stringTagMap.Length; i++)
                {
                    var tag = mat.stringTagMap[i];
                    map[$"stringTagMap[{tag.Key}]"] = new StructuralFieldValue(tag.Value ?? string.Empty, "string", false);
                }
            }

            if (mat.disabledShaderPasses != null && mat.disabledShaderPasses.Length > 0)
            {
                var passes = mat.disabledShaderPasses.OrderBy(static p => p, StringComparer.Ordinal).ToArray();
                map["disabledShaderPasses"] = new StructuralFieldValue(string.Join(", ", passes), "string[]", false);
            }

            var props = mat.m_SavedProperties;
            if (props == null)
            {
                return;
            }

            if (props.m_Floats != null)
            {
                for (int i = 0; i < props.m_Floats.Length; i++)
                {
                    var kv = props.m_Floats[i];
                    map[$"m_SavedProperties.m_Floats.{kv.Key}"] = new StructuralFieldValue(FormatFloat(kv.Value), "float", false);
                }
            }

            if (props.m_Ints != null)
            {
                for (int i = 0; i < props.m_Ints.Length; i++)
                {
                    var kv = props.m_Ints[i];
                    map[$"m_SavedProperties.m_Ints.{kv.Key}"] = new StructuralFieldValue(kv.Value.ToString(CultureInfo.InvariantCulture), "int", false);
                }
            }

            if (props.m_Colors != null)
            {
                for (int i = 0; i < props.m_Colors.Length; i++)
                {
                    var kv = props.m_Colors[i];
                    map[$"m_SavedProperties.m_Colors.{kv.Key}"] = new StructuralFieldValue(FormatColor(kv.Value), "Color", false);
                }
            }

            if (props.m_TexEnvs != null)
            {
                for (int i = 0; i < props.m_TexEnvs.Length; i++)
                {
                    var kv = props.m_TexEnvs[i];
                    var prefix = $"m_SavedProperties.m_TexEnvs.{kv.Key}";
                    if (kv.Value != null)
                    {
                        map[$"{prefix}.m_Texture"] = FormatPPtrField(kv.Value.m_Texture, ownerFile);
                        map[$"{prefix}.m_Scale"] = new StructuralFieldValue(FormatVector2(kv.Value.m_Scale), "Vector2", false);
                        map[$"{prefix}.m_Offset"] = new StructuralFieldValue(FormatVector2(kv.Value.m_Offset), "Vector2", false);
                    }
                }
            }
        }

        private static void ExtractShaderFields(Shader shader, Dictionary<string, StructuralFieldValue> map)
        {
            map["DisplayName"] = new StructuralFieldValue(shader.DisplayName ?? string.Empty, "string", false);
            map["m_ShaderIsBaked"] = new StructuralFieldValue(shader.m_ShaderIsBaked ? "true" : "false", "bool", false);

            var platforms = (shader.platforms ?? Array.Empty<ShaderCompilerPlatform>())
                .Select(static p => p.ToString())
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToArray();
            map["platforms"] = new StructuralFieldValue(string.Join(", ", platforms), "ShaderCompilerPlatform[]", false);

            var ownerFile = shader.assetsFile;
            if (shader.m_Dependencies != null)
            {
                for (int i = 0; i < shader.m_Dependencies.Length; i++)
                {
                    map[$"m_Dependencies[{i}]"] = FormatPPtrField(shader.m_Dependencies[i], ownerFile);
                }
            }

            if (shader.m_NonModifiableTextures != null)
            {
                for (int i = 0; i < shader.m_NonModifiableTextures.Length; i++)
                {
                    var kv = shader.m_NonModifiableTextures[i];
                    map[$"m_NonModifiableTextures.{kv.Key}"] = FormatPPtrField(kv.Value, ownerFile);
                }
            }

            var form = shader.m_ParsedForm;
            if (form == null)
            {
                return;
            }

            map["m_ParsedForm.m_Name"] = new StructuralFieldValue(form.m_Name ?? string.Empty, "string", false);
            map["m_ParsedForm.m_FallbackName"] = new StructuralFieldValue(form.m_FallbackName ?? string.Empty, "string", false);
            map["m_ParsedForm.m_CustomEditorName"] = new StructuralFieldValue(form.m_CustomEditorName ?? string.Empty, "string", false);
            map["m_ParsedForm.m_SubShaders.Count"] = new StructuralFieldValue((form.m_SubShaders?.Length ?? 0).ToString(CultureInfo.InvariantCulture), "int", false);

            var keywords = (form.m_KeywordNames ?? Array.Empty<string>())
                .OrderBy(static k => k, StringComparer.Ordinal)
                .ToArray();
            if (keywords.Length > 0)
            {
                map["m_ParsedForm.m_KeywordNames"] = new StructuralFieldValue(string.Join(", ", keywords), "string[]", false);
            }

            var props = form.m_PropInfo?.m_Props;
            if (props != null)
            {
                for (int i = 0; i < props.Length; i++)
                {
                    var p = props[i];
                    if (p == null)
                    {
                        continue;
                    }

                    string key = $"m_ParsedForm.m_PropInfo.{p.m_Name}";
                    map[$"{key}.m_Type"] = new StructuralFieldValue(p.m_Type.ToString(), "SerializedPropertyType", false);
                    map[$"{key}.m_Description"] = new StructuralFieldValue(p.m_Description ?? string.Empty, "string", false);
                    map[$"{key}.m_Flags"] = new StructuralFieldValue(p.m_Flags.ToString(CultureInfo.InvariantCulture), "uint", false);
                    if (p.m_Type == SerializedPropertyType.Texture && p.m_DefTexture != null)
                    {
                        map[$"{key}.m_DefTexture"] = new StructuralFieldValue(
                            $"{p.m_DefTexture.m_DefaultName} ({p.m_DefTexture.m_TexDim})",
                            "SerializedTextureProperty",
                            false);
                    }
                    else if (p.m_DefValue is { Length: > 0 })
                    {
                        map[$"{key}.m_DefValue"] = new StructuralFieldValue(
                            string.Join(", ", p.m_DefValue.Select(FormatFloat)),
                            "float[]",
                            false);
                    }
                }
            }
        }

        private static OrderedDictionary? TryReadTypeTreeSafely(Object obj)
        {
            if (obj.serializedType?.m_Type == null)
            {
                return null;
            }

            try
            {
                return obj.ToType();
            }
            catch
            {
                return null;
            }
        }

        private static void FlattenOrderedDictionary(
            OrderedDictionary dict,
            string prefix,
            SerializedFile? ownerFile,
            Dictionary<string, StructuralFieldValue> map,
            int depth,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > MaxStructuralRecursionDepth)
            {
                map[prefix] = new StructuralFieldValue("<max-depth>", "object", false);
                return;
            }

            if (TryFormatTypeTreePPtr(dict, ownerFile, out var pptrValue))
            {
                map[string.IsNullOrEmpty(prefix) ? "PPtr" : prefix] = pptrValue;
                return;
            }

            foreach (DictionaryEntry entry in dict)
            {
                ct.ThrowIfCancellationRequested();
                string keyName = entry.Key?.ToString() ?? string.Empty;
                string fieldPath = string.IsNullOrEmpty(prefix) ? keyName : $"{prefix}.{keyName}";
                FlattenValue(entry.Value, fieldPath, ownerFile, map, depth + 1, ct);
            }
        }

        private static void FlattenValue(
            object? value,
            string path,
            SerializedFile? ownerFile,
            Dictionary<string, StructuralFieldValue> map,
            int depth,
            CancellationToken ct)
        {
            if (value == null)
            {
                map[path] = new StructuralFieldValue("null", "null", false);
                return;
            }

            switch (value)
            {
                case OrderedDictionary nested:
                    FlattenOrderedDictionary(nested, path, ownerFile, map, depth, ct);
                    return;

                case byte[] rawBytes:
                    map[path] = new StructuralFieldValue(
                        $"byte[{rawBytes.Length}] sha256={ComputeSha256Hex(rawBytes)}",
                        "byte[]",
                        false);
                    return;

                case sbyte[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<sbyte>(arr.AsSpan(), "sbyte");
                    return;

                case short[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<short>(arr.AsSpan(), "short");
                    return;

                case ushort[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<ushort>(arr.AsSpan(), "ushort");
                    return;

                case int[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<int>(arr.AsSpan(), "int");
                    return;

                case uint[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<uint>(arr.AsSpan(), "uint");
                    return;

                case long[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<long>(arr.AsSpan(), "long");
                    return;

                case ulong[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<ulong>(arr.AsSpan(), "ulong");
                    return;

                case float[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<float>(arr.AsSpan(), "float");
                    return;

                case double[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<double>(arr.AsSpan(), "double");
                    return;

                case bool[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<bool>(arr.AsSpan(), "bool");
                    return;

                case char[] arr when arr.Length > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<char>(arr.AsSpan(), "char");
                    return;

                case List<byte> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<byte>(CollectionsMarshal.AsSpan(typedList), "byte");
                    return;

                case List<sbyte> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<sbyte>(CollectionsMarshal.AsSpan(typedList), "sbyte");
                    return;

                case List<short> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<short>(CollectionsMarshal.AsSpan(typedList), "short");
                    return;

                case List<ushort> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<ushort>(CollectionsMarshal.AsSpan(typedList), "ushort");
                    return;

                case List<int> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<int>(CollectionsMarshal.AsSpan(typedList), "int");
                    return;

                case List<uint> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<uint>(CollectionsMarshal.AsSpan(typedList), "uint");
                    return;

                case List<long> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<long>(CollectionsMarshal.AsSpan(typedList), "long");
                    return;

                case List<ulong> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<ulong>(CollectionsMarshal.AsSpan(typedList), "ulong");
                    return;

                case List<float> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<float>(CollectionsMarshal.AsSpan(typedList), "float");
                    return;

                case List<double> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<double>(CollectionsMarshal.AsSpan(typedList), "double");
                    return;

                case List<bool> typedList when typedList.Count > CompactArrayThreshold:
                    map[path] = HashPrimitiveArrayField<bool>(CollectionsMarshal.AsSpan(typedList), "bool");
                    return;

                case string s:
                    map[path] = new StructuralFieldValue(s, "string", false);
                    return;

                case float f:
                    map[path] = new StructuralFieldValue(FormatFloat(f), "float", false);
                    return;

                case double d:
                    map[path] = new StructuralFieldValue(d.ToString("R", CultureInfo.InvariantCulture), "double", false);
                    return;

                case bool b:
                    map[path] = new StructuralFieldValue(b ? "true" : "false", "bool", false);
                    return;

                case IFormattable fmt:
                    map[path] = new StructuralFieldValue(fmt.ToString(null, CultureInfo.InvariantCulture), value.GetType().Name, false);
                    return;

                case IList list:
                    if (list.Count == 0)
                    {
                        map[path] = new StructuralFieldValue("[]", "Array", false);
                        return;
                    }

                    if (list.Count > CompactArrayThreshold && TryHashUniformPrimitiveList(list, ct, out var hashedListValue))
                    {
                        map[path] = hashedListValue;
                        return;
                    }

                    for (int i = 0; i < list.Count; i++)
                    {
                        if ((i & 0xFF) == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                        }

                        FlattenValue(list[i], $"{path}[{i}]", ownerFile, map, depth + 1, ct);
                    }
                    return;

                default:
                    map[path] = new StructuralFieldValue(value.ToString() ?? string.Empty, value.GetType().Name, false);
                    return;
            }
        }

        private static unsafe StructuralFieldValue HashPrimitiveArrayField<T>(ReadOnlySpan<T> values, string elementTypeName)
            where T : unmanaged
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int elemSize = sizeof(T);
            int maxChunkElems = Math.Max(1, HashChunkBytes / elemSize);
            for (int offset = 0; offset < values.Length; offset += maxChunkElems)
            {
                int count = Math.Min(maxChunkElems, values.Length - offset);
                hash.AppendData(MemoryMarshal.AsBytes(values.Slice(offset, count)));
            }

            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            return new StructuralFieldValue(
                $"{elementTypeName}[{values.Length}] sha256={Convert.ToHexStringLower(digest)}",
                $"{elementTypeName}[]",
                false);
        }

        private static bool TryHashUniformPrimitiveList(
            IList list,
            CancellationToken ct,
            out StructuralFieldValue result)
        {
            result = default;
            var first = list[0];
            if (first is not (byte or sbyte or short or ushort or int or uint or long or ulong or float or double or bool))
            {
                return false;
            }

            var elemType = first.GetType();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buf = stackalloc byte[8];
            for (int i = 0; i < list.Count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var item = list[i];
                if (item == null || item.GetType() != elemType)
                {
                    return false;
                }

                switch (item)
                {
                    case byte b:
                        buf[0] = b;
                        hash.AppendData(buf.Slice(0, 1));
                        break;
                    case sbyte sb:
                        buf[0] = unchecked((byte)sb);
                        hash.AppendData(buf.Slice(0, 1));
                        break;
                    case bool bl:
                        buf[0] = bl ? (byte)1 : (byte)0;
                        hash.AppendData(buf.Slice(0, 1));
                        break;
                    case short s:
                        BinaryPrimitives.WriteInt16LittleEndian(buf, s);
                        hash.AppendData(buf.Slice(0, 2));
                        break;
                    case ushort us:
                        BinaryPrimitives.WriteUInt16LittleEndian(buf, us);
                        hash.AppendData(buf.Slice(0, 2));
                        break;
                    case int iv:
                        BinaryPrimitives.WriteInt32LittleEndian(buf, iv);
                        hash.AppendData(buf.Slice(0, 4));
                        break;
                    case uint uv:
                        BinaryPrimitives.WriteUInt32LittleEndian(buf, uv);
                        hash.AppendData(buf.Slice(0, 4));
                        break;
                    case float fv:
                        BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(fv));
                        hash.AppendData(buf.Slice(0, 4));
                        break;
                    case long lv:
                        BinaryPrimitives.WriteInt64LittleEndian(buf, lv);
                        hash.AppendData(buf.Slice(0, 8));
                        break;
                    case ulong ulv:
                        BinaryPrimitives.WriteUInt64LittleEndian(buf, ulv);
                        hash.AppendData(buf.Slice(0, 8));
                        break;
                    case double dv:
                        BinaryPrimitives.WriteInt64LittleEndian(buf, BitConverter.DoubleToInt64Bits(dv));
                        hash.AppendData(buf.Slice(0, 8));
                        break;
                }
            }

            string typeName = first switch
            {
                byte => "byte",
                sbyte => "sbyte",
                short => "short",
                ushort => "ushort",
                int => "int",
                uint => "uint",
                long => "long",
                ulong => "ulong",
                float => "float",
                double => "double",
                bool => "bool",
                _ => elemType.Name
            };

            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            result = new StructuralFieldValue(
                $"{typeName}[{list.Count}] sha256={Convert.ToHexStringLower(digest)}",
                $"{typeName}[]",
                false);
            return true;
        }

        private static bool TryFormatTypeTreePPtr(
            OrderedDictionary dict,
            SerializedFile? ownerFile,
            out StructuralFieldValue result)
        {
            result = default;
            if (dict.Count != 2 || !dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
            {
                return false;
            }

            if (!TryToInt32(dict["m_FileID"], out int fileId) || !TryToInt64(dict["m_PathID"], out long pathId))
            {
                return false;
            }

            result = new StructuralFieldValue(
                ResolvePPtrDisplay(ownerFile, fileId, pathId),
                "PPtr",
                IsPPtr: true);
            return true;
        }

        private static StructuralFieldValue FormatPPtrField<T>(PPtr<T>? pptr, SerializedFile? ownerFile) where T : Object
        {
            if (pptr == null || pptr.IsNull)
            {
                return new StructuralFieldValue("null", "PPtr", IsPPtr: true);
            }

            string resolved = ResolvePPtrDisplay(ownerFile, pptr.m_FileID, pptr.m_PathID);
            if (pptr.TryGet(out var targetObj) && targetObj != null)
            {
                string name = GetObjectDisplayName(targetObj);
                string sfName = SanitizeFileName(targetObj.assetsFile?.fileName);
                resolved = string.IsNullOrEmpty(name)
                    ? $"{sfName}#{targetObj.m_PathID} ({targetObj.type})"
                    : $"{sfName}#{targetObj.m_PathID} ({targetObj.type}: {name})";
            }

            return new StructuralFieldValue(resolved, "PPtr", IsPPtr: true);
        }

        private static StructuralFieldValue FormatMonoScriptPPtrField(PPtr<MonoScript>? pptr, SerializedFile? ownerFile)
        {
            if (pptr == null || pptr.IsNull)
            {
                return new StructuralFieldValue("null", "PPtr<MonoScript>", IsPPtr: true);
            }

            if (pptr.TryGet(out var script) && script != null)
            {
                string fullClass = string.IsNullOrWhiteSpace(script.m_Namespace)
                    ? script.m_ClassName
                    : $"{script.m_Namespace}.{script.m_ClassName}";
                string sfName = SanitizeFileName(script.assetsFile?.fileName);
                return new StructuralFieldValue(
                    $"{sfName}#{script.m_PathID} ({fullClass}, {script.m_AssemblyName})",
                    "PPtr<MonoScript>",
                    IsPPtr: true);
            }

            return FormatPPtrField(pptr, ownerFile);
        }

        private static string ResolvePPtrDisplay(SerializedFile? ownerFile, int fileId, long pathId)
        {
            if (pathId == 0)
            {
                return "null";
            }

            if (ownerFile == null)
            {
                return $"fileId={fileId}#pathId={pathId}";
            }

            SerializedFile? targetFile = null;
            string externalLabel = SanitizeFileName(ownerFile.fileName);

            if (fileId == 0)
            {
                targetFile = ownerFile;
            }
            else if (ownerFile.m_Externals != null && fileId > 0 && fileId <= ownerFile.m_Externals.Count)
            {
                var ext = ownerFile.m_Externals[fileId - 1];
                externalLabel = SanitizeFileName(!string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                var manager = ownerFile.assetsManager;
                if (manager != null)
                {
                    for (int i = 0; i < manager.assetsFileList.Count; i++)
                    {
                        var candidate = manager.assetsFileList[i];
                        if (string.Equals(candidate.fileName, ext.fileName, StringComparison.OrdinalIgnoreCase))
                        {
                            targetFile = candidate;
                            break;
                        }
                    }
                }
            }

            if (targetFile != null)
            {
                if (targetFile.TryGetObject(pathId, out var obj) && obj != null)
                {
                    string name = GetObjectDisplayName(obj);
                    return string.IsNullOrEmpty(name)
                        ? $"{externalLabel}#{pathId} ({obj.type})"
                        : $"{externalLabel}#{pathId} ({obj.type}: {name})";
                }

                if (targetFile.ObjectInfoDic != null && targetFile.ObjectInfoDic.TryGetValue(pathId, out var info))
                {
                    var classType = ClassIDTypeHelper.FromClassId(info.classID);
                    return $"{externalLabel}#{pathId} ({classType})";
                }
            }

            return $"{externalLabel}#{pathId}";
        }

        private static void DiffFieldMaps(
            Dictionary<string, StructuralFieldValue> baseline,
            Dictionary<string, StructuralFieldValue> target,
            List<SemanticFieldDiffEntry> entries,
            CancellationToken ct)
        {
            foreach (var (path, bVal) in baseline)
            {
                ct.ThrowIfCancellationRequested();
                if (!target.TryGetValue(path, out var tVal))
                {
                    entries.Add(new SemanticFieldDiffEntry(
                        path,
                        SemanticFieldChangeKind.Removed,
                        bVal.Value,
                        null,
                        bVal.ValueType,
                        bVal.IsPPtr));
                }
                else if (!string.Equals(bVal.Value, tVal.Value, StringComparison.Ordinal))
                {
                    entries.Add(new SemanticFieldDiffEntry(
                        path,
                        SemanticFieldChangeKind.Modified,
                        bVal.Value,
                        tVal.Value,
                        tVal.ValueType,
                        bVal.IsPPtr || tVal.IsPPtr));
                }
            }

            foreach (var (path, tVal) in target)
            {
                ct.ThrowIfCancellationRequested();
                if (!baseline.ContainsKey(path))
                {
                    entries.Add(new SemanticFieldDiffEntry(
                        path,
                        SemanticFieldChangeKind.Added,
                        null,
                        tVal.Value,
                        tVal.ValueType,
                        tVal.IsPPtr));
                }
            }
        }

        // =====================================================================
        // 2. Textual Diff (Streaming Linear-Space Myers LCS for Text/Shader/JSON)
        // =====================================================================

        public static TextualDiffResult DiffTextAssets(
            TextAsset baseline,
            TextAsset target,
            int contextLines = 3,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            string baseText = DecodeUtf8BestEffort(baseline.m_Script);
            string targetText = DecodeUtf8BestEffort(target.m_Script);
            return DiffText(
                baseText,
                targetText,
                FormatObjectLabel(baseline),
                FormatObjectLabel(target),
                mediaKind: "TextAsset",
                contextLines: contextLines,
                ct: ct);
        }

        public static TextualDiffResult DiffShaders(
            Shader baseline,
            Shader target,
            int contextLines = 3,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            string baseText = baseline.Convert();
            string targetText = target.Convert();
            return DiffText(
                baseText,
                targetText,
                FormatObjectLabel(baseline),
                FormatObjectLabel(target),
                mediaKind: "Shader",
                contextLines: contextLines,
                ct: ct);
        }

        public static TextualDiffResult DiffSerializedJson(
            Object baseline,
            Object target,
            int contextLines = 3,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            string baseJson = SerializeObjectToCanonicalJson(baseline, ct);
            string targetJson = SerializeObjectToCanonicalJson(target, ct);
            return DiffText(
                baseJson,
                targetJson,
                FormatObjectLabel(baseline),
                FormatObjectLabel(target),
                mediaKind: "SerializedJson",
                contextLines: contextLines,
                ct: ct);
        }

        private readonly record struct LineSpan(int Start, int Length);
        private readonly record struct RawDiffOp(TextDiffLineKind Kind, int BaselineLineNumber, int TargetLineNumber, int LineIndex);

        public static TextualDiffResult DiffText(
            string baselineText,
            string targetText,
            string baselineLabel = "baseline",
            string targetLabel = "target",
            string mediaKind = "PlainText",
            int contextLines = 3,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var safeBaseline = baselineText ?? string.Empty;
            var safeTarget = targetText ?? string.Empty;
            var baseSpans = SplitNormalizedLineSpans(safeBaseline);
            var targetSpans = SplitNormalizedLineSpans(safeTarget);
            var baseHashes = ComputeLineHashes(safeBaseline, baseSpans);
            var targetHashes = ComputeLineHashes(safeTarget, targetSpans);

            var ops = ComputeLinearSpaceDiff(safeBaseline, baseSpans, baseHashes, safeTarget, targetSpans, targetHashes, ct);

            int added = 0;
            int removed = 0;
            int unchanged = 0;
            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i].Kind)
                {
                    case TextDiffLineKind.Added:
                        added++;
                        break;
                    case TextDiffLineKind.Removed:
                        removed++;
                        break;
                    default:
                        unchanged++;
                        break;
                }
            }

            var hunks = BuildUnifiedHunks(safeBaseline, baseSpans, safeTarget, targetSpans, ops, Math.Max(0, contextLines));
            return new TextualDiffResult
            {
                BaselineLabel = SanitizeReportLabel(baselineLabel),
                TargetLabel = SanitizeReportLabel(targetLabel),
                MediaKind = mediaKind,
                BaselineLineCount = baseSpans.Count,
                TargetLineCount = targetSpans.Count,
                AddedLines = added,
                RemovedLines = removed,
                UnchangedLines = unchanged,
                Hunks = hunks
            };
        }

        private static List<LineSpan> SplitNormalizedLineSpans(string text)
        {
            var lines = new List<LineSpan>();
            if (string.IsNullOrEmpty(text))
            {
                return lines;
            }

            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    int len = i - start;
                    if (len > 0 && text[start + len - 1] == '\r')
                    {
                        len--;
                    }

                    lines.Add(new LineSpan(start, len));
                    start = i + 1;
                }
            }

            if (start < text.Length)
            {
                int len = text.Length - start;
                if (len > 0 && text[start + len - 1] == '\r')
                {
                    len--;
                }

                lines.Add(new LineSpan(start, len));
            }

            return lines;
        }

        private static ulong[] ComputeLineHashes(string text, List<LineSpan> spans)
        {
            var hashes = new ulong[spans.Count];
            var textSpan = text.AsSpan();
            for (int i = 0; i < spans.Count; i++)
            {
                var line = textSpan.Slice(spans[i].Start, spans[i].Length);
                ulong h = 14695981039346656037UL;
                for (int c = 0; c < line.Length; c++)
                {
                    h ^= line[c];
                    h *= 1099511628211UL;
                }

                hashes[i] = h;
            }

            return hashes;
        }

        private static List<RawDiffOp> ComputeLinearSpaceDiff(
            string baseText,
            List<LineSpan> a,
            ulong[] aHash,
            string targetText,
            List<LineSpan> b,
            ulong[] bHash,
            CancellationToken ct)
        {
            var result = new List<RawDiffOp>(Math.Max(a.Count, b.Count));
            int maxD = Math.Min((a.Count + b.Count + 1) / 2, MaxMyersStepsPerSplit);
            int maxArrayLen = 2 * maxD + 4;
            int[] vf = ArrayPool<int>.Shared.Rent(maxArrayLen);
            int[] vb = ArrayPool<int>.Shared.Rent(maxArrayLen);

            try
            {
                var state = new MyersDiffState(baseText, a, aHash, targetText, b, bHash, vf, vb, result, ct);
                state.DiffRange(0, a.Count, 0, b.Count);
                return result;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(vf);
                ArrayPool<int>.Shared.Return(vb);
            }
        }

        private sealed class MyersDiffState
        {
            private readonly string _baseText;
            private readonly List<LineSpan> _a;
            private readonly ulong[] _aHash;
            private readonly string _targetText;
            private readonly List<LineSpan> _b;
            private readonly ulong[] _bHash;
            private readonly int[] _vf;
            private readonly int[] _vb;
            private readonly List<RawDiffOp> _output;
            private readonly CancellationToken _ct;

            public MyersDiffState(
                string baseText,
                List<LineSpan> a,
                ulong[] aHash,
                string targetText,
                List<LineSpan> b,
                ulong[] bHash,
                int[] vf,
                int[] vb,
                List<RawDiffOp> output,
                CancellationToken ct)
            {
                _baseText = baseText;
                _a = a;
                _aHash = aHash;
                _targetText = targetText;
                _b = b;
                _bHash = bHash;
                _vf = vf;
                _vb = vb;
                _output = output;
                _ct = ct;
            }

            private bool LinesEqual(int ai, int bi) =>
                _aHash[ai] == _bHash[bi]
                && _a[ai].Length == _b[bi].Length
                && _baseText.AsSpan(_a[ai].Start, _a[ai].Length).SequenceEqual(_targetText.AsSpan(_b[bi].Start, _b[bi].Length));

            public void DiffRange(int a0, int a1, int b0, int b1)
            {
                _ct.ThrowIfCancellationRequested();

                while (a0 < a1 && b0 < b1 && LinesEqual(a0, b0))
                {
                    _output.Add(new RawDiffOp(TextDiffLineKind.Context, a0 + 1, b0 + 1, a0));
                    a0++;
                    b0++;
                }

                int suffixStartA = a1;
                int suffixStartB = b1;
                while (suffixStartA > a0 && suffixStartB > b0 && LinesEqual(suffixStartA - 1, suffixStartB - 1))
                {
                    suffixStartA--;
                    suffixStartB--;
                }

                int n = suffixStartA - a0;
                int m = suffixStartB - b0;

                if (n == 0)
                {
                    for (int bi = b0; bi < suffixStartB; bi++)
                    {
                        _output.Add(new RawDiffOp(TextDiffLineKind.Added, a0, bi + 1, bi));
                    }
                }
                else if (m == 0)
                {
                    for (int ai = a0; ai < suffixStartA; ai++)
                    {
                        _output.Add(new RawDiffOp(TextDiffLineKind.Removed, ai + 1, b0, ai));
                    }
                }
                else if (TryFindMiddleSnake(a0, suffixStartA, b0, suffixStartB, out int x, out int y, out int u, out int v))
                {
                    DiffRange(a0, x, b0, y);
                    for (int ai = x, bi = y; ai < u && bi < v; ai++, bi++)
                    {
                        _output.Add(new RawDiffOp(TextDiffLineKind.Context, ai + 1, bi + 1, ai));
                    }
                    DiffRange(u, suffixStartA, v, suffixStartB);
                }
                else
                {
                    for (int ai = a0; ai < suffixStartA; ai++)
                    {
                        _output.Add(new RawDiffOp(TextDiffLineKind.Removed, ai + 1, b0, ai));
                    }
                    for (int bi = b0; bi < suffixStartB; bi++)
                    {
                        _output.Add(new RawDiffOp(TextDiffLineKind.Added, suffixStartA, bi + 1, bi));
                    }
                }

                for (int ai = suffixStartA, bi = suffixStartB; ai < a1 && bi < b1; ai++, bi++)
                {
                    _output.Add(new RawDiffOp(TextDiffLineKind.Context, ai + 1, bi + 1, ai));
                }
            }

            private bool TryFindMiddleSnake(
                int a0,
                int a1,
                int b0,
                int b1,
                out int snakeStartA,
                out int snakeStartB,
                out int snakeEndA,
                out int snakeEndB)
            {
                snakeStartA = snakeStartB = snakeEndA = snakeEndB = 0;

                int n = a1 - a0;
                int m = b1 - b0;
                int delta = n - m;
                bool odd = (delta & 1) != 0;
                int maxD = Math.Min((n + m + 1) / 2, MaxMyersStepsPerSplit);
                int vOffset = maxD + 1;

                _vf[vOffset + 1] = 0;
                _vb[vOffset + 1] = 0;

                for (int d = 0; d <= maxD; d++)
                {
                    if ((d & 0x3F) == 0)
                    {
                        _ct.ThrowIfCancellationRequested();
                    }

                    for (int k = -d; k <= d; k += 2)
                    {
                        int x;
                        if (k == -d || (k != d && _vf[vOffset + k - 1] < _vf[vOffset + k + 1]))
                        {
                            x = _vf[vOffset + k + 1];
                        }
                        else
                        {
                            x = _vf[vOffset + k - 1] + 1;
                        }

                        int y = x - k;
                        int xStart = x;
                        int yStart = y;

                        while (x < n && y < m && LinesEqual(a0 + x, b0 + y))
                        {
                            x++;
                            y++;
                        }

                        _vf[vOffset + k] = x;

                        if (odd)
                        {
                            int rk = delta - k;
                            if (rk >= -(d - 1) && rk <= d - 1 && x + _vb[vOffset + rk] >= n)
                            {
                                snakeStartA = a0 + xStart;
                                snakeStartB = b0 + yStart;
                                snakeEndA = a0 + x;
                                snakeEndB = b0 + y;
                                return true;
                            }
                        }
                    }

                    for (int rk = -d; rk <= d; rk += 2)
                    {
                        int rx;
                        if (rk == -d || (rk != d && _vb[vOffset + rk - 1] < _vb[vOffset + rk + 1]))
                        {
                            rx = _vb[vOffset + rk + 1];
                        }
                        else
                        {
                            rx = _vb[vOffset + rk - 1] + 1;
                        }

                        int ry = rx - rk;
                        int rxStart = rx;
                        int ryStart = ry;

                        while (rx < n && ry < m && LinesEqual(a1 - 1 - rx, b1 - 1 - ry))
                        {
                            rx++;
                            ry++;
                        }

                        _vb[vOffset + rk] = rx;

                        if (!odd)
                        {
                            int k = delta - rk;
                            if (k >= -d && k <= d && _vf[vOffset + k] + rx >= n)
                            {
                                snakeStartA = a0 + n - rx;
                                snakeStartB = b0 + m - ry;
                                snakeEndA = a0 + n - rxStart;
                                snakeEndB = b0 + m - ryStart;
                                return true;
                            }
                        }
                    }
                }

                return false;
            }
        }

        private static List<TextDiffHunk> BuildUnifiedHunks(
            string baseText,
            List<LineSpan> baseSpans,
            string targetText,
            List<LineSpan> targetSpans,
            List<RawDiffOp> lines,
            int contextLines)
        {
            var hunks = new List<TextDiffHunk>();
            int count = lines.Count;
            int idx = 0;

            while (idx < count)
            {
                while (idx < count && lines[idx].Kind == TextDiffLineKind.Context)
                {
                    idx++;
                }

                if (idx >= count)
                {
                    break;
                }

                int hunkStart = Math.Max(0, idx - contextLines);
                int lastChange = idx;
                int cursor = idx;
                int trailingContext = 0;

                while (cursor < count)
                {
                    if (lines[cursor].Kind != TextDiffLineKind.Context)
                    {
                        lastChange = cursor;
                        trailingContext = 0;
                    }
                    else
                    {
                        trailingContext++;
                        if (trailingContext > contextLines * 2)
                        {
                            break;
                        }
                    }

                    cursor++;
                }

                int hunkEnd = Math.Min(count, lastChange + contextLines + 1);
                var hunkLines = new List<TextDiffLine>(hunkEnd - hunkStart);
                int baseCount = 0;
                int targetCount = 0;
                int baseStart = 0;
                int targetStart = 0;

                for (int i = hunkStart; i < hunkEnd; i++)
                {
                    var op = lines[i];
                    string text = op.Kind == TextDiffLineKind.Added
                        ? SliceLine(targetText, targetSpans[op.LineIndex])
                        : SliceLine(baseText, baseSpans[op.LineIndex]);
                    hunkLines.Add(new TextDiffLine(op.Kind, op.BaselineLineNumber, op.TargetLineNumber, text));
                    if (op.Kind != TextDiffLineKind.Added)
                    {
                        if (baseStart == 0)
                        {
                            baseStart = op.BaselineLineNumber;
                        }
                        baseCount++;
                    }
                    if (op.Kind != TextDiffLineKind.Removed)
                    {
                        if (targetStart == 0)
                        {
                            targetStart = op.TargetLineNumber;
                        }
                        targetCount++;
                    }
                }

                hunks.Add(new TextDiffHunk
                {
                    BaselineStartLine = baseStart,
                    BaselineLineCount = baseCount,
                    TargetStartLine = targetStart,
                    TargetLineCount = targetCount,
                    Lines = hunkLines
                });

                idx = hunkEnd;
            }

            return hunks;
        }

        private static string SliceLine(string source, LineSpan span) =>
            span.Length == 0 ? string.Empty : source.Substring(span.Start, span.Length);

        private static string SerializeObjectToCanonicalJson(Object obj, CancellationToken ct)
        {
            var fields = ExtractStructuralFields(obj, ct);
            var ordered = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in fields)
            {
                ordered[k] = v.Value;
            }

            return JsonSerializer.Serialize(ordered, IndentedJsonOptions);
        }

        // =====================================================================
        // 3. Reference Graph Diff (Added / Removed / Retargeted + Group Impact)
        // =====================================================================

        private struct EdgeTargetSet
        {
            public ScopedAssetKey First;
            public List<ScopedAssetKey>? Extra;

            public readonly bool HasMultiple => Extra != null && Extra.Count > 0;
            public readonly int TotalCount => 1 + (Extra?.Count ?? 0);

            public void AddAdditional(ScopedAssetKey target)
            {
                Extra ??= new List<ScopedAssetKey>(2);
                Extra.Add(target);
            }

            public readonly ScopedAssetKey GetAt(int index) => index == 0 ? First : Extra![index - 1];

            public readonly bool SequenceEquals(in EdgeTargetSet other)
            {
                if (TotalCount != other.TotalCount || !First.Equals(other.First))
                {
                    return false;
                }

                if (Extra != null)
                {
                    var otherExtra = other.Extra!;
                    for (int i = 0; i < Extra.Count; i++)
                    {
                        if (!Extra[i].Equals(otherExtra[i]))
                        {
                            return false;
                        }
                    }
                }

                return true;
            }
        }

        private readonly record struct DeltaNodeRef(
            ScopedAssetKey Source,
            ScopedAssetKey? BaseTarget,
            ScopedAssetKey? TargetTarget,
            ReferenceDeltaKind ChangeKind);

        public static ReferenceGraphDiffResult DiffReferenceGraphs(
            AssetDependencyGraph baseline,
            AssetDependencyGraph target,
            bool includeHeuristic = false,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();

            var baseBySourceRel = IndexEdgesBySourceAndRelation(baseline, includeHeuristic, ct);
            var targetBySourceRel = IndexEdgesBySourceAndRelation(target, includeHeuristic, ct);

            var outgoing = new List<ReferenceGraphDeltaEntry>();
            var deltaNodeRefs = new List<DeltaNodeRef>();
            int added = 0;
            int removed = 0;
            int retargeted = 0;

            HashSet<ScopedAssetKey>? scratchBaseSet = null;
            HashSet<ScopedAssetKey>? scratchTargetSet = null;
            List<ScopedAssetKey>? scratchOnlyBase = null;
            List<ScopedAssetKey>? scratchOnlyTarget = null;

            void EmitRemoved(ScopedAssetKey source, string relation, string srcName, ClassIDType srcType, ScopedAssetKey oldTarget)
            {
                ResolveNodeInfo(baseline, target, oldTarget, out string oldName, out ClassIDType oldType);
                removed++;
                string oldKey = oldTarget.FormattedKey;
                outgoing.Add(new ReferenceGraphDeltaEntry
                {
                    ChangeKind = ReferenceDeltaKind.Removed,
                    SourceKey = source.FormattedKey,
                    SourceName = srcName,
                    SourceType = srcType,
                    RelationLabel = relation,
                    BaselineTargetKey = oldKey,
                    BaselineTargetName = oldName,
                    BaselineTargetType = oldType,
                    Detail = $"Removed {relation} -> {oldKey} ({oldName})"
                });
                deltaNodeRefs.Add(new DeltaNodeRef(source, oldTarget, null, ReferenceDeltaKind.Removed));
            }

            void EmitAdded(ScopedAssetKey source, string relation, string srcName, ClassIDType srcType, ScopedAssetKey newTarget)
            {
                ResolveNodeInfo(target, baseline, newTarget, out string newName, out ClassIDType newType);
                added++;
                string newKey = newTarget.FormattedKey;
                outgoing.Add(new ReferenceGraphDeltaEntry
                {
                    ChangeKind = ReferenceDeltaKind.Added,
                    SourceKey = source.FormattedKey,
                    SourceName = srcName,
                    SourceType = srcType,
                    RelationLabel = relation,
                    TargetTargetKey = newKey,
                    TargetTargetName = newName,
                    TargetTargetType = newType,
                    Detail = $"Added {relation} -> {newKey} ({newName})"
                });
                deltaNodeRefs.Add(new DeltaNodeRef(source, null, newTarget, ReferenceDeltaKind.Added));
            }

            void EmitRetargeted(ScopedAssetKey source, string relation, string srcName, ClassIDType srcType, ScopedAssetKey oldTarget, ScopedAssetKey newTarget)
            {
                ResolveNodeInfo(baseline, target, oldTarget, out string oldName, out ClassIDType oldType);
                ResolveNodeInfo(target, baseline, newTarget, out string newName, out ClassIDType newType);
                retargeted++;
                string oldKey = oldTarget.FormattedKey;
                string newKey = newTarget.FormattedKey;
                outgoing.Add(new ReferenceGraphDeltaEntry
                {
                    ChangeKind = ReferenceDeltaKind.Retargeted,
                    SourceKey = source.FormattedKey,
                    SourceName = srcName,
                    SourceType = srcType,
                    RelationLabel = relation,
                    BaselineTargetKey = oldKey,
                    BaselineTargetName = oldName,
                    BaselineTargetType = oldType,
                    TargetTargetKey = newKey,
                    TargetTargetName = newName,
                    TargetTargetType = newType,
                    Detail = $"Retargeted {relation}: {oldKey} ({oldName}) -> {newKey} ({newName})"
                });
                deltaNodeRefs.Add(new DeltaNodeRef(source, oldTarget, newTarget, ReferenceDeltaKind.Retargeted));
            }

            int visited = 0;
            foreach (var (key, bTargets) in baseBySourceRel)
            {
                if ((visited++ & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (!targetBySourceRel.TryGetValue(key, out var tTargets))
                {
                    ResolveNodeInfo(baseline, target, key.Source, out string srcName, out ClassIDType srcType);
                    if (!bTargets.HasMultiple)
                    {
                        EmitRemoved(key.Source, key.Relation, srcName, srcType, bTargets.First);
                        continue;
                    }

                    scratchBaseSet ??= new HashSet<ScopedAssetKey>();
                    scratchOnlyBase ??= new List<ScopedAssetKey>();
                    scratchBaseSet.Clear();
                    scratchOnlyBase.Clear();
                    for (int i = 0; i < bTargets.TotalCount; i++)
                    {
                        var item = bTargets.GetAt(i);
                        if (scratchBaseSet.Add(item)) scratchOnlyBase.Add(item);
                    }
                    scratchOnlyBase.Sort();
                    for (int i = 0; i < scratchOnlyBase.Count; i++)
                    {
                        EmitRemoved(key.Source, key.Relation, srcName, srcType, scratchOnlyBase[i]);
                    }
                    continue;
                }

                if (!bTargets.HasMultiple && !tTargets.HasMultiple)
                {
                    if (bTargets.First.Equals(tTargets.First))
                    {
                        continue;
                    }

                    ResolveNodeInfo(baseline, target, key.Source, out string srcName, out ClassIDType srcType);
                    EmitRetargeted(key.Source, key.Relation, srcName, srcType, bTargets.First, tTargets.First);
                    continue;
                }

                if (bTargets.SequenceEquals(in tTargets))
                {
                    continue;
                }

                scratchBaseSet ??= new HashSet<ScopedAssetKey>();
                scratchTargetSet ??= new HashSet<ScopedAssetKey>();
                scratchOnlyBase ??= new List<ScopedAssetKey>();
                scratchOnlyTarget ??= new List<ScopedAssetKey>();
                scratchBaseSet.Clear();
                scratchTargetSet.Clear();
                scratchOnlyBase.Clear();
                scratchOnlyTarget.Clear();

                for (int i = 0; i < bTargets.TotalCount; i++)
                {
                    scratchBaseSet.Add(bTargets.GetAt(i));
                }
                for (int i = 0; i < tTargets.TotalCount; i++)
                {
                    scratchTargetSet.Add(tTargets.GetAt(i));
                }

                foreach (var item in scratchBaseSet)
                {
                    if (!scratchTargetSet.Contains(item)) scratchOnlyBase.Add(item);
                }
                foreach (var item in scratchTargetSet)
                {
                    if (!scratchBaseSet.Contains(item)) scratchOnlyTarget.Add(item);
                }

                if (scratchOnlyBase.Count == 0 && scratchOnlyTarget.Count == 0)
                {
                    continue;
                }

                scratchOnlyBase.Sort();
                scratchOnlyTarget.Sort();
                ResolveNodeInfo(baseline, target, key.Source, out string multiSrcName, out ClassIDType multiSrcType);
                if (scratchOnlyBase.Count == 1 && scratchOnlyTarget.Count == 1)
                {
                    EmitRetargeted(key.Source, key.Relation, multiSrcName, multiSrcType, scratchOnlyBase[0], scratchOnlyTarget[0]);
                    continue;
                }

                for (int i = 0; i < scratchOnlyBase.Count; i++)
                {
                    EmitRemoved(key.Source, key.Relation, multiSrcName, multiSrcType, scratchOnlyBase[i]);
                }
                for (int i = 0; i < scratchOnlyTarget.Count; i++)
                {
                    EmitAdded(key.Source, key.Relation, multiSrcName, multiSrcType, scratchOnlyTarget[i]);
                }
            }

            foreach (var (key, tTargets) in targetBySourceRel)
            {
                if ((visited++ & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (baseBySourceRel.ContainsKey(key))
                {
                    continue;
                }

                ResolveNodeInfo(baseline, target, key.Source, out string srcName, out ClassIDType srcType);
                if (!tTargets.HasMultiple)
                {
                    EmitAdded(key.Source, key.Relation, srcName, srcType, tTargets.First);
                    continue;
                }

                scratchTargetSet ??= new HashSet<ScopedAssetKey>();
                scratchOnlyTarget ??= new List<ScopedAssetKey>();
                scratchTargetSet.Clear();
                scratchOnlyTarget.Clear();
                for (int i = 0; i < tTargets.TotalCount; i++)
                {
                    var item = tTargets.GetAt(i);
                    if (scratchTargetSet.Add(item)) scratchOnlyTarget.Add(item);
                }
                scratchOnlyTarget.Sort();
                for (int i = 0; i < scratchOnlyTarget.Count; i++)
                {
                    EmitAdded(key.Source, key.Relation, srcName, srcType, scratchOnlyTarget[i]);
                }
            }

            baseBySourceRel.Clear();
            targetBySourceRel.Clear();

            outgoing.Sort(static (a, b) =>
            {
                int cmp = StringComparer.Ordinal.Compare(a.SourceKey, b.SourceKey);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.RelationLabel, b.RelationLabel);
                if (cmp != 0) return cmp;
                cmp = a.ChangeKind.CompareTo(b.ChangeKind);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.TargetTargetKey ?? a.BaselineTargetKey, b.TargetTargetKey ?? b.BaselineTargetKey);
            });

            var incoming = new List<ReferenceGraphDeltaEntry>(outgoing.Count);
            incoming.AddRange(outgoing);
            incoming.Sort(static (a, b) =>
            {
                string keyA = a.TargetTargetKey ?? a.BaselineTargetKey ?? string.Empty;
                string keyB = b.TargetTargetKey ?? b.BaselineTargetKey ?? string.Empty;
                int cmp = StringComparer.Ordinal.Compare(keyA, keyB);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.SourceKey, b.SourceKey);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.RelationLabel, b.RelationLabel);
            });

            var affectedGroups = SummarizeAffectedGroups(baseline, target, deltaNodeRefs, ct);

            return new ReferenceGraphDiffResult
            {
                BaselineNodeCount = baseline.NodeCount,
                TargetNodeCount = target.NodeCount,
                BaselineEdgeCount = baseline.EdgeCount,
                TargetEdgeCount = target.EdgeCount,
                AddedEdgeCount = added,
                RemovedEdgeCount = removed,
                RetargetedEdgeCount = retargeted,
                OutgoingDeltas = outgoing,
                IncomingDeltas = incoming,
                AffectedGroups = affectedGroups
            };
        }

        private static Dictionary<(ScopedAssetKey Source, string Relation), EdgeTargetSet> IndexEdgesBySourceAndRelation(
            AssetDependencyGraph graph,
            bool includeHeuristic,
            CancellationToken ct)
        {
            var edges = graph.Edges;
            var index = new Dictionary<(ScopedAssetKey Source, string Relation), EdgeTargetSet>(edges.Count);
            for (int i = 0; i < edges.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var edge = edges[i];
                if (!includeHeuristic && edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch)
                {
                    continue;
                }

                if (!edge.Target.HasValue)
                {
                    continue;
                }

                var k = (edge.Source, edge.RelationLabel ?? string.Empty);
                if (!index.TryGetValue(k, out var set))
                {
                    index[k] = new EdgeTargetSet { First = edge.Target.Value };
                    continue;
                }

                set.AddAdditional(edge.Target.Value);
                index[k] = set;
            }

            return index;
        }

        private static void ResolveNodeInfo(
            AssetDependencyGraph primary,
            AssetDependencyGraph secondary,
            ScopedAssetKey key,
            out string name,
            out ClassIDType type)
        {
            if (primary.TryGetNode(key, out var node) && node != null)
            {
                name = string.IsNullOrWhiteSpace(node.Name) ? $"{node.Type} ({key.PathId})" : node.Name;
                type = node.Type;
                return;
            }

            if (secondary.TryGetNode(key, out var fallback) && fallback != null)
            {
                name = string.IsNullOrWhiteSpace(fallback.Name) ? $"{fallback.Type} ({key.PathId})" : fallback.Name;
                type = fallback.Type;
                return;
            }

            name = key.FormattedKey;
            type = ClassIDType.UnknownType;
        }

        private static List<AffectedGroupSummary> SummarizeAffectedGroups(
            AssetDependencyGraph baseline,
            AssetDependencyGraph target,
            List<DeltaNodeRef> deltas,
            CancellationToken ct)
        {
            if (deltas.Count == 0)
            {
                return new List<AffectedGroupSummary>();
            }

            var touchedNodeKeys = new HashSet<ScopedAssetKey>(deltas.Count * 3);
            for (int i = 0; i < deltas.Count; i++)
            {
                var d = deltas[i];
                touchedNodeKeys.Add(d.Source);
                if (d.BaseTarget.HasValue) touchedNodeKeys.Add(d.BaseTarget.Value);
                if (d.TargetTarget.HasValue) touchedNodeKeys.Add(d.TargetTarget.Value);
            }

            var nodeToGroups = new Dictionary<ScopedAssetKey, HashSet<(AssetGroupingKind Kind, string GroupKey)>>(touchedNodeKeys.Count);
            var groupDisplayNames = new Dictionary<(AssetGroupingKind Kind, string GroupKey), string>();
            AssetGroupingKind[] kinds =
            [
                AssetGroupingKind.Scene,
                AssetGroupingKind.Prefab,
                AssetGroupingKind.Hierarchy,
                AssetGroupingKind.Material,
                AssetGroupingKind.Skeleton,
                AssetGroupingKind.Container
            ];

            void RegisterGraphGroups(AssetDependencyGraph g)
            {
                for (int k = 0; k < kinds.Length; k++)
                {
                    var kind = kinds[k];
                    var groups = g.GroupNodes(kind);
                    for (int i = 0; i < groups.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var grp = groups[i];
                        var grpNodes = grp.Nodes;
                        for (int n = 0; n < grpNodes.Count; n++)
                        {
                            var nk = grpNodes[n].Key;
                            if (!touchedNodeKeys.Contains(nk))
                            {
                                continue;
                            }

                            if (!nodeToGroups.TryGetValue(nk, out var set))
                            {
                                set = new HashSet<(AssetGroupingKind, string)>();
                                nodeToGroups[nk] = set;
                            }

                            var groupId = (kind, grp.GroupKey);
                            if (set.Add(groupId))
                            {
                                groupDisplayNames.TryAdd(groupId, grp.DisplayName);
                            }
                        }
                    }
                }
            }

            RegisterGraphGroups(baseline);
            RegisterGraphGroups(target);

            var accum = new Dictionary<(AssetGroupingKind Kind, string GroupKey), (string DisplayName, int Added, int Removed, int Retargeted, HashSet<ScopedAssetKey> Nodes)>();

            void Touch(ScopedAssetKey nodeKey, ReferenceDeltaKind changeKind)
            {
                if (!nodeToGroups.TryGetValue(nodeKey, out var groups))
                {
                    return;
                }

                foreach (var ak in groups)
                {
                    if (!accum.TryGetValue(ak, out var entry))
                    {
                        entry = (groupDisplayNames[ak], 0, 0, 0, new HashSet<ScopedAssetKey>());
                    }

                    entry.Nodes.Add(nodeKey);
                    switch (changeKind)
                    {
                        case ReferenceDeltaKind.Added:
                            entry.Added++;
                            break;
                        case ReferenceDeltaKind.Removed:
                            entry.Removed++;
                            break;
                        case ReferenceDeltaKind.Retargeted:
                            entry.Retargeted++;
                            break;
                    }

                    accum[ak] = entry;
                }
            }

            for (int i = 0; i < deltas.Count; i++)
            {
                var d = deltas[i];
                Touch(d.Source, d.ChangeKind);
                if (d.BaseTarget.HasValue) Touch(d.BaseTarget.Value, d.ChangeKind);
                if (d.TargetTarget.HasValue) Touch(d.TargetTarget.Value, d.ChangeKind);
            }

            var summaries = new List<AffectedGroupSummary>(accum.Count);
            foreach (var (key, val) in accum)
            {
                summaries.Add(new AffectedGroupSummary
                {
                    GroupingKind = key.Kind,
                    GroupKey = key.GroupKey,
                    DisplayName = val.DisplayName,
                    AddedEdgeCount = val.Added,
                    RemovedEdgeCount = val.Removed,
                    RetargetedEdgeCount = val.Retargeted,
                    AffectedNodeCount = val.Nodes.Count
                });
            }

            summaries.Sort(static (a, b) =>
            {
                int cmp = a.GroupingKind.CompareTo(b.GroupingKind);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.GroupKey, b.GroupKey);
            });

            return summaries;
        }

        // =====================================================================
        // 4. Visual & Media Diff: Texture2D, Mesh, AnimationClip
        // =====================================================================

        public static TextureVisualDiffResult DiffTextures(
            Texture2D baseline,
            Texture2D target,
            bool includeDiffHighlightBuffer = false,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();

            bool dimsMatch = baseline.m_Width == target.m_Width && baseline.m_Height == target.m_Height;

            if (!TryDecodeTextureToPooledBgra(baseline, out byte[]? basePooled, out int baseW, out int baseH, out int baseByteLen, out string baseErr))
            {
                return CreateTextureFailure(baseline, target, dimsMatch, $"Baseline texture decode failed: {baseErr}");
            }

            byte[]? targetPooled = null;
            try
            {
                if (!TryDecodeTextureToPooledBgra(target, out targetPooled, out int targetW, out int targetH, out int targetByteLen, out string targetErr))
                {
                    return CreateTextureFailure(baseline, target, dimsMatch, $"Target texture decode failed: {targetErr}");
                }

                return ComputePixelMetricsFromBgra(
                    baseline,
                    target,
                    basePooled!.AsSpan(0, baseByteLen),
                    baseW,
                    baseH,
                    targetPooled!.AsSpan(0, targetByteLen),
                    targetW,
                    targetH,
                    includeDiffHighlightBuffer,
                    ct);
            }
            finally
            {
                if (basePooled != null)
                {
                    ArrayPool<byte>.Shared.Return(basePooled);
                }
                if (targetPooled != null)
                {
                    ArrayPool<byte>.Shared.Return(targetPooled);
                }
            }
        }

        private static bool TryDecodeTextureToPooledBgra(
            Texture2D texture,
            out byte[]? pooledBuffer,
            out int width,
            out int height,
            out int byteLength,
            out string error)
        {
            pooledBuffer = null;
            width = texture.m_Width;
            height = texture.m_Height;
            byteLength = 0;
            error = string.Empty;

            if (width <= 0 || height <= 0)
            {
                error = $"invalid dimensions {width}x{height}";
                return false;
            }

            long expectedBytes = (long)width * height * 4L;
            if (expectedBytes <= 0 || expectedBytes > int.MaxValue)
            {
                error = $"buffer size overflow for {width}x{height}";
                return false;
            }

            int length = (int)expectedBytes;
            var converter = new Texture2DConverter(texture);
            if (converter.CanDecode())
            {
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                if (converter.DecodeTexture2D(buffer.AsSpan(0, length)))
                {
                    pooledBuffer = buffer;
                    byteLength = length;
                    return true;
                }

                ArrayPool<byte>.Shared.Return(buffer);
            }

            using var bitmap = texture.ConvertToImage(flip: false, unpackNormalMap: false, forceNormalMapUnpack: false);
            if (bitmap == null)
            {
                error = $"unsupported or unreadable format {texture.m_TextureFormat}";
                return false;
            }

            width = bitmap.Width;
            height = bitmap.Height;
            long bmpBytes = (long)width * height * 4L;
            if (bmpBytes <= 0 || bmpBytes > int.MaxValue)
            {
                error = $"decoded image size overflow for {width}x{height}";
                return false;
            }

            int bmpLen = (int)bmpBytes;
            var rented = ArrayPool<byte>.Shared.Rent(bmpLen);
            var srcSpan = bitmap.GetPixelSpan();
            int rowBytes = width * 4;
            if (bitmap.RowBytes == rowBytes && srcSpan.Length >= bmpLen)
            {
                srcSpan.Slice(0, bmpLen).CopyTo(rented.AsSpan(0, bmpLen));
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    srcSpan.Slice(y * bitmap.RowBytes, rowBytes).CopyTo(rented.AsSpan(y * rowBytes, rowBytes));
                }
            }

            pooledBuffer = rented;
            byteLength = bmpLen;
            return true;
        }

        private static TextureVisualDiffResult ComputePixelMetricsFromBgra(
            Texture2D baseline,
            Texture2D target,
            ReadOnlySpan<byte> baseBgra,
            int baseW,
            int baseH,
            ReadOnlySpan<byte> targetBgra,
            int targetW,
            int targetH,
            bool includeHighlight,
            CancellationToken ct)
        {
            int maxW = Math.Max(baseW, targetW);
            int maxH = Math.Max(baseH, targetH);
            long totalPixels = (long)maxW * maxH;

            long changedPixels = 0;
            long changedR = 0, changedG = 0, changedB = 0, changedA = 0;
            long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
            double sumSqError = 0.0;
            byte maxR = 0, maxG = 0, maxB = 0, maxA = 0;

            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            byte[]? highlight = includeHighlight ? new byte[checked(maxW * maxH * 4)] : null;

            for (int y = 0; y < maxH; y++)
            {
                if ((y & 0x3F) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                bool inBaseY = y < baseH;
                bool inTargetY = y < targetH;
                int baseRowOffset = inBaseY ? y * baseW * 4 : -1;
                int targetRowOffset = inTargetY ? y * targetW * 4 : -1;
                int highlightRowOffset = highlight != null ? y * maxW * 4 : -1;

                for (int x = 0; x < maxW; x++)
                {
                    byte bR = 0, bG = 0, bB = 0, bA = 0;
                    byte tR = 0, tG = 0, tB = 0, tA = 0;
                    bool inBase = inBaseY && x < baseW;
                    bool inTarget = inTargetY && x < targetW;

                    if (inBase)
                    {
                        int bi = baseRowOffset + (x << 2);
                        bB = baseBgra[bi];
                        bG = baseBgra[bi + 1];
                        bR = baseBgra[bi + 2];
                        bA = baseBgra[bi + 3];
                    }

                    if (inTarget)
                    {
                        int ti = targetRowOffset + (x << 2);
                        tB = targetBgra[ti];
                        tG = targetBgra[ti + 1];
                        tR = targetBgra[ti + 2];
                        tA = targetBgra[ti + 3];
                    }

                    int dR = Math.Abs(bR - tR);
                    int dG = Math.Abs(bG - tG);
                    int dB = Math.Abs(bB - tB);
                    int dA = Math.Abs(bA - tA);

                    bool pixelChanged = !inBase || !inTarget || (dR | dG | dB | dA) != 0;
                    if (pixelChanged)
                    {
                        changedPixels++;
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;

                        if (dR > 0) changedR++;
                        if (dG > 0) changedG++;
                        if (dB > 0) changedB++;
                        if (dA > 0) changedA++;

                        if (dR > maxR) maxR = (byte)dR;
                        if (dG > maxG) maxG = (byte)dG;
                        if (dB > maxB) maxB = (byte)dB;
                        if (dA > maxA) maxA = (byte)dA;

                        sumR += dR;
                        sumG += dG;
                        sumB += dB;
                        sumA += dA;
                        sumSqError += (double)(dR * dR + dG * dG + dB * dB + dA * dA);
                    }

                    if (highlight != null)
                    {
                        int hi = highlightRowOffset + (x << 2);
                        if (pixelChanged)
                        {
                            int maxD = Math.Max(Math.Max(dR, dG), Math.Max(dB, dA));
                            highlight[hi] = 255;
                            highlight[hi + 1] = (byte)Math.Clamp(255 - maxD, 0, 255);
                            highlight[hi + 2] = 64;
                            highlight[hi + 3] = 255;
                        }
                        else
                        {
                            byte lum = (byte)((bR * 77 + bG * 150 + bB * 29) >> 10);
                            highlight[hi] = lum;
                            highlight[hi + 1] = lum;
                            highlight[hi + 2] = lum;
                            highlight[hi + 3] = 255;
                        }
                    }
                }
            }

            double invPixels = totalPixels > 0 ? 1.0 / totalPixels : 0.0;
            double maeR = sumR * invPixels;
            double maeG = sumG * invPixels;
            double maeB = sumB * invPixels;
            double maeA = sumA * invPixels;
            double overallMae = (sumR + sumG + sumB + sumA) * invPixels * 0.25;
            double mse = totalPixels > 0 ? sumSqError / (totalPixels * 4.0) : 0.0;
            double psnr = mse <= 0.0 ? double.PositiveInfinity : 10.0 * Math.Log10((255.0 * 255.0) / mse);
            byte maxChannelDelta = Math.Max(Math.Max(maxR, maxG), Math.Max(maxB, maxA));

            bool dimsMatch = baseW == targetW && baseH == targetH;
            bool identical = dimsMatch && changedPixels == 0;

            return new TextureVisualDiffResult
            {
                BaselineName = baseline.m_Name ?? string.Empty,
                TargetName = target.m_Name ?? string.Empty,
                BaselineWidth = baseW,
                BaselineHeight = baseH,
                BaselineFormat = baseline.m_TextureFormat,
                BaselineMipCount = baseline.m_MipCount,
                TargetWidth = targetW,
                TargetHeight = targetH,
                TargetFormat = target.m_TextureFormat,
                TargetMipCount = target.m_MipCount,
                DimensionsMatch = dimsMatch,
                DecodedSuccessfully = true,
                DiagnosticNote = identical
                    ? "Pixels are identical across all RGBA channels."
                    : string.Create(CultureInfo.InvariantCulture, $"{changedPixels:N0} of {totalPixels:N0} pixels changed ({changedPixels * 100.0 * invPixels:F2}%), MAE={overallMae:F3}, PSNR={(double.IsPositiveInfinity(psnr) ? "Infinity" : psnr.ToString("F2", CultureInfo.InvariantCulture))} dB."),
                TotalPixels = totalPixels,
                ChangedPixels = changedPixels,
                ChangedPixelPercent = changedPixels * 100.0 * invPixels,
                MeanAbsoluteError = overallMae,
                MaxChannelDelta = maxChannelDelta,
                PsnrDb = psnr,
                IsPixelIdentical = identical,
                Red = new ChannelDiffMetrics(maeR, maxR, changedR),
                Green = new ChannelDiffMetrics(maeG, maxG, changedG),
                Blue = new ChannelDiffMetrics(maeB, maxB, changedB),
                Alpha = new ChannelDiffMetrics(maeA, maxA, changedA),
                ChangedBounds = maxX >= 0 ? new TextureDiffBoundingBox(minX, minY, maxX, maxY) : null,
                DiffHighlightWidth = highlight != null ? maxW : 0,
                DiffHighlightHeight = highlight != null ? maxH : 0,
                DiffHighlightRgba = highlight,
                HasVisualDifferences = !identical,
                DecodedBuffersReleased = true
            };
        }

        private static TextureVisualDiffResult CreateTextureFailure(
            Texture2D baseline,
            Texture2D target,
            bool dimsMatch,
            string note)
        {
            return new TextureVisualDiffResult
            {
                BaselineName = baseline.m_Name ?? string.Empty,
                TargetName = target.m_Name ?? string.Empty,
                BaselineWidth = baseline.m_Width,
                BaselineHeight = baseline.m_Height,
                BaselineFormat = baseline.m_TextureFormat,
                BaselineMipCount = baseline.m_MipCount,
                TargetWidth = target.m_Width,
                TargetHeight = target.m_Height,
                TargetFormat = target.m_TextureFormat,
                TargetMipCount = target.m_MipCount,
                DimensionsMatch = dimsMatch,
                DecodedSuccessfully = false,
                DiagnosticNote = note,
                HasVisualDifferences = !dimsMatch || baseline.m_TextureFormat != target.m_TextureFormat,
                DecodedBuffersReleased = true
            };
        }

        public static MeshSemanticDiffResult DiffMeshes(
            Mesh baseline,
            Mesh target,
            bool releaseProcessedDataAfterDiff = true,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();

            bool baseReleased = false;
            bool targetReleased = false;

            int baseVertCount = 0, targetVertCount = 0;
            int baseIdxCount = 0, targetIdxCount = 0;
            int baseSubCount = 0, targetSubCount = 0;
            int baseBlendCount = 0, targetBlendCount = 0;
            int baseBindCount = 0, targetBindCount = 0;
            List<string> baseAttrs;
            List<string> targetAttrs;
            List<MeshSubMeshDiffEntry> subMeshDeltas;
            List<MeshChannelDiffEntry> channelDeltas;
            float[] baseMin;
            float[] baseMax;
            float[] targetMin;
            float[] targetMax;
            double boundsDelta;
            double maxVertexDelta = 0.0;

            try
            {
                baseline.EnsureProcessed();
                target.EnsureProcessed();

                baseVertCount = baseline.m_VertexCount;
                targetVertCount = target.m_VertexCount;
                baseIdxCount = baseline.m_Indices?.Count ?? 0;
                targetIdxCount = target.m_Indices?.Count ?? 0;
                baseSubCount = baseline.m_SubMeshes?.Length ?? 0;
                targetSubCount = target.m_SubMeshes?.Length ?? 0;
                baseBlendCount = baseline.m_Shapes?.shapes?.Length ?? 0;
                targetBlendCount = target.m_Shapes?.shapes?.Length ?? 0;
                baseBindCount = baseline.m_BindPose?.Length ?? 0;
                targetBindCount = target.m_BindPose?.Length ?? 0;

                baseAttrs = CollectMeshAttributes(baseline);
                targetAttrs = CollectMeshAttributes(target);
                subMeshDeltas = DiffSubMeshes(baseline.m_SubMeshes, target.m_SubMeshes);
                channelDeltas = DiffMeshChannels(baseline.m_VertexData?.m_Channels, target.m_VertexData?.m_Channels);

                ComputeMeshBounds(baseline, out baseMin, out baseMax);
                ComputeMeshBounds(target, out targetMin, out targetMax);
                boundsDelta = ComputeMaxCornerDelta(baseMin, baseMax, targetMin, targetMax);

                if (baseVertCount == targetVertCount
                    && baseline.m_Vertices != null
                    && target.m_Vertices != null
                    && baseline.m_Vertices.Length == target.m_Vertices.Length)
                {
                    int stride = baseVertCount > 0 ? baseline.m_Vertices.Length / baseVertCount : 3;
                    if (stride >= 3)
                    {
                        var bv = baseline.m_Vertices;
                        var tv = target.m_Vertices;
                        for (int i = 0; i < baseVertCount; i++)
                        {
                            if ((i & 0x3FFF) == 0)
                            {
                                ct.ThrowIfCancellationRequested();
                            }

                            int o = i * stride;
                            double dx = bv[o] - tv[o];
                            double dy = bv[o + 1] - tv[o + 1];
                            double dz = bv[o + 2] - tv[o + 2];
                            double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                            if (dist > maxVertexDelta)
                            {
                                maxVertexDelta = dist;
                            }
                        }
                    }
                }
            }
            finally
            {
                if (releaseProcessedDataAfterDiff && baseline.CanReleaseProcessedData)
                {
                    baseReleased = baseline.ReleaseProcessedData();
                }

                if (releaseProcessedDataAfterDiff && target.CanReleaseProcessedData)
                {
                    targetReleased = target.ReleaseProcessedData();
                }
            }

            var addedAttrs = targetAttrs.Except(baseAttrs, StringComparer.Ordinal).OrderBy(static s => s, StringComparer.Ordinal).ToList();
            var removedAttrs = baseAttrs.Except(targetAttrs, StringComparer.Ordinal).OrderBy(static s => s, StringComparer.Ordinal).ToList();

            bool hasChanges = baseVertCount != targetVertCount
                || baseIdxCount != targetIdxCount
                || baseSubCount != targetSubCount
                || baseBlendCount != targetBlendCount
                || baseBindCount != targetBindCount
                || addedAttrs.Count > 0
                || removedAttrs.Count > 0
                || subMeshDeltas.Count > 0
                || channelDeltas.Count > 0
                || boundsDelta > 1e-6
                || maxVertexDelta > 1e-6;

            return new MeshSemanticDiffResult
            {
                BaselineName = baseline.m_Name ?? string.Empty,
                TargetName = target.m_Name ?? string.Empty,
                HasChanges = hasChanges,
                BaselineVertexCount = baseVertCount,
                TargetVertexCount = targetVertCount,
                BaselineIndexCount = baseIdxCount,
                TargetIndexCount = targetIdxCount,
                BaselineSubMeshCount = baseSubCount,
                TargetSubMeshCount = targetSubCount,
                BaselineBlendShapeCount = baseBlendCount,
                TargetBlendShapeCount = targetBlendCount,
                BaselineBindPoseCount = baseBindCount,
                TargetBindPoseCount = targetBindCount,
                BaselineAttributes = baseAttrs,
                TargetAttributes = targetAttrs,
                AddedAttributes = addedAttrs,
                RemovedAttributes = removedAttrs,
                SubMeshDeltas = subMeshDeltas,
                ChannelDeltas = channelDeltas,
                BaselineBoundsMin = baseMin,
                BaselineBoundsMax = baseMax,
                TargetBoundsMin = targetMin,
                TargetBoundsMax = targetMax,
                BoundsMaxCornerDelta = boundsDelta,
                MaxVertexPositionDelta = maxVertexDelta,
                BaselineProcessedDataReleased = baseReleased,
                TargetProcessedDataReleased = targetReleased
            };
        }

        private static List<string> CollectMeshAttributes(Mesh mesh)
        {
            var attrs = new List<string>(14);
            if (mesh.m_Vertices is { Length: > 0 }) attrs.Add("Position");
            if (mesh.m_Normals is { Length: > 0 }) attrs.Add("Normal");
            if (mesh.m_Tangents is { Length: > 0 }) attrs.Add("Tangent");
            if (mesh.m_Colors is { Length: > 0 }) attrs.Add("Color");
            if (mesh.m_UV0 is { Length: > 0 }) attrs.Add("UV0");
            if (mesh.m_UV1 is { Length: > 0 }) attrs.Add("UV1");
            if (mesh.m_UV2 is { Length: > 0 }) attrs.Add("UV2");
            if (mesh.m_UV3 is { Length: > 0 }) attrs.Add("UV3");
            if (mesh.m_UV4 is { Length: > 0 }) attrs.Add("UV4");
            if (mesh.m_UV5 is { Length: > 0 }) attrs.Add("UV5");
            if (mesh.m_UV6 is { Length: > 0 }) attrs.Add("UV6");
            if (mesh.m_UV7 is { Length: > 0 }) attrs.Add("UV7");
            if (mesh.m_Skin is { Length: > 0 }) attrs.Add("Skin");
            if (mesh.m_Shapes?.shapes is { Length: > 0 }) attrs.Add("BlendShapes");
            if (mesh.m_BindPose is { Length: > 0 }) attrs.Add("BindPose");
            return attrs;
        }

        private static List<MeshSubMeshDiffEntry> DiffSubMeshes(SubMesh[]? baseline, SubMesh[]? target)
        {
            var b = baseline ?? Array.Empty<SubMesh>();
            var t = target ?? Array.Empty<SubMesh>();
            int max = Math.Max(b.Length, t.Length);
            var deltas = new List<MeshSubMeshDiffEntry>();

            for (int i = 0; i < max; i++)
            {
                if (i >= b.Length)
                {
                    deltas.Add(new MeshSubMeshDiffEntry(
                        i,
                        SemanticFieldChangeKind.Added,
                        $"Added SubMesh[{i}]: topology={t[i].topology}, indices={t[i].indexCount}, vertices={t[i].vertexCount}"));
                }
                else if (i >= t.Length)
                {
                    deltas.Add(new MeshSubMeshDiffEntry(
                        i,
                        SemanticFieldChangeKind.Removed,
                        $"Removed SubMesh[{i}]: topology={b[i].topology}, indices={b[i].indexCount}, vertices={b[i].vertexCount}"));
                }
                else
                {
                    var bs = b[i];
                    var ts = t[i];
                    var parts = new List<string>(5);
                    if (bs.topology != ts.topology) parts.Add($"topology {bs.topology}->{ts.topology}");
                    if (bs.indexCount != ts.indexCount) parts.Add($"indexCount {bs.indexCount}->{ts.indexCount}");
                    if (bs.vertexCount != ts.vertexCount) parts.Add($"vertexCount {bs.vertexCount}->{ts.vertexCount}");
                    if (bs.firstVertex != ts.firstVertex) parts.Add($"firstVertex {bs.firstVertex}->{ts.firstVertex}");
                    if (bs.firstByte != ts.firstByte) parts.Add($"firstByte {bs.firstByte}->{ts.firstByte}");

                    if (parts.Count > 0)
                    {
                        deltas.Add(new MeshSubMeshDiffEntry(
                            i,
                            SemanticFieldChangeKind.Modified,
                            $"SubMesh[{i}]: {string.Join(", ", parts)}"));
                    }
                }
            }

            return deltas;
        }

        private static List<MeshChannelDiffEntry> DiffMeshChannels(ChannelInfo[]? baseline, ChannelInfo[]? target)
        {
            var b = baseline ?? Array.Empty<ChannelInfo>();
            var t = target ?? Array.Empty<ChannelInfo>();
            int max = Math.Max(b.Length, t.Length);
            var deltas = new List<MeshChannelDiffEntry>();

            for (int i = 0; i < max; i++)
            {
                if (i >= b.Length)
                {
                    if (t[i].dimension > 0)
                    {
                        deltas.Add(new MeshChannelDiffEntry(
                            i,
                            SemanticFieldChangeKind.Added,
                            $"Channel[{i}]: stream={t[i].stream}, offset={t[i].offset}, format={t[i].format}, dim={t[i].dimension}"));
                    }
                }
                else if (i >= t.Length)
                {
                    if (b[i].dimension > 0)
                    {
                        deltas.Add(new MeshChannelDiffEntry(
                            i,
                            SemanticFieldChangeKind.Removed,
                            $"Channel[{i}]: stream={b[i].stream}, offset={b[i].offset}, format={b[i].format}, dim={b[i].dimension}"));
                    }
                }
                else if (b[i].stream != t[i].stream
                    || b[i].offset != t[i].offset
                    || b[i].format != t[i].format
                    || b[i].dimension != t[i].dimension)
                {
                    deltas.Add(new MeshChannelDiffEntry(
                        i,
                        SemanticFieldChangeKind.Modified,
                        $"Channel[{i}]: (s={b[i].stream},o={b[i].offset},f={b[i].format},d={b[i].dimension}) -> (s={t[i].stream},o={t[i].offset},f={t[i].format},d={t[i].dimension})"));
                }
            }

            return deltas;
        }

        private static void ComputeMeshBounds(Mesh mesh, out float[] min, out float[] max)
        {
            if (mesh.m_Vertices is { Length: >= 3 } verts && mesh.m_VertexCount > 0)
            {
                int stride = verts.Length / mesh.m_VertexCount;
                if (stride >= 3)
                {
                    float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                    float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
                    for (int i = 0; i < mesh.m_VertexCount; i++)
                    {
                        int o = i * stride;
                        float x = verts[o];
                        float y = verts[o + 1];
                        float z = verts[o + 2];
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (z < minZ) minZ = z;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                        if (z > maxZ) maxZ = z;
                    }

                    min = new[] { minX, minY, minZ };
                    max = new[] { maxX, maxY, maxZ };
                    return;
                }
            }

            if (mesh.m_SubMeshes is { Length: > 0 })
            {
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
                bool any = false;
                for (int i = 0; i < mesh.m_SubMeshes.Length; i++)
                {
                    var aabb = mesh.m_SubMeshes[i].localAABB;
                    if (aabb == null)
                    {
                        continue;
                    }

                    any = true;
                    minX = Math.Min(minX, aabb.m_Center.X - aabb.m_Extent.X);
                    minY = Math.Min(minY, aabb.m_Center.Y - aabb.m_Extent.Y);
                    minZ = Math.Min(minZ, aabb.m_Center.Z - aabb.m_Extent.Z);
                    maxX = Math.Max(maxX, aabb.m_Center.X + aabb.m_Extent.X);
                    maxY = Math.Max(maxY, aabb.m_Center.Y + aabb.m_Extent.Y);
                    maxZ = Math.Max(maxZ, aabb.m_Center.Z + aabb.m_Extent.Z);
                }

                if (any)
                {
                    min = new[] { minX, minY, minZ };
                    max = new[] { maxX, maxY, maxZ };
                    return;
                }
            }

            min = new float[3];
            max = new float[3];
        }

        private static double ComputeMaxCornerDelta(float[] baseMin, float[] baseMax, float[] targetMin, float[] targetMax)
        {
            double maxDelta = 0.0;
            for (int i = 0; i < 3; i++)
            {
                double dMin = Math.Abs((double)baseMin[i] - targetMin[i]);
                double dMax = Math.Abs((double)baseMax[i] - targetMax[i]);
                if (dMin > maxDelta) maxDelta = dMin;
                if (dMax > maxDelta) maxDelta = dMax;
            }

            return maxDelta;
        }

        public static AnimationClipSemanticDiffResult DiffAnimationClips(
            AnimationClip baseline,
            AnimationClip target,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();

            float baseDuration = ComputeClipDuration(baseline);
            float targetDuration = ComputeClipDuration(target);
            bool baseLoopTime = baseline.m_MuscleClip?.m_LoopTime ?? false;
            bool targetLoopTime = target.m_MuscleClip?.m_LoopTime ?? false;
            bool baseLoopBlend = baseline.m_MuscleClip?.m_LoopBlend ?? false;
            bool targetLoopBlend = target.m_MuscleClip?.m_LoopBlend ?? false;
            int baseEventCount = baseline.m_Events?.Length ?? 0;
            int targetEventCount = target.m_Events?.Length ?? 0;

            var metadataDeltas = new List<SemanticFieldDiffEntry>();
            CompareMetaFloat(metadataDeltas, "Duration", baseDuration, targetDuration);
            CompareMetaFloat(metadataDeltas, "m_SampleRate", baseline.m_SampleRate, target.m_SampleRate);
            CompareMetaInt(metadataDeltas, "m_WrapMode", baseline.m_WrapMode, target.m_WrapMode);
            CompareMetaBool(metadataDeltas, "m_LoopTime", baseLoopTime, targetLoopTime);
            CompareMetaBool(metadataDeltas, "m_LoopBlend", baseLoopBlend, targetLoopBlend);
            CompareMetaBool(metadataDeltas, "m_Legacy", baseline.m_Legacy, target.m_Legacy);
            CompareMetaBool(metadataDeltas, "m_Compressed", baseline.m_Compressed, target.m_Compressed);
            CompareMetaBool(metadataDeltas, "m_UseHighQualityCurve", baseline.m_UseHighQualityCurve, target.m_UseHighQualityCurve);
            CompareMetaInt(metadataDeltas, "m_Events.Length", baseEventCount, targetEventCount);

            string baseEventsHash = ComputeAnimationEventsDigestStreaming(baseline, ct);
            string targetEventsHash = ComputeAnimationEventsDigestStreaming(target, ct);
            if (!string.Equals(baseEventsHash, targetEventsHash, StringComparison.Ordinal))
            {
                metadataDeltas.Add(new SemanticFieldDiffEntry(
                    "m_Events.ContentSha256",
                    SemanticFieldChangeKind.Modified,
                    baseEventsHash,
                    targetEventsHash,
                    "sha256"));
            }

            string baseSamplesHash = ComputeAnimationSamplesDigestStreaming(baseline, ct);
            string targetSamplesHash = ComputeAnimationSamplesDigestStreaming(target, ct);
            if (!string.Equals(baseSamplesHash, targetSamplesHash, StringComparison.Ordinal))
            {
                metadataDeltas.Add(new SemanticFieldDiffEntry(
                    "CurveSamples.Sha256",
                    SemanticFieldChangeKind.Modified,
                    baseSamplesHash,
                    targetSamplesHash,
                    "sha256"));
            }

            var baseCurves = ExtractAnimationCurveDescriptorsStreaming(baseline, ct);
            var targetCurves = ExtractAnimationCurveDescriptorsStreaming(target, ct);

            var curveDeltas = new List<AnimationCurveDiffEntry>();
            foreach (var (key, bDesc) in baseCurves)
            {
                ct.ThrowIfCancellationRequested();
                if (!targetCurves.TryGetValue(key, out var tDesc))
                {
                    curveDeltas.Add(new AnimationCurveDiffEntry(
                        bDesc.Path,
                        bDesc.PropertyName,
                        bDesc.CurveKind,
                        SemanticFieldChangeKind.Removed,
                        bDesc.KeyframeCount,
                        null,
                        $"Removed {bDesc.CurveKind} curve on '{bDesc.Path}.{bDesc.PropertyName}'"));
                }
                else if (bDesc.KeyframeCount != tDesc.KeyframeCount || bDesc.TargetType != tDesc.TargetType)
                {
                    curveDeltas.Add(new AnimationCurveDiffEntry(
                        tDesc.Path,
                        tDesc.PropertyName,
                        tDesc.CurveKind,
                        SemanticFieldChangeKind.Modified,
                        bDesc.KeyframeCount,
                        tDesc.KeyframeCount,
                        $"Modified {tDesc.CurveKind} curve on '{tDesc.Path}.{tDesc.PropertyName}': keyframes {bDesc.KeyframeCount} -> {tDesc.KeyframeCount}, type {bDesc.TargetType} -> {tDesc.TargetType}"));
                }
            }

            foreach (var (key, tDesc) in targetCurves)
            {
                ct.ThrowIfCancellationRequested();
                if (!baseCurves.ContainsKey(key))
                {
                    curveDeltas.Add(new AnimationCurveDiffEntry(
                        tDesc.Path,
                        tDesc.PropertyName,
                        tDesc.CurveKind,
                        SemanticFieldChangeKind.Added,
                        null,
                        tDesc.KeyframeCount,
                        $"Added {tDesc.CurveKind} curve on '{tDesc.Path}.{tDesc.PropertyName}'"));
                }
            }

            curveDeltas.Sort(static (a, b) =>
            {
                int cmp = StringComparer.Ordinal.Compare(a.Path, b.Path);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.PropertyName, b.PropertyName);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.CurveKind, b.CurveKind);
            });

            int baseCurveCount = baseCurves.Count;
            int targetCurveCount = targetCurves.Count;
            bool hasChanges = metadataDeltas.Count > 0 || curveDeltas.Count > 0;

            return new AnimationClipSemanticDiffResult
            {
                BaselineName = baseline.m_Name ?? string.Empty,
                TargetName = target.m_Name ?? string.Empty,
                HasChanges = hasChanges,
                BaselineDuration = baseDuration,
                TargetDuration = targetDuration,
                BaselineSampleRate = baseline.m_SampleRate,
                TargetSampleRate = target.m_SampleRate,
                BaselineWrapMode = baseline.m_WrapMode,
                TargetWrapMode = target.m_WrapMode,
                BaselineLoopTime = baseLoopTime,
                TargetLoopTime = targetLoopTime,
                BaselineLoopBlend = baseLoopBlend,
                TargetLoopBlend = targetLoopBlend,
                BaselineLegacy = baseline.m_Legacy,
                TargetLegacy = target.m_Legacy,
                BaselineTotalCurveCount = baseCurveCount,
                TargetTotalCurveCount = targetCurveCount,
                BaselineEventCount = baseEventCount,
                TargetEventCount = targetEventCount,
                CurveDeltas = curveDeltas,
                MetadataDeltas = metadataDeltas,
                MaterializedDenseKeyframes = false
            };
        }

        private static string ComputeAnimationEventsDigestStreaming(AnimationClip clip, CancellationToken ct)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendHashTag(hash, "anim-events-v1");
            var events = clip.m_Events;
            if (events == null || events.Length == 0)
            {
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(buf, events.Length);
            hash.AppendData(buf.Slice(0, 4));

            for (int i = 0; i < events.Length; i++)
            {
                if ((i & 0xFF) == 0) ct.ThrowIfCancellationRequested();
                var ev = events[i];
                if (ev == null)
                {
                    AppendHashTag(hash, "<null>");
                    continue;
                }

                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(ev.time));
                hash.AppendData(buf.Slice(0, 4));
                AppendHashTag(hash, ev.functionName ?? string.Empty);
                AppendHashTag(hash, ev.data ?? string.Empty);
                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(ev.floatParameter));
                hash.AppendData(buf.Slice(0, 4));
                BinaryPrimitives.WriteInt32LittleEndian(buf, ev.intParameter);
                hash.AppendData(buf.Slice(0, 4));
                BinaryPrimitives.WriteInt32LittleEndian(buf, ev.messageOptions);
                hash.AppendData(buf.Slice(0, 4));
                BinaryPrimitives.WriteInt32LittleEndian(buf, ev.objectReferenceParameter?.m_FileID ?? 0);
                hash.AppendData(buf.Slice(0, 4));
                BinaryPrimitives.WriteInt64LittleEndian(buf, ev.objectReferenceParameter?.m_PathID ?? 0L);
                hash.AppendData(buf);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static string ComputeAnimationSamplesDigestStreaming(AnimationClip clip, CancellationToken ct)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendHashTag(hash, "anim-samples-v1");
            Span<byte> scalar = stackalloc byte[16];

            var muscleClip = clip.m_MuscleClip?.m_Clip;
            if (muscleClip != null)
            {
                if (muscleClip.m_StreamedClip?.data is { Length: > 0 } streamedData)
                {
                    AppendHashTag(hash, "streamed");
                    BinaryPrimitives.WriteInt32LittleEndian(scalar, streamedData.Length);
                    hash.AppendData(scalar.Slice(0, 4));
                    hash.AppendData(MemoryMarshal.AsBytes(streamedData.AsSpan()));
                }

                if (muscleClip.m_DenseClip?.m_SampleArray is { Length: > 0 } denseSamples)
                {
                    AppendHashTag(hash, "dense");
                    BinaryPrimitives.WriteInt32LittleEndian(scalar, muscleClip.m_DenseClip.m_FrameCount);
                    BinaryPrimitives.WriteUInt32LittleEndian(scalar.Slice(4), muscleClip.m_DenseClip.m_CurveCount);
                    BinaryPrimitives.WriteInt32LittleEndian(scalar.Slice(8), BitConverter.SingleToInt32Bits(muscleClip.m_DenseClip.m_SampleRate));
                    BinaryPrimitives.WriteInt32LittleEndian(scalar.Slice(12), BitConverter.SingleToInt32Bits(muscleClip.m_DenseClip.m_BeginTime));
                    hash.AppendData(scalar);
                    hash.AppendData(MemoryMarshal.AsBytes(denseSamples.AsSpan()));
                }

                if (muscleClip.m_ConstantClip?.data is { Length: > 0 } constData)
                {
                    AppendHashTag(hash, "constant");
                    BinaryPrimitives.WriteInt32LittleEndian(scalar, constData.Length);
                    hash.AppendData(scalar.Slice(0, 4));
                    hash.AppendData(MemoryMarshal.AsBytes(constData.AsSpan()));
                }

                if (muscleClip.m_ACLClip != null)
                {
                    AppendHashTag(hash, "acl");
                    BinaryPrimitives.WriteUInt32LittleEndian(scalar, muscleClip.m_ACLClip.FrameCount);
                    BinaryPrimitives.WriteUInt32LittleEndian(scalar.Slice(4), muscleClip.m_ACLClip.CurveCount);
                    hash.AppendData(scalar.Slice(0, 8));
                    if (muscleClip.m_ACLClip.Tracks is { Length: > 0 } tracks)
                    {
                        hash.AppendData(tracks);
                    }
                }
            }

            if (clip.m_PositionCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-pos");
                for (int i = 0; i < clip.m_PositionCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_PositionCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    HashVector3Keyframes(hash, c.curve?.m_Curve);
                }
            }

            if (clip.m_RotationCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-rot");
                for (int i = 0; i < clip.m_RotationCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_RotationCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    HashQuaternionKeyframes(hash, c.curve?.m_Curve);
                }
            }

            if (clip.m_CompressedRotationCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-crot");
                for (int i = 0; i < clip.m_CompressedRotationCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_CompressedRotationCurves[i];
                    AppendHashTag(hash, c.m_Path ?? string.Empty);
                    if (c.m_Times?.m_Data is { Length: > 0 } tData) hash.AppendData(tData);
                    if (c.m_Values?.m_Data is { Length: > 0 } vData) hash.AppendData(vData);
                    if (c.m_Slopes?.m_Data is { Length: > 0 } sData) hash.AppendData(sData);
                }
            }

            if (clip.m_EulerCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-euler");
                for (int i = 0; i < clip.m_EulerCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_EulerCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    HashVector3Keyframes(hash, c.curve?.m_Curve);
                }
            }

            if (clip.m_ScaleCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-scale");
                for (int i = 0; i < clip.m_ScaleCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_ScaleCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    HashVector3Keyframes(hash, c.curve?.m_Curve);
                }
            }

            if (clip.m_FloatCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-float");
                for (int i = 0; i < clip.m_FloatCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_FloatCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    AppendHashTag(hash, c.attribute ?? string.Empty);
                    HashFloatKeyframes(hash, c.curve?.m_Curve);
                }
            }

            if (clip.m_PPtrCurves is { Length: > 0 })
            {
                AppendHashTag(hash, "legacy-pptr");
                for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_PPtrCurves[i];
                    AppendHashTag(hash, c.path ?? string.Empty);
                    AppendHashTag(hash, c.attribute ?? string.Empty);
                    if (c.curve != null)
                    {
                        for (int k = 0; k < c.curve.Length; k++)
                        {
                            var kf = c.curve[k];
                            BinaryPrimitives.WriteInt32LittleEndian(scalar, BitConverter.SingleToInt32Bits(kf.time));
                            BinaryPrimitives.WriteInt32LittleEndian(scalar.Slice(4), kf.value?.m_FileID ?? 0);
                            BinaryPrimitives.WriteInt64LittleEndian(scalar.Slice(8), kf.value?.m_PathID ?? 0L);
                            hash.AppendData(scalar);
                        }
                    }
                }
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static void HashFloatKeyframes(IncrementalHash hash, Keyframe<float>[]? keys)
        {
            if (keys == null || keys.Length == 0) return;
            Span<byte> buf = stackalloc byte[16];
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(k.time));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4), BitConverter.SingleToInt32Bits(k.value));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8), BitConverter.SingleToInt32Bits(k.inSlope));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(12), BitConverter.SingleToInt32Bits(k.outSlope));
                hash.AppendData(buf);
            }
        }

        private static void HashVector3Keyframes(IncrementalHash hash, Keyframe<Vector3>[]? keys)
        {
            if (keys == null || keys.Length == 0) return;
            Span<byte> buf = stackalloc byte[16];
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(k.time));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4), BitConverter.SingleToInt32Bits(k.value.X));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8), BitConverter.SingleToInt32Bits(k.value.Y));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(12), BitConverter.SingleToInt32Bits(k.value.Z));
                hash.AppendData(buf);
            }
        }

        private static void HashQuaternionKeyframes(IncrementalHash hash, Keyframe<Quaternion>[]? keys)
        {
            if (keys == null || keys.Length == 0) return;
            Span<byte> buf = stackalloc byte[20];
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(k.time));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4), BitConverter.SingleToInt32Bits(k.value.X));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8), BitConverter.SingleToInt32Bits(k.value.Y));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(12), BitConverter.SingleToInt32Bits(k.value.Z));
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(16), BitConverter.SingleToInt32Bits(k.value.W));
                hash.AppendData(buf);
            }
        }

        private static void AppendHashTag(IncrementalHash hash, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                Span<byte> zeroLen = stackalloc byte[4];
                zeroLen.Clear();
                hash.AppendData(zeroLen);
                return;
            }

            if (value.Length <= 128)
            {
                Span<byte> buf = stackalloc byte[4 + (128 * 3)];
                int byteCount = Encoding.UTF8.GetBytes(value, buf.Slice(4));
                BinaryPrimitives.WriteInt32LittleEndian(buf, byteCount);
                hash.AppendData(buf.Slice(0, 4 + byteCount));
                return;
            }

            int totalUtf8Bytes = Encoding.UTF8.GetByteCount(value);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, totalUtf8Bytes);
            hash.AppendData(len);

            const int chunkByteSize = 16 * 1024;
            int rentSize = Math.Min(totalUtf8Bytes, chunkByteSize);
            byte[] rented = ArrayPool<byte>.Shared.Rent(rentSize);
            try
            {
                var encoder = Encoding.UTF8.GetEncoder();
                ReadOnlySpan<char> remaining = value.AsSpan();
                while (!remaining.IsEmpty)
                {
                    encoder.Convert(remaining, rented.AsSpan(0, rentSize), flush: true, out int charsUsed, out int bytesUsed, out bool completed);
                    if (bytesUsed > 0)
                    {
                        hash.AppendData(rented, 0, bytesUsed);
                    }

                    remaining = remaining.Slice(charsUsed);
                    if (completed)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static float ComputeClipDuration(AnimationClip clip)
        {
            if (clip.m_MuscleClip != null)
            {
                float span = clip.m_MuscleClip.m_StopTime - clip.m_MuscleClip.m_StartTime;
                return span > 0f ? span : clip.m_MuscleClip.m_StopTime;
            }

            float maxTime = 0f;
            if (clip.m_PositionCurves != null)
            {
                for (int i = 0; i < clip.m_PositionCurves.Length; i++)
                {
                    var keys = clip.m_PositionCurves[i].curve?.m_Curve;
                    if (keys is { Length: > 0 } && keys[^1].time > maxTime) maxTime = keys[^1].time;
                }
            }
            if (clip.m_RotationCurves != null)
            {
                for (int i = 0; i < clip.m_RotationCurves.Length; i++)
                {
                    var keys = clip.m_RotationCurves[i].curve?.m_Curve;
                    if (keys is { Length: > 0 } && keys[^1].time > maxTime) maxTime = keys[^1].time;
                }
            }
            if (clip.m_ScaleCurves != null)
            {
                for (int i = 0; i < clip.m_ScaleCurves.Length; i++)
                {
                    var keys = clip.m_ScaleCurves[i].curve?.m_Curve;
                    if (keys is { Length: > 0 } && keys[^1].time > maxTime) maxTime = keys[^1].time;
                }
            }
            if (clip.m_FloatCurves != null)
            {
                for (int i = 0; i < clip.m_FloatCurves.Length; i++)
                {
                    var keys = clip.m_FloatCurves[i].curve?.m_Curve;
                    if (keys is { Length: > 0 } && keys[^1].time > maxTime) maxTime = keys[^1].time;
                }
            }

            return maxTime;
        }

        private static Dictionary<(string Path, string Property, string Kind), AnimationCurveDescriptor> ExtractAnimationCurveDescriptorsStreaming(
            AnimationClip clip,
            CancellationToken ct)
        {
            var result = new Dictionary<(string Path, string Property, string Kind), AnimationCurveDescriptor>();

            void Add(string path, string prop, string kind, int keyCount, ClassIDType targetType)
            {
                string normPath = path ?? string.Empty;
                string normProp = prop ?? string.Empty;
                result[(normPath, normProp, kind)] = new AnimationCurveDescriptor(normPath, normProp, kind, keyCount, targetType);
            }

            if (clip.m_PositionCurves != null)
            {
                for (int i = 0; i < clip.m_PositionCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_PositionCurves[i];
                    Add(c.path, "m_LocalPosition", "Position", c.curve?.m_Curve?.Length ?? 0, ClassIDType.Transform);
                }
            }

            if (clip.m_RotationCurves != null)
            {
                for (int i = 0; i < clip.m_RotationCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_RotationCurves[i];
                    Add(c.path, "m_LocalRotation", "Rotation", c.curve?.m_Curve?.Length ?? 0, ClassIDType.Transform);
                }
            }

            if (clip.m_CompressedRotationCurves != null)
            {
                for (int i = 0; i < clip.m_CompressedRotationCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_CompressedRotationCurves[i];
                    Add(c.m_Path, "m_LocalRotation", "CompressedRotation", (int)(c.m_Times?.m_NumItems ?? 0), ClassIDType.Transform);
                }
            }

            if (clip.m_EulerCurves != null)
            {
                for (int i = 0; i < clip.m_EulerCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_EulerCurves[i];
                    Add(c.path, "localEulerAnglesRaw", "Euler", c.curve?.m_Curve?.Length ?? 0, ClassIDType.Transform);
                }
            }

            if (clip.m_ScaleCurves != null)
            {
                for (int i = 0; i < clip.m_ScaleCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_ScaleCurves[i];
                    Add(c.path, "m_LocalScale", "Scale", c.curve?.m_Curve?.Length ?? 0, ClassIDType.Transform);
                }
            }

            if (clip.m_FloatCurves != null)
            {
                for (int i = 0; i < clip.m_FloatCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_FloatCurves[i];
                    Add(c.path, c.attribute, "Float", c.curve?.m_Curve?.Length ?? 0, c.classID);
                }
            }

            if (clip.m_PPtrCurves != null)
            {
                for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var c = clip.m_PPtrCurves[i];
                    Add(c.path, c.attribute, "PPtr", c.curve?.Length ?? 0, (ClassIDType)c.classID);
                }
            }

            // Stream GenericBinding metadata without unpacking DenseClip/StreamedClip sample arrays.
            var bindings = clip.m_ClipBindingConstant?.genericBindings;
            if (bindings is { Length: > 0 })
            {
                int denseFrames = clip.m_MuscleClip?.m_Clip?.m_DenseClip?.m_FrameCount ?? 0;
                uint streamedCurves = clip.m_MuscleClip?.m_Clip?.m_StreamedClip?.curveCount ?? 0;
                uint denseCurves = clip.m_MuscleClip?.m_Clip?.m_DenseClip?.m_CurveCount ?? 0;
                int slotCursor = 0;

                for (int i = 0; i < bindings.Length; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var binding = bindings[i];
                    int width = AnimationClipBindingConstant.GetBindingCurveWidth(binding);
                    string path = binding.path == 0 ? string.Empty : $"hash_{binding.path:x8}";
                    string propName = FormatGenericBindingProperty(binding);
                    string kind = binding.isPPtrCurve != 0
                        ? "GenericPPtr"
                        : binding.isIntCurve != 0
                            ? "GenericInt"
                            : "GenericFloat";

                    int estimatedSamples = slotCursor < streamedCurves
                        ? -1
                        : slotCursor < streamedCurves + denseCurves
                            ? denseFrames
                            : 1;

                    Add(path, propName, kind, estimatedSamples, binding.typeID);
                    slotCursor += width;
                }
            }

            return result;
        }

        private static string FormatGenericBindingProperty(GenericBinding binding)
        {
            if (binding.typeID == ClassIDType.Transform)
            {
                return binding.attribute switch
                {
                    1 => "m_LocalPosition",
                    2 => "m_LocalRotation",
                    3 => "m_LocalScale",
                    4 => "localEulerAnglesRaw",
                    _ => $"attr_{binding.attribute:x8}"
                };
            }

            if (binding.attribute == 2015549526u)
            {
                return "m_Sprite";
            }

            return $"attr_{binding.attribute:x8}";
        }

        // =====================================================================
        // 5. Pair & Build-Level Semantic Comparison
        // =====================================================================

        public static AssetPairSemanticDiff CompareAssetObjects(
            Object baseline,
            Object target,
            string baselineRelativePath = "",
            string targetRelativePath = "",
            SnapshotAssetChangeKind snapshotChangeKind = SnapshotAssetChangeKind.Modified,
            SemanticBuildDiffOptions? options = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);
            ct.ThrowIfCancellationRequested();
            options ??= new SemanticBuildDiffOptions();

            StructuralDiffResult? structural = null;
            TextualDiffResult? textual = null;
            TextureVisualDiffResult? texture = null;
            MeshSemanticDiffResult? mesh = null;
            AnimationClipSemanticDiffResult? anim = null;

            bool semanticallyModified = false;
            var summaryParts = new List<string>(3);

            if (baseline is Texture2D bTex && target is Texture2D tTex)
            {
                texture = DiffTextures(bTex, tTex, options.IncludeTextureDiffHighlightBuffers, ct);
                structural = DiffObjectsStructurally(bTex, tTex, ct);
                semanticallyModified = texture.HasVisualDifferences || structural.HasChanges;
                summaryParts.Add(texture.DiagnosticNote);
            }
            else if (baseline is Mesh bMesh && target is Mesh tMesh)
            {
                mesh = DiffMeshes(bMesh, tMesh, options.ReleaseMeshProcessedDataAfterDiff, ct);
                semanticallyModified = mesh.HasChanges;
                summaryParts.Add($"Vertices {mesh.BaselineVertexCount}->{mesh.TargetVertexCount}, Indices {mesh.BaselineIndexCount}->{mesh.TargetIndexCount}, SubMeshes {mesh.BaselineSubMeshCount}->{mesh.TargetSubMeshCount}");
            }
            else if (baseline is AnimationClip bClip && target is AnimationClip tClip)
            {
                anim = DiffAnimationClips(bClip, tClip, ct);
                semanticallyModified = anim.HasChanges;
                summaryParts.Add($"Duration {anim.BaselineDuration:F3}s->{anim.TargetDuration:F3}s, Curves {anim.BaselineTotalCurveCount}->{anim.TargetTotalCurveCount} ({anim.CurveDeltas.Count} delta(s))");
            }
            else if (baseline is TextAsset bText && target is TextAsset tText)
            {
                textual = DiffTextAssets(bText, tText, options.TextContextLines, ct);
                semanticallyModified = textual.HasChanges;
                summaryParts.Add($"+{textual.AddedLines}/-{textual.RemovedLines} lines");
            }
            else if (baseline is Shader bShader && target is Shader tShader)
            {
                structural = DiffObjectsStructurally(bShader, tShader, ct);
                textual = DiffShaders(bShader, tShader, options.TextContextLines, ct);
                semanticallyModified = structural.HasChanges || textual.HasChanges;
                summaryParts.Add($"{structural.Entries.Count} parameter delta(s), +{textual.AddedLines}/-{textual.RemovedLines} shader lines");
            }
            else
            {
                structural = DiffObjectsStructurally(baseline, target, ct);
                semanticallyModified = structural.HasChanges;
                summaryParts.Add($"{structural.Entries.Count} field delta(s)");
            }

            string name = GetObjectDisplayName(target);
            if (string.IsNullOrEmpty(name))
            {
                name = GetObjectDisplayName(baseline);
            }

            var semanticKind = semanticallyModified
                ? SnapshotSemanticChangeKind.Modified
                : snapshotChangeKind switch
                {
                    SnapshotAssetChangeKind.Relocated => SnapshotSemanticChangeKind.Relocated,
                    SnapshotAssetChangeKind.CompressionOnly => SnapshotSemanticChangeKind.CompressionOnly,
                    SnapshotAssetChangeKind.MetadataOnly => SnapshotSemanticChangeKind.MetadataOnly,
                    SnapshotAssetChangeKind.Repackaged => SnapshotSemanticChangeKind.Repacked,
                    SnapshotAssetChangeKind.Moved => SnapshotSemanticChangeKind.Moved,
                    SnapshotAssetChangeKind.Renamed => SnapshotSemanticChangeKind.Renamed,
                    SnapshotAssetChangeKind.Added => SnapshotSemanticChangeKind.Added,
                    SnapshotAssetChangeKind.Removed => SnapshotSemanticChangeKind.Removed,
                    _ => SnapshotSemanticChangeKind.Unchanged
                };

            return new AssetPairSemanticDiff
            {
                BaselineRelativePath = SanitizeReportLabel(baselineRelativePath),
                TargetRelativePath = SanitizeReportLabel(targetRelativePath),
                SerializedFileName = SanitizeFileName(target.assetsFile?.fileName ?? baseline.assetsFile?.fileName),
                BaselinePathId = baseline.m_PathID,
                TargetPathId = target.m_PathID,
                AssetType = target.type,
                TypeName = AssetItem.GetCachedTypeString(target.type),
                Name = string.IsNullOrEmpty(name) ? $"{target.type} ({target.m_PathID})" : name,
                SnapshotChangeKind = snapshotChangeKind,
                SemanticChangeKind = semanticKind,
                IsSemanticallyModified = semanticallyModified,
                StructuralDiff = structural,
                TextualDiff = textual,
                TextureDiff = texture,
                MeshDiff = mesh,
                AnimationClipDiff = anim,
                Summary = summaryParts.Count > 0 ? string.Join("; ", summaryParts) : "No semantic differences."
            };
        }

        public static SemanticBuildDiffReport CompareBuilds(
            string baselineDirectory,
            string targetDirectory,
            string? baselineLabel = null,
            string? targetLabel = null,
            SemanticBuildDiffOptions? options = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(baselineDirectory) || !Directory.Exists(baselineDirectory))
            {
                throw new DirectoryNotFoundException("Baseline build directory was not found.");
            }
            if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
            {
                throw new DirectoryNotFoundException("Target build directory was not found.");
            }

            options ??= new SemanticBuildDiffOptions();
            var snapOptions = new PortableSnapshotOptions { IncludeContentHashes = true };
            var baseSnapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDirectory, snapOptions, ct);
            var targetSnapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDirectory, snapOptions, ct);

            return CompareSnapshotsWithRoots(
                baseSnapshot,
                baselineDirectory,
                targetSnapshot,
                targetDirectory,
                baselineLabel ?? Path.GetFileName(baselineDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                targetLabel ?? Path.GetFileName(targetDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                options,
                ct);
        }

        public static SemanticBuildDiffReport CompareSnapshotsWithRoots(
            PortableBuildSnapshot baselineSnapshot,
            string? baselineRootDirectory,
            PortableBuildSnapshot targetSnapshot,
            string? targetRootDirectory,
            string? baselineLabel = null,
            string? targetLabel = null,
            SemanticBuildDiffOptions? options = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(baselineSnapshot);
            ArgumentNullException.ThrowIfNull(targetSnapshot);
            ct.ThrowIfCancellationRequested();

            options ??= new SemanticBuildDiffOptions();
            var comparison = SnapshotBuildComparator.Compare(baselineSnapshot, targetSnapshot, ct);

            var assetDiffs = new List<AssetPairSemanticDiff>();
            int semanticallyModified = 0;
            int repackagedIdentical = 0;
            int relocated = 0;
            int repacked = 0;
            int compressionOnly = 0;
            int metadataOnly = 0;
            int unchanged = 0;

            var modifiedByFiles = new List<SnapshotAssetDiffEntry>();
            for (int i = 0; i < comparison.AssetDiffs.Count; i++)
            {
                var entry = comparison.AssetDiffs[i];
                switch (entry.ChangeKind)
                {
                    case SnapshotAssetChangeKind.Repackaged:
                        repackagedIdentical++;
                        string repackSummary;
                        switch (entry.SemanticChangeKind)
                        {
                            case SnapshotSemanticChangeKind.CompressionOnly:
                                compressionOnly++;
                                repackSummary = string.IsNullOrWhiteSpace(entry.Reason)
                                    ? "Compression changed only (no semantic modification)."
                                    : $"{entry.Reason} (no semantic modification).";
                                break;
                            case SnapshotSemanticChangeKind.Relocated:
                                relocated++;
                                repackSummary = string.IsNullOrWhiteSpace(entry.Reason)
                                    ? "Relocated across repacked container (no semantic modification)."
                                    : $"{entry.Reason} (no semantic modification).";
                                break;
                            case SnapshotSemanticChangeKind.MetadataOnly:
                                metadataOnly++;
                                repackSummary = string.IsNullOrWhiteSpace(entry.Reason)
                                    ? "Metadata changed only (no semantic modification)."
                                    : $"{entry.Reason} (no semantic modification).";
                                break;
                            default:
                                repacked++;
                                repackSummary = "Repackaged with identical content hash (no semantic modification).";
                                break;
                        }
                        assetDiffs.Add(CreateUnmodifiedPairSummary(entry, repackSummary));
                        break;

                    case SnapshotAssetChangeKind.Relocated:
                        repackagedIdentical++;
                        relocated++;
                        assetDiffs.Add(CreateUnmodifiedPairSummary(
                            entry,
                            string.IsNullOrWhiteSpace(entry.Reason)
                                ? "Relocated with identical payload (no semantic modification)."
                                : $"{entry.Reason} (no semantic modification)."));
                        break;

                    case SnapshotAssetChangeKind.CompressionOnly:
                        repackagedIdentical++;
                        compressionOnly++;
                        assetDiffs.Add(CreateUnmodifiedPairSummary(
                            entry,
                            string.IsNullOrWhiteSpace(entry.Reason)
                                ? "Compression changed only (no semantic modification)."
                                : $"{entry.Reason} (no semantic modification)."));
                        break;

                    case SnapshotAssetChangeKind.MetadataOnly:
                        repackagedIdentical++;
                        metadataOnly++;
                        assetDiffs.Add(CreateUnmodifiedPairSummary(
                            entry,
                            string.IsNullOrWhiteSpace(entry.Reason)
                                ? "Metadata changed only (no semantic modification)."
                                : $"{entry.Reason} (no semantic modification)."));
                        break;

                    case SnapshotAssetChangeKind.UnchangedContentVerified:
                    case SnapshotAssetChangeKind.UnchangedMetadataOnly:
                        unchanged++;
                        break;

                    case SnapshotAssetChangeKind.Moved:
                    case SnapshotAssetChangeKind.Renamed:
                        if (entry.ContentVerified)
                        {
                            repackagedIdentical++;
                            assetDiffs.Add(CreateUnmodifiedPairSummary(entry, $"{entry.ChangeKind} with identical content hash (no semantic modification)."));
                        }
                        else
                        {
                            modifiedByFiles.Add(entry);
                        }
                        break;

                    case SnapshotAssetChangeKind.Modified:
                        modifiedByFiles.Add(entry);
                        break;
                }
            }

            if (modifiedByFiles.Count > 0
                && !string.IsNullOrWhiteSpace(baselineRootDirectory)
                && !string.IsNullOrWhiteSpace(targetRootDirectory)
                && Directory.Exists(baselineRootDirectory)
                && Directory.Exists(targetRootDirectory))
            {
                var grouped = modifiedByFiles
                    .Where(static e => e.BaselineAsset != null && e.TargetAsset != null)
                    .GroupBy(static e => (e.BaselineAsset!.RelativeFilePath, e.TargetAsset!.RelativeFilePath))
                    .OrderBy(static g => g.Key.Item1, StringComparer.Ordinal)
                    .ThenBy(static g => g.Key.Item2, StringComparer.Ordinal);

                foreach (var filePairGroup in grouped)
                {
                    ct.ThrowIfCancellationRequested();
                    string baseFull = Path.Combine(baselineRootDirectory, filePairGroup.Key.Item1.Replace('/', Path.DirectorySeparatorChar));
                    string targetFull = Path.Combine(targetRootDirectory, filePairGroup.Key.Item2.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(baseFull) || !File.Exists(targetFull))
                    {
                        foreach (var e in filePairGroup)
                        {
                            semanticallyModified++;
                            assetDiffs.Add(CreateUnloadedModifiedPairSummary(e));
                        }
                        continue;
                    }

                    using var baseMgr = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false, InstanceLogger = new DummyLogger() };
                    using var targetMgr = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false, InstanceLogger = new DummyLogger() };
                    baseMgr.LoadFiles(new[] { baseFull }, ct);
                    targetMgr.LoadFiles(new[] { targetFull }, ct);

                    foreach (var entry in filePairGroup)
                    {
                        ct.ThrowIfCancellationRequested();
                        var bObj = ResolveObjectFromManager(baseMgr, entry.BaselineAsset!);
                        var tObj = ResolveObjectFromManager(targetMgr, entry.TargetAsset!);
                        if (bObj != null && tObj != null)
                        {
                            var pairDiff = CompareAssetObjects(
                                bObj,
                                tObj,
                                entry.BaselineAsset!.RelativeFilePath,
                                entry.TargetAsset!.RelativeFilePath,
                                entry.ChangeKind,
                                options,
                                ct);
                            if (pairDiff.IsSemanticallyModified)
                            {
                                semanticallyModified++;
                            }
                            else
                            {
                                unchanged++;
                            }
                            assetDiffs.Add(pairDiff);
                        }
                        else
                        {
                            semanticallyModified++;
                            assetDiffs.Add(CreateUnloadedModifiedPairSummary(entry));
                        }
                    }
                }
            }
            else
            {
                for (int i = 0; i < modifiedByFiles.Count; i++)
                {
                    semanticallyModified++;
                    assetDiffs.Add(CreateUnloadedModifiedPairSummary(modifiedByFiles[i]));
                }
            }

            ReferenceGraphDiffResult? graphDiff = null;
            if (options.IncludeReferenceGraphDiff
                && !string.IsNullOrWhiteSpace(baselineRootDirectory)
                && !string.IsNullOrWhiteSpace(targetRootDirectory)
                && Directory.Exists(baselineRootDirectory)
                && Directory.Exists(targetRootDirectory))
            {
                graphDiff = TryBuildAndDiffReferenceGraphs(baselineSnapshot, baselineRootDirectory, targetSnapshot, targetRootDirectory, ct);
            }

            assetDiffs.Sort(static (a, b) =>
            {
                int cmp = b.IsSemanticallyModified.CompareTo(a.IsSemanticallyModified);
                if (cmp != 0) return cmp;
                cmp = ((int)a.AssetType).CompareTo((int)b.AssetType);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.TargetRelativePath, b.TargetRelativePath);
                if (cmp != 0) return cmp;
                return a.TargetPathId.CompareTo(b.TargetPathId);
            });

            return new SemanticBuildDiffReport
            {
                SchemaVersion = SemanticBuildDiffReport.CurrentSchemaVersion,
                BaselineLabel = SanitizeReportLabel(string.IsNullOrWhiteSpace(baselineLabel) ? baselineSnapshot.SnapshotId : baselineLabel),
                TargetLabel = SanitizeReportLabel(string.IsNullOrWhiteSpace(targetLabel) ? targetSnapshot.SnapshotId : targetLabel),
                GeneratedUtc = options.GeneratedUtcOverride ?? DateTimeOffset.UtcNow,
                SnapshotComparison = comparison,
                ReferenceGraphDiff = graphDiff,
                AssetDiffs = assetDiffs,
                SemanticallyModifiedCount = semanticallyModified,
                RepackagedIdenticalCount = repackagedIdentical,
                RelocatedCount = relocated,
                RepackedCount = repacked,
                CompressionOnlyCount = compressionOnly,
                MetadataOnlyCount = metadataOnly,
                UnchangedCount = unchanged,
                AddedCount = comparison.AddedCount,
                RemovedCount = comparison.RemovedCount
            };
        }

        internal static ReferenceGraphDiffResult? TryBuildAndDiffReferenceGraphs(
            PortableBuildSnapshot baselineSnapshot,
            string baselineRoot,
            PortableBuildSnapshot targetSnapshot,
            string targetRoot,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var basePaths = CollectGraphInputPaths(baselineSnapshot, baselineRoot);
                var targetPaths = CollectGraphInputPaths(targetSnapshot, targetRoot);

                if (basePaths.Count == 0 && targetPaths.Count == 0)
                {
                    return null;
                }

                var baseGraph = BuildDependencyGraphIncrementally(basePaths, baselineRoot, "baseline", ct, out int baseLoaded);
                ct.ThrowIfCancellationRequested();
                var targetGraph = BuildDependencyGraphIncrementally(targetPaths, targetRoot, "target", ct, out int targetLoaded);

                if ((basePaths.Count > 0 || targetPaths.Count > 0) && baseLoaded == 0 && targetLoaded == 0)
                {
                    Logger.Warning("Reference graph diff skipped because no readable build files could be extracted from baseline or target.");
                    return null;
                }

                return DiffReferenceGraphs(baseGraph, targetGraph, includeHeuristic: false, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Reference graph diff failed: {ex.Message}");
                return null;
            }
        }

        private static List<string> CollectGraphInputPaths(PortableBuildSnapshot snapshot, string root)
        {
            var paths = new List<string>(snapshot.Files.Count);
            for (int i = 0; i < snapshot.Files.Count; i++)
            {
                var file = snapshot.Files[i];
                if (string.Equals(file.ContainerKind, "ResourceFile", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fullPath = Path.Combine(root, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                {
                    paths.Add(fullPath);
                }
            }

            return paths;
        }

        private static AssetDependencyGraph BuildDependencyGraphIncrementally(
            IReadOnlyList<string> filePaths,
            string rootDirectory,
            string sideLabel,
            CancellationToken ct,
            out int loadedFileCount)
        {
            const int batchFileFlushCount = 16;
            loadedFileCount = 0;
            var options = new DependencyGraphBuildOptions { BaseDirectory = rootDirectory };
            var graph = AssetDependencyGraph.Build(Array.Empty<SerializedFile>(), options);

            var batchManagers = new List<AssetsManager>(batchFileFlushCount);
            var batchFiles = new List<SerializedFile>(batchFileFlushCount);

            void FlushBatch()
            {
                if (batchFiles.Count == 0)
                {
                    return;
                }

                try
                {
                    graph.ApplyDelta(batchFiles);
                }
                finally
                {
                    for (int s = 0; s < batchFiles.Count; s++)
                    {
                        batchFiles[s].ClearMaterializedObjects();
                    }

                    for (int m = 0; m < batchManagers.Count; m++)
                    {
                        batchManagers[m].Dispose();
                    }

                    batchFiles.Clear();
                    batchManagers.Clear();
                }
            }

            try
            {
                for (int i = 0; i < filePaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string filePath = filePaths[i];
                    AssetsManager? fileMgr = null;
                    try
                    {
                        fileMgr = new AssetsManager
                        {
                            LazyLoading = false,
                            AutoLoadCatalogDependencies = false,
                            AutoLoadExternalDependencies = false,
                            InstanceLogger = new DummyLogger()
                        };
                        fileMgr.LoadFiles(new[] { filePath }, ct);
                        if (fileMgr.assetsFileList.Count == 0)
                        {
                            fileMgr.Dispose();
                            fileMgr = null;
                            continue;
                        }

                        batchManagers.Add(fileMgr);
                        batchFiles.AddRange(fileMgr.assetsFileList);
                        fileMgr = null;
                        loadedFileCount++;

                        if (batchManagers.Count >= batchFileFlushCount)
                        {
                            FlushBatch();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        fileMgr?.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        fileMgr?.Dispose();
                        Logger.Warning($"Skipping {sideLabel} file '{SanitizeReportLabel(filePath)}' during reference graph diff: {ex.Message}");
                    }
                }

                FlushBatch();
            }
            finally
            {
                for (int s = 0; s < batchFiles.Count; s++)
                {
                    batchFiles[s].ClearMaterializedObjects();
                }

                for (int m = 0; m < batchManagers.Count; m++)
                {
                    batchManagers[m].Dispose();
                }

                batchFiles.Clear();
                batchManagers.Clear();
            }

            return graph;
        }

        private static Object? ResolveObjectFromManager(AssetsManager manager, PortableSnapshotAssetEntry entry)
        {
            for (int i = 0; i < manager.assetsFileList.Count; i++)
            {
                var sf = manager.assetsFileList[i];
                if (!string.IsNullOrEmpty(entry.SerializedFileName)
                    && !string.Equals(sf.fileName, entry.SerializedFileName, StringComparison.OrdinalIgnoreCase)
                    && manager.assetsFileList.Count > 1)
                {
                    continue;
                }

                if (sf.TryGetObject(entry.PathId, out var loaded) && loaded != null)
                {
                    return loaded;
                }

                if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(entry.PathId, out var info))
                {
                    using var reader = sf.reader.Clone();
                    var objReader = new ObjectReader(reader, sf, info);
                    var created = AssetsManager.CreateObjectFromReader(objReader);
                    created?.DetachTemporaryReader();
                    return created;
                }
            }

            return null;
        }

        private static AssetPairSemanticDiff CreateUnmodifiedPairSummary(SnapshotAssetDiffEntry entry, string summary)
        {
            var eff = entry.TargetAsset ?? entry.BaselineAsset!;
            return new AssetPairSemanticDiff
            {
                BaselineRelativePath = entry.BaselineAsset?.RelativeFilePath ?? string.Empty,
                TargetRelativePath = entry.TargetAsset?.RelativeFilePath ?? string.Empty,
                SerializedFileName = SanitizeFileName(eff.SerializedFileName),
                BaselinePathId = entry.BaselineAsset?.PathId ?? 0,
                TargetPathId = entry.TargetAsset?.PathId ?? 0,
                AssetType = eff.Type,
                TypeName = AssetItem.GetCachedTypeString(eff.Type),
                Name = string.IsNullOrWhiteSpace(eff.Name) ? $"{eff.Type} ({eff.PathId})" : eff.Name,
                SnapshotChangeKind = entry.ChangeKind,
                SemanticChangeKind = entry.SemanticChangeKind,
                IsSemanticallyModified = false,
                Summary = summary
            };
        }

        private static AssetPairSemanticDiff CreateUnloadedModifiedPairSummary(SnapshotAssetDiffEntry entry)
        {
            var eff = entry.TargetAsset ?? entry.BaselineAsset!;
            return new AssetPairSemanticDiff
            {
                BaselineRelativePath = entry.BaselineAsset?.RelativeFilePath ?? string.Empty,
                TargetRelativePath = entry.TargetAsset?.RelativeFilePath ?? string.Empty,
                SerializedFileName = SanitizeFileName(eff.SerializedFileName),
                BaselinePathId = entry.BaselineAsset?.PathId ?? 0,
                TargetPathId = entry.TargetAsset?.PathId ?? 0,
                AssetType = eff.Type,
                TypeName = AssetItem.GetCachedTypeString(eff.Type),
                Name = string.IsNullOrWhiteSpace(eff.Name) ? $"{eff.Type} ({eff.PathId})" : eff.Name,
                SnapshotChangeKind = entry.ChangeKind,
                SemanticChangeKind = entry.SemanticChangeKind == SnapshotSemanticChangeKind.Unchanged
                    ? SnapshotSemanticChangeKind.Modified
                    : entry.SemanticChangeKind,
                IsSemanticallyModified = true,
                Summary = entry.Reason
            };
        }

        // =====================================================================
        // 6. Deterministic Exports (JSON, CSV, Markdown — Portable Paths Only)
        // =====================================================================

        public static string ToJson(SemanticBuildDiffReport report, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            return JsonSerializer.Serialize(report, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static void ExportJson(SemanticBuildDiffReport report, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            JsonSerializer.Serialize(stream, report, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static string ToCsv(SemanticBuildDiffReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(2048);
            using var writer = new StringWriter(sb, CultureInfo.InvariantCulture);
            WriteCsv(report, writer);
            return sb.ToString();
        }

        private static void WriteCsv(SemanticBuildDiffReport report, TextWriter writer)
        {
            writer.WriteLine("Category,ChangeKind,SemanticallyModified,Type,Name,BaselineFile,TargetFile,BaselinePathID,TargetPathID,Detail,SemanticChangeKind");

            for (int i = 0; i < report.AssetDiffs.Count; i++)
            {
                var a = report.AssetDiffs[i];
                WriteCsvRow11(
                    writer,
                    "Asset",
                    a.SnapshotChangeKind.ToString(),
                    a.IsSemanticallyModified ? "true" : "false",
                    a.TypeName,
                    a.Name,
                    a.BaselineRelativePath,
                    a.TargetRelativePath,
                    a.BaselinePathId.ToString(CultureInfo.InvariantCulture),
                    a.TargetPathId.ToString(CultureInfo.InvariantCulture),
                    a.Summary,
                    a.SemanticChangeKind.ToString());
            }

            if (report.ReferenceGraphDiff != null)
            {
                var deltas = report.ReferenceGraphDiff.OutgoingDeltas;
                for (int i = 0; i < deltas.Count; i++)
                {
                    var d = deltas[i];
                    WriteCsvRow11(
                        writer,
                        "ReferenceEdge",
                        d.ChangeKind.ToString(),
                        "true",
                        d.SourceType.ToString(),
                        $"{d.SourceName}.{d.RelationLabel}",
                        d.BaselineTargetKey ?? string.Empty,
                        d.TargetTargetKey ?? string.Empty,
                        string.Empty,
                        string.Empty,
                        d.Detail,
                        d.ChangeKind.ToString());
                }
            }
        }

        public static void ExportCsv(SemanticBuildDiffReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536);
            WriteCsv(report, writer);
        }

        public static string ToMarkdown(SemanticBuildDiffReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(2048);
            using var writer = new StringWriter(sb, CultureInfo.InvariantCulture);
            WriteMarkdown(report, writer);
            return sb.ToString();
        }

        private static void WriteMarkdown(SemanticBuildDiffReport report, TextWriter writer)
        {
            writer.WriteLine("# Semantic Build Diff Report");
            writer.WriteLine();
            writer.Write("- **Baseline**: `");
            writer.Write(report.BaselineLabel);
            writer.WriteLine('`');
            writer.Write("- **Target**: `");
            writer.Write(report.TargetLabel);
            writer.WriteLine('`');
            writer.Write("- **Generated (UTC)**: `");
            writer.Write(report.GeneratedUtc.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteLine('`');
            writer.WriteLine();
            writer.WriteLine("## Summary");
            writer.WriteLine();
            writer.WriteLine("| Metric | Count |");
            writer.WriteLine("| --- | ---: |");
            writer.WriteLine($"| Semantically Modified | {report.SemanticallyModifiedCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Repackaged / Identical Content | {report.RepackagedIdenticalCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Relocated | {report.RelocatedCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Repacked | {report.RepackedCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Compression Only | {report.CompressionOnlyCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Metadata Only | {report.MetadataOnlyCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Unchanged | {report.UnchangedCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Added | {report.AddedCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            writer.WriteLine($"| Removed | {report.RemovedCount.ToString("N0", CultureInfo.InvariantCulture)} |");

            if (report.ReferenceGraphDiff != null)
            {
                var g = report.ReferenceGraphDiff;
                writer.WriteLine();
                writer.WriteLine("## Reference Graph Deltas");
                writer.WriteLine();
                writer.WriteLine("| Metric | Count |");
                writer.WriteLine("| --- | ---: |");
                writer.WriteLine($"| Added Edges | {g.AddedEdgeCount.ToString("N0", CultureInfo.InvariantCulture)} |");
                writer.WriteLine($"| Removed Edges | {g.RemovedEdgeCount.ToString("N0", CultureInfo.InvariantCulture)} |");
                writer.WriteLine($"| Retargeted Edges | {g.RetargetedEdgeCount.ToString("N0", CultureInfo.InvariantCulture)} |");
            }

            if (report.AssetDiffs.Count > 0)
            {
                writer.WriteLine();
                writer.WriteLine("## Asset Semantic Deltas");
                writer.WriteLine();
                writer.WriteLine("| Change | Classification | Semantic | Type | Name | Target File | PathID | Summary |");
                writer.WriteLine("| --- | --- | --- | --- | --- | --- | ---: | --- |");
                for (int i = 0; i < report.AssetDiffs.Count; i++)
                {
                    var a = report.AssetDiffs[i];
                    writer.Write("| ");
                    writer.Write(a.SnapshotChangeKind);
                    writer.Write(" | ");
                    writer.Write(a.SemanticChangeKind);
                    writer.Write(" | ");
                    writer.Write(a.IsSemanticallyModified ? "Modified" : "Identical");
                    writer.Write(" | ");
                    writer.Write(EscapeMd(a.TypeName));
                    writer.Write(" | ");
                    writer.Write(EscapeMd(a.Name));
                    writer.Write(" | ");
                    writer.Write(EscapeMd(a.TargetRelativePath));
                    writer.Write(" | ");
                    writer.Write(a.TargetPathId.ToString(CultureInfo.InvariantCulture));
                    writer.Write(" | ");
                    writer.Write(EscapeMd(a.Summary));
                    writer.WriteLine(" |");
                }
            }
        }

        public static void ExportMarkdown(SemanticBuildDiffReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536);
            WriteMarkdown(report, writer);
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        internal static string SanitizeReportLabel(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string trimmed = value.Trim();
            if (Path.IsPathRooted(trimmed)
                || trimmed.Contains(":\\", StringComparison.Ordinal)
                || trimmed.Contains(":/", StringComparison.Ordinal)
                || trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                string cleaned = trimmed.TrimEnd('/', '\\');
                int lastSep = cleaned.AsSpan().LastIndexOfAny(PathSeparators);
                string leaf = lastSep >= 0 ? cleaned.Substring(lastSep + 1) : cleaned;
                return string.IsNullOrEmpty(leaf) ? "root" : leaf;
            }

            return trimmed.Replace('\\', '/');
        }

        private static string SanitizeFileName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string normalized = value.Trim().Replace('\\', '/');
            int lastSlash = normalized.LastIndexOf('/');
            return lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        }

        private static string FormatObjectLabel(Object obj)
        {
            string name = GetObjectDisplayName(obj);
            string sf = SanitizeFileName(obj.assetsFile?.fileName);
            return string.IsNullOrEmpty(name)
                ? $"{sf}#{obj.m_PathID}"
                : $"{sf}#{obj.m_PathID} ({name})";
        }

        private static string GetObjectDisplayName(Object obj) => obj switch
        {
            Shader s => s.DisplayName ?? string.Empty,
            NamedObject n => n.m_Name ?? string.Empty,
            GameObject g => g.m_Name ?? string.Empty,
            MonoBehaviour mb => mb.GetDisplayName(),
            _ => string.Empty
        };

        private static string DecodeUtf8BestEffort(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            return Encoding.UTF8.GetString(bytes);
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(bytes, digest);
            return Convert.ToHexStringLower(digest);
        }

        private static string FormatFloat(float v) => v.ToString("R", CultureInfo.InvariantCulture);
        private static string FormatVector2(Vector2 v) => $"({FormatFloat(v.X)}, {FormatFloat(v.Y)})";
        private static string FormatVector3(Vector3 v) => $"({FormatFloat(v.X)}, {FormatFloat(v.Y)}, {FormatFloat(v.Z)})";
        private static string FormatQuaternion(Quaternion q) => $"({FormatFloat(q.X)}, {FormatFloat(q.Y)}, {FormatFloat(q.Z)}, {FormatFloat(q.W)})";
        private static string FormatColor(Color c) => $"({FormatFloat(c.R)}, {FormatFloat(c.G)}, {FormatFloat(c.B)}, {FormatFloat(c.A)})";

        private static bool TryToInt32(object? value, out int result)
        {
            switch (value)
            {
                case int i:
                    result = i;
                    return true;
                case long l when l >= int.MinValue && l <= int.MaxValue:
                    result = (int)l;
                    return true;
                case short s:
                    result = s;
                    return true;
                case uint u when u <= int.MaxValue:
                    result = (int)u;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryToInt64(object? value, out long result)
        {
            switch (value)
            {
                case long l:
                    result = l;
                    return true;
                case int i:
                    result = i;
                    return true;
                case uint u:
                    result = u;
                    return true;
                case ulong ul when ul <= long.MaxValue:
                    result = (long)ul;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        private static void CompareMetaFloat(List<SemanticFieldDiffEntry> deltas, string name, float before, float after)
        {
            if (Math.Abs(before - after) > 1e-6f)
            {
                deltas.Add(new SemanticFieldDiffEntry(name, SemanticFieldChangeKind.Modified, FormatFloat(before), FormatFloat(after), "float"));
            }
        }

        private static void CompareMetaInt(List<SemanticFieldDiffEntry> deltas, string name, int before, int after)
        {
            if (before != after)
            {
                deltas.Add(new SemanticFieldDiffEntry(name, SemanticFieldChangeKind.Modified, before.ToString(CultureInfo.InvariantCulture), after.ToString(CultureInfo.InvariantCulture), "int"));
            }
        }

        private static void CompareMetaBool(List<SemanticFieldDiffEntry> deltas, string name, bool before, bool after)
        {
            if (before != after)
            {
                deltas.Add(new SemanticFieldDiffEntry(name, SemanticFieldChangeKind.Modified, before ? "true" : "false", after ? "true" : "false", "bool"));
            }
        }

        private static void EnsureParentDirectory(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(filePath));
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static void WriteCsvRow11(
            TextWriter writer,
            string f0, string f1, string f2, string f3, string f4,
            string f5, string f6, string f7, string f8, string f9, string f10)
        {
            WriteCsvField(writer, f0); writer.Write(',');
            WriteCsvField(writer, f1); writer.Write(',');
            WriteCsvField(writer, f2); writer.Write(',');
            WriteCsvField(writer, f3); writer.Write(',');
            WriteCsvField(writer, f4); writer.Write(',');
            WriteCsvField(writer, f5); writer.Write(',');
            WriteCsvField(writer, f6); writer.Write(',');
            WriteCsvField(writer, f7); writer.Write(',');
            WriteCsvField(writer, f8); writer.Write(',');
            WriteCsvField(writer, f9); writer.Write(',');
            WriteCsvField(writer, f10);
            writer.WriteLine();
        }

        private static void WriteCsvField(TextWriter writer, string? value)
        {
            string text = value ?? string.Empty;
            var span = text.AsSpan();
            if (span.IndexOfAny(CsvSpecialChars) < 0)
            {
                writer.Write(span);
                return;
            }

            writer.Write('"');
            int quoteIdx;
            while ((quoteIdx = span.IndexOf('"')) >= 0)
            {
                if (quoteIdx > 0)
                {
                    writer.Write(span.Slice(0, quoteIdx));
                }

                writer.Write("\"\"");
                span = span.Slice(quoteIdx + 1);
            }

            if (!span.IsEmpty)
            {
                writer.Write(span);
            }
            writer.Write('"');
        }

        private static string EscapeMd(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
        }
    }
}
