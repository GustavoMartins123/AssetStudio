#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio
{
    /// <summary>
    /// Flat, path-qualified representation of a single node inside a Unity <see cref="TypeTree"/>.
    /// </summary>
    public sealed record TypeTreeFieldDescriptor(
        string Path,
        string ParentPath,
        string Name,
        string Type,
        int Level,
        int NodeIndex,
        int SiblingIndex,
        int ByteSize,
        int TypeFlags,
        int Version,
        int MetaFlag,
        ulong RefTypeHash)
    {
        public const int AlignBytesFlag = 0x4000;

        public bool IsAligned => (MetaFlag & AlignBytesFlag) != 0;
    }

    [Flags]
    public enum TypeTreeFieldChangeKind
    {
        None = 0,
        TypeChanged = 1 << 0,
        ByteSizeChanged = 1 << 1,
        AlignmentChanged = 1 << 2,
        MetaFlagChanged = 1 << 3,
        TypeFlagsChanged = 1 << 4,
        VersionChanged = 1 << 5,
        RefTypeHashChanged = 1 << 6,
        Reordered = 1 << 7
    }

    public sealed record TypeTreeFieldModification(
        string Path,
        TypeTreeFieldDescriptor Before,
        TypeTreeFieldDescriptor After,
        TypeTreeFieldChangeKind Changes)
    {
        public bool TypeChanged => (Changes & TypeTreeFieldChangeKind.TypeChanged) != 0;
        public bool ByteSizeChanged => (Changes & TypeTreeFieldChangeKind.ByteSizeChanged) != 0;
        public bool AlignmentChanged => (Changes & TypeTreeFieldChangeKind.AlignmentChanged) != 0;
        public bool MetaFlagChanged => (Changes & TypeTreeFieldChangeKind.MetaFlagChanged) != 0;
        public bool TypeFlagsChanged => (Changes & TypeTreeFieldChangeKind.TypeFlagsChanged) != 0;
        public bool VersionChanged => (Changes & TypeTreeFieldChangeKind.VersionChanged) != 0;
        public bool RefTypeHashChanged => (Changes & TypeTreeFieldChangeKind.RefTypeHashChanged) != 0;
        public bool Reordered => (Changes & TypeTreeFieldChangeKind.Reordered) != 0;
    }

    public sealed record TypeTreeFieldReorder(
        string Path,
        string ParentPath,
        int BeforeSiblingIndex,
        int AfterSiblingIndex,
        int BeforeCommonIndex,
        int AfterCommonIndex,
        int BeforeNodeIndex,
        int AfterNodeIndex);

    public sealed record SerializedTypeIdentity(
        int ClassId,
        string ClassName,
        string? ScriptHashHex,
        string? RootTypeName);

    public sealed class TypeTreeDiffReport
    {
        public string? LeftLabel { get; init; }
        public string? RightLabel { get; init; }
        public int? ClassId { get; init; }
        public ClassIDType? ClassType { get; init; }
        public string? RootTypeName { get; init; }
        public string? ScriptHashHex { get; init; }
        public int LeftFieldCount { get; init; }
        public int RightFieldCount { get; init; }
        public IReadOnlyList<TypeTreeFieldDescriptor> AddedFields { get; init; } = Array.Empty<TypeTreeFieldDescriptor>();
        public IReadOnlyList<TypeTreeFieldDescriptor> RemovedFields { get; init; } = Array.Empty<TypeTreeFieldDescriptor>();
        public IReadOnlyList<TypeTreeFieldReorder> ReorderedFields { get; init; } = Array.Empty<TypeTreeFieldReorder>();
        public IReadOnlyList<TypeTreeFieldModification> ModifiedFields { get; init; } = Array.Empty<TypeTreeFieldModification>();

        public bool HasDifferences =>
            AddedFields.Count > 0
            || RemovedFields.Count > 0
            || ReorderedFields.Count > 0
            || ModifiedFields.Count > 0;

        [JsonIgnore]
        public IReadOnlyList<TypeTreeFieldModification> TypeChangedFields =>
            ModifiedFields.Where(static m => m.TypeChanged).ToArray();

        [JsonIgnore]
        public IReadOnlyList<TypeTreeFieldModification> ByteSizeChangedFields =>
            ModifiedFields.Where(static m => m.ByteSizeChanged).ToArray();

        [JsonIgnore]
        public IReadOnlyList<TypeTreeFieldModification> AlignmentOrMetaFlagChangedFields =>
            ModifiedFields.Where(static m => m.AlignmentChanged || m.MetaFlagChanged).ToArray();

        public string ToSummaryString()
        {
            var sb = new StringBuilder();
            string headerName = !string.IsNullOrEmpty(RootTypeName)
                ? RootTypeName
                : ClassType.HasValue && ClassType.Value != ClassIDType.UnknownType
                    ? ClassType.Value.ToString()
                    : ClassId.HasValue
                        ? $"ClassID({ClassId.Value.ToString(CultureInfo.InvariantCulture)})"
                        : "TypeTree";

            sb.Append(headerName);
            if (ClassId.HasValue)
            {
                sb.Append(" [ClassID=");
                sb.Append(ClassId.Value.ToString(CultureInfo.InvariantCulture));
                sb.Append(']');
            }
            if (!string.IsNullOrEmpty(ScriptHashHex))
            {
                sb.Append(" [Script=");
                sb.Append(ScriptHashHex);
                sb.Append(']');
            }
            if (!string.IsNullOrEmpty(LeftLabel) || !string.IsNullOrEmpty(RightLabel))
            {
                sb.Append(" (");
                sb.Append(LeftLabel ?? "left");
                sb.Append(" -> ");
                sb.Append(RightLabel ?? "right");
                sb.Append(')');
            }
            sb.AppendLine();

            sb.Append("  Fields: ");
            sb.Append(LeftFieldCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(" -> ");
            sb.Append(RightFieldCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(" | +");
            sb.Append(AddedFields.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" added, -");
            sb.Append(RemovedFields.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" removed, ~");
            sb.Append(ModifiedFields.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" modified, <>");
            sb.Append(ReorderedFields.Count.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(" reordered");

            foreach (var added in AddedFields)
            {
                sb.Append("  + ");
                sb.Append(added.Path);
                sb.Append(" : ");
                sb.Append(added.Type);
                sb.Append(" (size=");
                sb.Append(added.ByteSize.ToString(CultureInfo.InvariantCulture));
                sb.Append(", meta=0x");
                sb.Append(added.MetaFlag.ToString("X", CultureInfo.InvariantCulture));
                sb.AppendLine(")");
            }

            foreach (var removed in RemovedFields)
            {
                sb.Append("  - ");
                sb.Append(removed.Path);
                sb.Append(" : ");
                sb.Append(removed.Type);
                sb.Append(" (size=");
                sb.Append(removed.ByteSize.ToString(CultureInfo.InvariantCulture));
                sb.Append(", meta=0x");
                sb.Append(removed.MetaFlag.ToString("X", CultureInfo.InvariantCulture));
                sb.AppendLine(")");
            }

            foreach (var reordered in ReorderedFields)
            {
                sb.Append("  <> ");
                sb.Append(reordered.Path);
                sb.Append(" (sibling ");
                sb.Append(reordered.BeforeSiblingIndex.ToString(CultureInfo.InvariantCulture));
                sb.Append(" -> ");
                sb.Append(reordered.AfterSiblingIndex.ToString(CultureInfo.InvariantCulture));
                sb.Append(", common ");
                sb.Append(reordered.BeforeCommonIndex.ToString(CultureInfo.InvariantCulture));
                sb.Append(" -> ");
                sb.Append(reordered.AfterCommonIndex.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine(")");
            }

            foreach (var mod in ModifiedFields)
            {
                sb.Append("  ~ ");
                sb.Append(mod.Path);
                sb.Append(" [");
                sb.Append(mod.Changes);
                sb.Append("]:");
                if (mod.TypeChanged)
                {
                    sb.Append(" type ");
                    sb.Append(mod.Before.Type);
                    sb.Append(" -> ");
                    sb.Append(mod.After.Type);
                    sb.Append(';');
                }
                if (mod.ByteSizeChanged)
                {
                    sb.Append(" size ");
                    sb.Append(mod.Before.ByteSize.ToString(CultureInfo.InvariantCulture));
                    sb.Append(" -> ");
                    sb.Append(mod.After.ByteSize.ToString(CultureInfo.InvariantCulture));
                    sb.Append(';');
                }
                if (mod.AlignmentChanged)
                {
                    sb.Append(" align ");
                    sb.Append(mod.Before.IsAligned ? "true" : "false");
                    sb.Append(" -> ");
                    sb.Append(mod.After.IsAligned ? "true" : "false");
                    sb.Append(';');
                }
                if (mod.MetaFlagChanged)
                {
                    sb.Append(" meta 0x");
                    sb.Append(mod.Before.MetaFlag.ToString("X", CultureInfo.InvariantCulture));
                    sb.Append(" -> 0x");
                    sb.Append(mod.After.MetaFlag.ToString("X", CultureInfo.InvariantCulture));
                    sb.Append(';');
                }
                if (mod.TypeFlagsChanged)
                {
                    sb.Append(" typeFlags 0x");
                    sb.Append(mod.Before.TypeFlags.ToString("X", CultureInfo.InvariantCulture));
                    sb.Append(" -> 0x");
                    sb.Append(mod.After.TypeFlags.ToString("X", CultureInfo.InvariantCulture));
                    sb.Append(';');
                }
                if (mod.VersionChanged)
                {
                    sb.Append(" version ");
                    sb.Append(mod.Before.Version.ToString(CultureInfo.InvariantCulture));
                    sb.Append(" -> ");
                    sb.Append(mod.After.Version.ToString(CultureInfo.InvariantCulture));
                    sb.Append(';');
                }
                if (mod.RefTypeHashChanged)
                {
                    sb.Append(" refHash 0x");
                    sb.Append(mod.Before.RefTypeHash.ToString("X16", CultureInfo.InvariantCulture));
                    sb.Append(" -> 0x");
                    sb.Append(mod.After.RefTypeHash.ToString("X16", CultureInfo.InvariantCulture));
                    sb.Append(';');
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        public string ToJson(bool indented = true)
            => JsonSerializer.Serialize(this, TypeTreeSchemaDiff.GetJsonOptions(indented));
    }

    public sealed class SerializedFileSchemaDiffReport
    {
        public string LeftFileName { get; init; } = string.Empty;
        public string RightFileName { get; init; } = string.Empty;
        public string LeftUnityVersion { get; init; } = string.Empty;
        public string RightUnityVersion { get; init; } = string.Empty;
        public SerializedFileFormatVersion LeftFormatVersion { get; init; }
        public SerializedFileFormatVersion RightFormatVersion { get; init; }
        public IReadOnlyList<SerializedTypeIdentity> AddedTypes { get; init; } = Array.Empty<SerializedTypeIdentity>();
        public IReadOnlyList<SerializedTypeIdentity> RemovedTypes { get; init; } = Array.Empty<SerializedTypeIdentity>();
        public IReadOnlyList<SerializedTypeIdentity> UnchangedTypes { get; init; } = Array.Empty<SerializedTypeIdentity>();
        public IReadOnlyList<SerializedTypeIdentity> MissingTypeTreeTypes { get; init; } = Array.Empty<SerializedTypeIdentity>();
        public IReadOnlyList<TypeTreeDiffReport> TypeDiffs { get; init; } = Array.Empty<TypeTreeDiffReport>();

        public bool HasDifferences =>
            AddedTypes.Count > 0
            || RemovedTypes.Count > 0
            || TypeDiffs.Count > 0;

        public TypeTreeDiffReport? FindTypeDiff(ClassIDType classType, string? scriptHashHex = null)
            => FindTypeDiff((int)classType, scriptHashHex);

        public TypeTreeDiffReport? FindTypeDiff(int classId, string? scriptHashHex = null)
        {
            for (int i = 0; i < TypeDiffs.Count; i++)
            {
                var diff = TypeDiffs[i];
                if (diff.ClassId != classId)
                {
                    continue;
                }
                if (scriptHashHex == null || string.Equals(diff.ScriptHashHex, scriptHashHex, StringComparison.OrdinalIgnoreCase))
                {
                    return diff;
                }
            }
            return null;
        }

        public string ToSummaryString()
        {
            var sb = new StringBuilder();
            sb.Append("SerializedFile Schema Diff: ");
            sb.Append(LeftFileName);
            sb.Append(" (Unity ");
            sb.Append(LeftUnityVersion);
            sb.Append(", Format ");
            sb.Append(((uint)LeftFormatVersion).ToString(CultureInfo.InvariantCulture));
            sb.Append(") -> ");
            sb.Append(RightFileName);
            sb.Append(" (Unity ");
            sb.Append(RightUnityVersion);
            sb.Append(", Format ");
            sb.Append(((uint)RightFormatVersion).ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(")");

            sb.Append("Types: +");
            sb.Append(AddedTypes.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" added, -");
            sb.Append(RemovedTypes.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" removed, ~");
            sb.Append(TypeDiffs.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" changed, =");
            sb.Append(UnchangedTypes.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" unchanged");
            if (MissingTypeTreeTypes.Count > 0)
            {
                sb.Append(", ?");
                sb.Append(MissingTypeTreeTypes.Count.ToString(CultureInfo.InvariantCulture));
                sb.Append(" missing TypeTree");
            }
            sb.AppendLine();

            foreach (var added in AddedTypes)
            {
                sb.Append("  + Type ");
                sb.Append(FormatTypeIdentity(added));
                sb.AppendLine();
            }

            foreach (var removed in RemovedTypes)
            {
                sb.Append("  - Type ");
                sb.Append(FormatTypeIdentity(removed));
                sb.AppendLine();
            }

            foreach (var diff in TypeDiffs)
            {
                sb.Append(diff.ToSummaryString());
            }

            return sb.ToString();
        }

        public string ToJson(bool indented = true)
            => JsonSerializer.Serialize(this, TypeTreeSchemaDiff.GetJsonOptions(indented));

        private static string FormatTypeIdentity(SerializedTypeIdentity id)
        {
            var label = !string.IsNullOrEmpty(id.RootTypeName) ? id.RootTypeName : id.ClassName;
            return string.IsNullOrEmpty(id.ScriptHashHex)
                ? $"{label} (ClassID={id.ClassId.ToString(CultureInfo.InvariantCulture)})"
                : $"{label} (ClassID={id.ClassId.ToString(CultureInfo.InvariantCulture)}, Script={id.ScriptHashHex})";
        }
    }

    /// <summary>
    /// Compares Unity <see cref="TypeTree"/> schemas and <see cref="SerializedFile"/> type tables
    /// to surface added, removed, reordered, type-changed, byte-size-changed, and alignment/meta-flag-changed fields.
    /// </summary>
    public static class TypeTreeSchemaDiff
    {
        private static readonly JsonSerializerOptions IndentedJsonOptions = CreateJsonOptions(indented: true);
        private static readonly JsonSerializerOptions CompactJsonOptions = CreateJsonOptions(indented: false);

        internal static JsonSerializerOptions GetJsonOptions(bool indented)
            => indented ? IndentedJsonOptions : CompactJsonOptions;

        private static JsonSerializerOptions CreateJsonOptions(bool indented)
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = indented,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            options.Converters.Add(new JsonStringEnumConverter());
            return options;
        }

        /// <summary>
        /// Flattens a <see cref="TypeTree"/> into deterministic dotted-path field descriptors
        /// (for example <c>Base.m_TextureSettings.m_WrapV</c>).
        /// </summary>
        public static IReadOnlyList<TypeTreeFieldDescriptor> Flatten(TypeTree? tree)
        {
            var nodes = tree?.m_Nodes;
            if (nodes == null || nodes.Count == 0)
            {
                return Array.Empty<TypeTreeFieldDescriptor>();
            }

            var result = new List<TypeTreeFieldDescriptor>(nodes.Count);
            var ancestors = new List<(int Level, string Segment)>();
            var childCountByParent = new Dictionary<string, int>(StringComparer.Ordinal);
            var nameOccurrencesByParent = new Dictionary<(string ParentPath, string RawSegment), int>();

            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                int level = Math.Max(0, node.m_Level);

                while (ancestors.Count > 0 && ancestors[^1].Level >= level)
                {
                    ancestors.RemoveAt(ancestors.Count - 1);
                }

                string parentPath = ancestors.Count == 0
                    ? string.Empty
                    : string.Join(".", ancestors.Select(static a => a.Segment));

                string rawSegment = !string.IsNullOrEmpty(node.m_Name)
                    ? node.m_Name
                    : (!string.IsNullOrEmpty(node.m_Type) ? $"<{node.m_Type}>" : $"<node_{i.ToString(CultureInfo.InvariantCulture)}>");

                var occurrenceKey = (parentPath, rawSegment);
                nameOccurrencesByParent.TryGetValue(occurrenceKey, out int occurrence);
                occurrence++;
                nameOccurrencesByParent[occurrenceKey] = occurrence;

                string segment = occurrence == 1
                    ? rawSegment
                    : $"{rawSegment}[#{occurrence.ToString(CultureInfo.InvariantCulture)}]";

                string fullPath = parentPath.Length == 0 ? segment : $"{parentPath}.{segment}";

                childCountByParent.TryGetValue(parentPath, out int siblingIndex);
                childCountByParent[parentPath] = siblingIndex + 1;

                result.Add(new TypeTreeFieldDescriptor(
                    Path: fullPath,
                    ParentPath: parentPath,
                    Name: node.m_Name ?? string.Empty,
                    Type: node.m_Type ?? string.Empty,
                    Level: level,
                    NodeIndex: i,
                    SiblingIndex: siblingIndex,
                    ByteSize: node.m_ByteSize,
                    TypeFlags: node.m_TypeFlags,
                    Version: node.m_Version,
                    MetaFlag: node.m_MetaFlag,
                    RefTypeHash: node.m_RefTypeHash));

                ancestors.Add((level, segment));
            }

            return result;
        }

        /// <summary>
        /// Compares two <see cref="TypeTree"/> schemas and returns a structured diff report.
        /// </summary>
        public static TypeTreeDiffReport Compare(
            TypeTree? left,
            TypeTree? right,
            string? leftLabel = null,
            string? rightLabel = null,
            int? classId = null,
            string? scriptHashHex = null)
        {
            var leftFields = Flatten(left);
            var rightFields = Flatten(right);

            var leftByPath = new Dictionary<string, TypeTreeFieldDescriptor>(leftFields.Count, StringComparer.Ordinal);
            foreach (var field in leftFields)
            {
                leftByPath.TryAdd(field.Path, field);
            }

            var rightByPath = new Dictionary<string, TypeTreeFieldDescriptor>(rightFields.Count, StringComparer.Ordinal);
            foreach (var field in rightFields)
            {
                rightByPath.TryAdd(field.Path, field);
            }

            var added = new List<TypeTreeFieldDescriptor>();
            var removed = new List<TypeTreeFieldDescriptor>();

            foreach (var field in rightFields)
            {
                if (!leftByPath.ContainsKey(field.Path))
                {
                    added.Add(field);
                }
            }

            foreach (var field in leftFields)
            {
                if (!rightByPath.ContainsKey(field.Path))
                {
                    removed.Add(field);
                }
            }

            // Detect sibling reordering among fields present in both schemas under the same parent.
            // Comparing relative indices among common siblings avoids false positives when fields are inserted or deleted.
            var commonLeftByParent = new Dictionary<string, List<TypeTreeFieldDescriptor>>(StringComparer.Ordinal);
            var commonRightByParent = new Dictionary<string, List<TypeTreeFieldDescriptor>>(StringComparer.Ordinal);

            foreach (var field in leftFields)
            {
                if (rightByPath.ContainsKey(field.Path))
                {
                    if (!commonLeftByParent.TryGetValue(field.ParentPath, out var list))
                    {
                        list = new List<TypeTreeFieldDescriptor>();
                        commonLeftByParent[field.ParentPath] = list;
                    }
                    list.Add(field);
                }
            }

            foreach (var field in rightFields)
            {
                if (leftByPath.ContainsKey(field.Path))
                {
                    if (!commonRightByParent.TryGetValue(field.ParentPath, out var list))
                    {
                        list = new List<TypeTreeFieldDescriptor>();
                        commonRightByParent[field.ParentPath] = list;
                    }
                    list.Add(field);
                }
            }

            var reordered = new List<TypeTreeFieldReorder>();
            var reorderedPaths = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kvp in commonLeftByParent)
            {
                if (!commonRightByParent.TryGetValue(kvp.Key, out var rightSiblings) || kvp.Value.Count != rightSiblings.Count)
                {
                    continue;
                }

                var rightIndexByPath = new Dictionary<string, int>(rightSiblings.Count, StringComparer.Ordinal);
                for (int r = 0; r < rightSiblings.Count; r++)
                {
                    rightIndexByPath[rightSiblings[r].Path] = r;
                }

                for (int l = 0; l < kvp.Value.Count; l++)
                {
                    var before = kvp.Value[l];
                    if (rightIndexByPath.TryGetValue(before.Path, out int afterCommonIndex) && afterCommonIndex != l)
                    {
                        var after = rightSiblings[afterCommonIndex];
                        reorderedPaths.Add(before.Path);
                        reordered.Add(new TypeTreeFieldReorder(
                            Path: before.Path,
                            ParentPath: before.ParentPath,
                            BeforeSiblingIndex: before.SiblingIndex,
                            AfterSiblingIndex: after.SiblingIndex,
                            BeforeCommonIndex: l,
                            AfterCommonIndex: afterCommonIndex,
                            BeforeNodeIndex: before.NodeIndex,
                            AfterNodeIndex: after.NodeIndex));
                    }
                }
            }

            var modified = new List<TypeTreeFieldModification>();
            foreach (var before in leftFields)
            {
                if (!rightByPath.TryGetValue(before.Path, out var after))
                {
                    continue;
                }

                var changes = TypeTreeFieldChangeKind.None;
                if (!string.Equals(before.Type, after.Type, StringComparison.Ordinal))
                {
                    changes |= TypeTreeFieldChangeKind.TypeChanged;
                }
                if (before.ByteSize != after.ByteSize)
                {
                    changes |= TypeTreeFieldChangeKind.ByteSizeChanged;
                }
                if (before.IsAligned != after.IsAligned)
                {
                    changes |= TypeTreeFieldChangeKind.AlignmentChanged;
                }
                if (before.MetaFlag != after.MetaFlag)
                {
                    changes |= TypeTreeFieldChangeKind.MetaFlagChanged;
                }
                if (before.TypeFlags != after.TypeFlags)
                {
                    changes |= TypeTreeFieldChangeKind.TypeFlagsChanged;
                }
                if (before.Version != after.Version)
                {
                    changes |= TypeTreeFieldChangeKind.VersionChanged;
                }
                if (before.RefTypeHash != after.RefTypeHash)
                {
                    changes |= TypeTreeFieldChangeKind.RefTypeHashChanged;
                }
                if (reorderedPaths.Contains(before.Path))
                {
                    changes |= TypeTreeFieldChangeKind.Reordered;
                }

                if (changes != TypeTreeFieldChangeKind.None)
                {
                    modified.Add(new TypeTreeFieldModification(before.Path, before, after, changes));
                }
            }

            string? rootTypeName = rightFields.Count > 0 && !string.IsNullOrEmpty(rightFields[0].Type)
                ? rightFields[0].Type
                : leftFields.Count > 0 && !string.IsNullOrEmpty(leftFields[0].Type)
                    ? leftFields[0].Type
                    : null;

            ClassIDType? classType = classId.HasValue ? ClassIDTypeHelper.FromClassId(classId.Value) : null;

            return new TypeTreeDiffReport
            {
                LeftLabel = leftLabel,
                RightLabel = rightLabel,
                ClassId = classId,
                ClassType = classType,
                RootTypeName = rootTypeName,
                ScriptHashHex = scriptHashHex,
                LeftFieldCount = leftFields.Count,
                RightFieldCount = rightFields.Count,
                AddedFields = added,
                RemovedFields = removed,
                ReorderedFields = reordered,
                ModifiedFields = modified
            };
        }

        /// <summary>
        /// Compares all types in two <see cref="SerializedFile"/> instances, matched by <c>classID</c> and script hash.
        /// </summary>
        public static SerializedFileSchemaDiffReport Compare(SerializedFile left, SerializedFile right)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            var leftTypes = IndexSerializedTypes(left.m_Types);
            var rightTypes = IndexSerializedTypes(right.m_Types);

            var allKeys = new SortedSet<(int ClassId, string ScriptHashHex)>(
                leftTypes.Keys.Concat(rightTypes.Keys),
                TypeKeyComparer.Instance);

            var addedTypes = new List<SerializedTypeIdentity>();
            var removedTypes = new List<SerializedTypeIdentity>();
            var unchangedTypes = new List<SerializedTypeIdentity>();
            var missingTypeTreeTypes = new List<SerializedTypeIdentity>();
            var typeDiffs = new List<TypeTreeDiffReport>();

            string leftLabel = string.IsNullOrEmpty(left.unityVersion) ? left.fileName : left.unityVersion;
            string rightLabel = string.IsNullOrEmpty(right.unityVersion) ? right.fileName : right.unityVersion;

            foreach (var key in allKeys)
            {
                bool inLeft = leftTypes.TryGetValue(key, out var leftType);
                bool inRight = rightTypes.TryGetValue(key, out var rightType);

                if (!inLeft && inRight)
                {
                    addedTypes.Add(DescribeType(key, rightType!));
                    continue;
                }

                if (inLeft && !inRight)
                {
                    removedTypes.Add(DescribeType(key, leftType!));
                    continue;
                }

                var leftTree = leftType!.m_Type;
                var rightTree = rightType!.m_Type;
                bool leftHasNodes = leftTree?.m_Nodes is { Count: > 0 };
                bool rightHasNodes = rightTree?.m_Nodes is { Count: > 0 };

                if (!leftHasNodes && !rightHasNodes)
                {
                    missingTypeTreeTypes.Add(DescribeType(key, rightType));
                    continue;
                }

                if (!leftHasNodes || !rightHasNodes)
                {
                    missingTypeTreeTypes.Add(DescribeType(key, rightHasNodes ? rightType : leftType));
                }

                var diff = Compare(
                    leftTree,
                    rightTree,
                    leftLabel: leftLabel,
                    rightLabel: rightLabel,
                    classId: key.ClassId,
                    scriptHashHex: string.IsNullOrEmpty(key.ScriptHashHex) ? null : key.ScriptHashHex);

                if (diff.HasDifferences)
                {
                    typeDiffs.Add(diff);
                }
                else
                {
                    unchangedTypes.Add(DescribeType(key, rightType));
                }
            }

            return new SerializedFileSchemaDiffReport
            {
                LeftFileName = left.fileName ?? string.Empty,
                RightFileName = right.fileName ?? string.Empty,
                LeftUnityVersion = left.unityVersion ?? string.Empty,
                RightUnityVersion = right.unityVersion ?? string.Empty,
                LeftFormatVersion = left.header?.m_Version ?? 0,
                RightFormatVersion = right.header?.m_Version ?? 0,
                AddedTypes = addedTypes,
                RemovedTypes = removedTypes,
                UnchangedTypes = unchangedTypes,
                MissingTypeTreeTypes = missingTypeTreeTypes,
                TypeDiffs = typeDiffs
            };
        }

        private static Dictionary<(int ClassId, string ScriptHashHex), SerializedType> IndexSerializedTypes(
            List<SerializedType>? types)
        {
            var map = new Dictionary<(int ClassId, string ScriptHashHex), SerializedType>();
            if (types == null)
            {
                return map;
            }

            for (int i = 0; i < types.Count; i++)
            {
                var type = types[i];
                var key = (type.classID, FormatHashHex(type.m_ScriptID));
                if (!map.TryGetValue(key, out var existing))
                {
                    map[key] = type;
                    continue;
                }

                int existingCount = existing.m_Type?.m_Nodes?.Count ?? 0;
                int candidateCount = type.m_Type?.m_Nodes?.Count ?? 0;
                if (candidateCount > existingCount)
                {
                    map[key] = type;
                }
            }

            return map;
        }

        private static SerializedTypeIdentity DescribeType(
            (int ClassId, string ScriptHashHex) key,
            SerializedType type)
        {
            var classType = ClassIDTypeHelper.FromClassId(key.ClassId);
            string className = classType != ClassIDType.UnknownType
                ? classType.ToString()
                : $"ClassID_{key.ClassId.ToString(CultureInfo.InvariantCulture)}";

            string? rootTypeName = type.m_Type?.m_Nodes is { Count: > 0 } nodes && !string.IsNullOrEmpty(nodes[0].m_Type)
                ? nodes[0].m_Type
                : null;

            return new SerializedTypeIdentity(
                ClassId: key.ClassId,
                ClassName: className,
                ScriptHashHex: string.IsNullOrEmpty(key.ScriptHashHex) ? null : key.ScriptHashHex,
                RootTypeName: rootTypeName);
        }

        private static string FormatHashHex(byte[]? hash)
        {
            if (hash == null || hash.Length == 0)
            {
                return string.Empty;
            }

            bool anyNonZero = false;
            for (int i = 0; i < hash.Length; i++)
            {
                if (hash[i] != 0)
                {
                    anyNonZero = true;
                    break;
                }
            }

            return anyNonZero ? Convert.ToHexStringLower(hash) : string.Empty;
        }

        private sealed class TypeKeyComparer : IComparer<(int ClassId, string ScriptHashHex)>
        {
            public static readonly TypeKeyComparer Instance = new();

            public int Compare((int ClassId, string ScriptHashHex) x, (int ClassId, string ScriptHashHex) y)
            {
                int cmp = x.ClassId.CompareTo(y.ClassId);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(x.ScriptHashHex, y.ScriptHashHex);
            }
        }
    }
}
