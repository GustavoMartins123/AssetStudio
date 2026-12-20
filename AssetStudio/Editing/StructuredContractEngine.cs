#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AssetStudio.Editing;

public enum StructuredContractKind
{
    Primitive = 0,
    String = 1,
    PPtr = 2,
    FlatFloatComposite = 3,
    CompositeStruct = 4,
    TypedArray = 5
}

public sealed record StructuredContractRejection(
    string Code,
    string Message,
    string FieldPath);

public sealed record StructuredFieldContract(
    string Name,
    int NodeIndex,
    int NodeEnd,
    bool Align4,
    StructuredTypeContract Contract);

public sealed class StructuredTypeContract
{
    public StructuredTypeContract(
        StructuredContractKind kind,
        string typeName,
        int nodeIndex,
        int nodeEnd,
        int byteSize,
        bool align4,
        int maxDepth,
        StructuredCompositeContract? flatCompositeContract = null,
        string? pptrTargetTypeName = null,
        int pptrPathIdByteSize = 0,
        bool pptrFileIdAlign4 = false,
        bool pptrPathIdAlign4 = false,
        IReadOnlyList<StructuredFieldContract>? fields = null,
        StructuredTypeContract? elementContract = null,
        bool arrayNodeAlign4 = false)
    {
        Kind = kind;
        TypeName = typeName ?? string.Empty;
        NodeIndex = nodeIndex;
        NodeEnd = nodeEnd;
        ByteSize = byteSize;
        Align4 = align4;
        MaxDepth = maxDepth;
        FlatCompositeContract = flatCompositeContract;
        PPtrTargetTypeName = pptrTargetTypeName;
        PPtrPathIdByteSize = pptrPathIdByteSize;
        PPtrFileIdAlign4 = pptrFileIdAlign4;
        PPtrPathIdAlign4 = pptrPathIdAlign4;
        Fields = fields ?? Array.Empty<StructuredFieldContract>();
        ElementContract = elementContract;
        ArrayNodeAlign4 = arrayNodeAlign4;
    }

    public StructuredContractKind Kind { get; }
    public string TypeName { get; }
    public int NodeIndex { get; }
    public int NodeEnd { get; }
    public int ByteSize { get; }
    public bool Align4 { get; }
    public int MaxDepth { get; }
    public StructuredCompositeContract? FlatCompositeContract { get; }
    public string? PPtrTargetTypeName { get; }
    public int PPtrPathIdByteSize { get; }
    public bool PPtrFileIdAlign4 { get; }
    public bool PPtrPathIdAlign4 { get; }
    public IReadOnlyList<StructuredFieldContract> Fields { get; }
    public StructuredTypeContract? ElementContract { get; }
    public bool ArrayNodeAlign4 { get; }

    public bool IsHeterogeneousStruct
    {
        get
        {
            if (Kind != StructuredContractKind.CompositeStruct || Fields.Count == 0)
            {
                return false;
            }

            string firstType = Fields[0].Contract.TypeName;
            for (int i = 1; i < Fields.Count; i++)
            {
                if (!string.Equals(Fields[i].Contract.TypeName, firstType, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return Fields.Any(static f => f.Contract.Kind is StructuredContractKind.CompositeStruct
                or StructuredContractKind.FlatFloatComposite
                or StructuredContractKind.TypedArray
                or StructuredContractKind.PPtr
                or StructuredContractKind.String);
        }
    }
}

public sealed record TypeTreeContractSummary(
    int TotalFieldNodes,
    int EditablePrimitiveCount,
    int EditableStringCount,
    int EditablePPtrCount,
    int EditableFlatCompositeCount,
    int EditableCompositeStructCount,
    int EditableTypedArrayCount,
    int RejectedNodeCount,
    int MaxSupportedContractDepth,
    IReadOnlyList<StructuredContractRejection> Rejections);

public abstract record StructuredContractValue;
public sealed record StructuredPrimitiveValue(string TypeName, object Value) : StructuredContractValue;
public sealed record StructuredStringValue(string Text) : StructuredContractValue;
public sealed record StructuredPPtrValue(int FileId, long PathId) : StructuredContractValue;
public sealed record StructuredStructValue(IReadOnlyDictionary<string, StructuredContractValue> Fields) : StructuredContractValue;
public sealed record StructuredArrayValue(IReadOnlyList<StructuredContractValue> Elements) : StructuredContractValue;

/// <summary>
/// Fail-closed TypeTree contract builder for scalar, PPtr, flat composite, nested/heterogeneous
/// struct, and typed array editing. Rejects ambiguous, malformed, unknown, or polymorphic
/// managed-reference subtrees explicitly before any bytes are mutated.
/// </summary>
public static class StructuredTypeContractBuilder
{
    public const int MaxContractDepth = 64;

    public static bool IsPrimitiveScalarType(string? typeName) => typeName is
        "SInt8" or "UInt8" or "char" or
        "short" or "SInt16" or "UInt16" or "unsigned short" or
        "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
        "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
        "float" or "double" or "bool";

    public static bool IsScalarOrStringType(string? typeName) =>
        typeName == "string" || IsPrimitiveScalarType(typeName);

    public static bool IsPPtrType(string? typeName) =>
        !string.IsNullOrWhiteSpace(typeName)
        && typeName.StartsWith("PPtr<", StringComparison.Ordinal)
        && typeName.EndsWith('>');

    public static string? ExtractPPtrTargetTypeName(string? pptrTypeName)
    {
        if (!IsPPtrType(pptrTypeName))
        {
            return null;
        }

        string inner = pptrTypeName![5..^1].Trim();
        if (inner.StartsWith('$'))
        {
            inner = inner[1..].Trim();
        }

        return inner.Length > 0 ? inner : null;
    }

    public static bool IsManagedReferenceType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return typeName.Equals("ManagedReference", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("ManagedReferencesRegistry", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("managedRefArrayItem", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("ReferencedObject", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("ReferencedManagedType", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("ReferencedObjectData", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnsupportedContainerType(string? typeName) =>
        typeName is "TypelessData";

    public static bool IsMapContainerType(string? typeName) =>
        typeName is "map";

    public static void ValidateTypeTreeIntegrity(
        TypeTree? typeTree,
        List<AssetEditValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);

        if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count == 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "CONTRACT_MISSING_TYPETREE",
                AssetEditValidationSeverity.Error,
                "TypeTree metadata is missing or contains zero nodes."));
            return;
        }

        var nodes = typeTree.m_Nodes;
        if (nodes[0].m_Level != 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "CONTRACT_MALFORMED_HIERARCHY",
                AssetEditValidationSeverity.Error,
                $"TypeTree root node must have level 0, found level {nodes[0].m_Level}."));
            return;
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (string.IsNullOrWhiteSpace(node.m_Type) || string.IsNullOrWhiteSpace(node.m_Name))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_MISSING_METADATA",
                    AssetEditValidationSeverity.Error,
                    $"TypeTree node[{i}] is missing required m_Type or m_Name metadata."));
                return;
            }

            if (node.m_Level < 0 || (i > 0 && node.m_Level > nodes[i - 1].m_Level + 1))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_MALFORMED_HIERARCHY",
                    AssetEditValidationSeverity.Error,
                    $"TypeTree node[{i}] ('{node.m_Name}') has invalid level jump {node.m_Level}.",
                    node.m_Name));
                return;
            }

            if (i > 0 && node.m_Level == 0)
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_MALFORMED_HIERARCHY",
                    AssetEditValidationSeverity.Error,
                    $"TypeTree contains multiple root-level nodes at index {i} ('{node.m_Name}').",
                    node.m_Name));
                return;
            }
        }

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        CheckDuplicateSiblingNames(nodes, nextSibling, 0, string.Empty, issues);
    }

    private static void CheckDuplicateSiblingNames(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int containerIndex,
        string parentPath,
        List<AssetEditValidationIssue> issues)
    {
        var containerNode = nodes[containerIndex];
        if (IsManagedReferenceType(containerNode.m_Type)
            || IsUnsupportedContainerType(containerNode.m_Type)
            || containerNode.m_Type is "string" or "Array")
        {
            return;
        }

        int containerEnd = nextSibling[containerIndex];
        if (containerIndex + 1 < containerEnd && nodes[containerIndex + 1].m_Type == "Array")
        {
            int arrayEnd = nextSibling[containerIndex + 1];
            int elemIdx = containerIndex + 3;
            if (elemIdx < arrayEnd)
            {
                CheckDuplicateSiblingNames(nodes, nextSibling, elemIdx, parentPath + "[]", issues);
            }
            return;
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        for (int child = containerIndex + 1; child < containerEnd; child = nextSibling[child])
        {
            var childNode = nodes[child];
            string childPath = string.IsNullOrEmpty(parentPath)
                ? childNode.m_Name
                : $"{parentPath}.{childNode.m_Name}";

            if (!seenNames.Add(childNode.m_Name))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_DUPLICATE_SIBLING_NAME",
                    AssetEditValidationSeverity.Error,
                    $"Ambiguous TypeTree struct '{containerNode.m_Type}' declares duplicate sibling field '{childNode.m_Name}'.",
                    childPath));
                return;
            }

            if (nextSibling[child] > child + 1)
            {
                CheckDuplicateSiblingNames(nodes, nextSibling, child, childPath, issues);
                if (issues.Count > 0)
                {
                    return;
                }
            }
        }
    }

    public static bool TryBuildContract(
        IReadOnlyList<TypeTreeNode> nodes,
        IReadOnlyList<int> nextSibling,
        int nodeIndex,
        string fieldPath,
        out StructuredTypeContract? contract,
        out StructuredContractRejection? rejection,
        int depth = 0) =>
        TryBuildContractCore(nodes, nextSibling, nodeIndex, fieldPath, out contract, out rejection, depth, managedPayload: false);

    // A RID is writable only as part of a checked registry edit, never as a generic struct.
    internal static bool TryBuildContractCore(
        IReadOnlyList<TypeTreeNode> nodes,
        IReadOnlyList<int> nextSibling,
        int nodeIndex,
        string fieldPath,
        out StructuredTypeContract? contract,
        out StructuredContractRejection? rejection,
        int depth,
        bool managedPayload)
    {
        contract = null;
        rejection = null;

        if (nodes == null || nextSibling == null || nodeIndex < 0 || nodeIndex >= nodes.Count || nextSibling.Count < nodes.Count)
        {
            rejection = new StructuredContractRejection(
                "CONTRACT_MALFORMED_HIERARCHY",
                $"TypeTree node index {nodeIndex} is outside the TypeTree bounds.",
                fieldPath);
            return false;
        }

        if (depth > MaxContractDepth)
        {
            rejection = new StructuredContractRejection(
                "CONTRACT_DEPTH_EXCEEDED",
                $"TypeTree field '{fieldPath}' exceeds maximum verified contract nesting depth ({MaxContractDepth}).",
                fieldPath);
            return false;
        }

        var node = nodes[nodeIndex];
        int nodeEnd = nextSibling[nodeIndex];
        if (nodeEnd <= nodeIndex || nodeEnd > nodes.Count)
        {
            rejection = new StructuredContractRejection(
                "CONTRACT_MALFORMED_HIERARCHY",
                $"TypeTree node '{fieldPath}' has invalid subtree end index {nodeEnd}.",
                fieldPath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(node.m_Type) || string.IsNullOrWhiteSpace(node.m_Name))
        {
            rejection = new StructuredContractRejection(
                "CONTRACT_MISSING_METADATA",
                $"TypeTree node at '{fieldPath}' is missing required type or name metadata.",
                fieldPath);
            return false;
        }

        bool align4 = (node.m_MetaFlag & 0x4000) != 0;

        if (managedPayload && ManagedReferenceEditLayout.IsLink(node.m_Type))
        {
            if (nodeEnd != nodeIndex + 2 || nodes[nodeIndex + 1].m_Name != "rid"
                || nodes[nodeIndex + 1].m_Type is not ("SInt64" or "long long"))
            {
                rejection = new StructuredContractRejection(
                    "INVALID_MANAGED_LINK", $"Managed link '{fieldPath}' must contain exactly one signed 64-bit RID.", fieldPath);
                return false;
            }
        }
        else if (IsManagedReferenceType(node.m_Type))
        {
            rejection = new StructuredContractRejection(
                "MANAGED_REFERENCE_UNSUPPORTED",
                $"Direct generic editing of '{node.m_Type}' field '{fieldPath}' requires an explicit managed-reference registry contract.",
                fieldPath);
            return false;
        }

        if (IsUnsupportedContainerType(node.m_Type))
        {
            rejection = new StructuredContractRejection(
                "UNSUPPORTED_FIELD_TYPE",
                $"Direct generic editing of '{node.m_Type}' field '{fieldPath}' is not supported.",
                fieldPath);
            return false;
        }

        // Typed Unity map/Array/pair container: accept only when Array -> (int size, pair data { first, second }) is explicit and well-formed.
        if (IsMapContainerType(node.m_Type))
        {
            if (nodeIndex + 1 >= nodeEnd || nodes[nodeIndex + 1].m_Type != "Array")
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MALFORMED_MAP",
                    $"Map container '{fieldPath}' is missing its explicit Array/pair layout.",
                    fieldPath);
                return false;
            }
        }

        if (IsPPtrType(node.m_Type))
        {
            if (!TryInspectPPtrContract(nodes, nextSibling, nodeIndex, out int pathIdByteSize, out bool fileIdAlign, out bool pathIdAlign, out string pptrError))
            {
                rejection = new StructuredContractRejection(
                    "UNSUPPORTED_PPTR_LAYOUT",
                    $"PPtr field '{fieldPath}' has an unsupported TypeTree layout: {pptrError}",
                    fieldPath);
                return false;
            }

            contract = new StructuredTypeContract(
                kind: StructuredContractKind.PPtr,
                typeName: node.m_Type,
                nodeIndex: nodeIndex,
                nodeEnd: nodeEnd,
                byteSize: node.m_ByteSize,
                align4: align4,
                maxDepth: 1,
                pptrTargetTypeName: ExtractPPtrTargetTypeName(node.m_Type),
                pptrPathIdByteSize: pathIdByteSize,
                pptrFileIdAlign4: fileIdAlign,
                pptrPathIdAlign4: pathIdAlign);
            return true;
        }

        if (node.m_Type == "string")
        {
            contract = new StructuredTypeContract(
                kind: StructuredContractKind.String,
                typeName: node.m_Type,
                nodeIndex: nodeIndex,
                nodeEnd: nodeEnd,
                byteSize: node.m_ByteSize,
                align4: true,
                maxDepth: 1);
            return true;
        }

        if (IsPrimitiveScalarType(node.m_Type))
        {
            if (nodeEnd != nodeIndex + 1)
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MALFORMED_HIERARCHY",
                    $"Primitive scalar field '{fieldPath}' ({node.m_Type}) unexpectedly declares child TypeTree nodes.",
                    fieldPath);
                return false;
            }

            contract = new StructuredTypeContract(
                kind: StructuredContractKind.Primitive,
                typeName: node.m_Type,
                nodeIndex: nodeIndex,
                nodeEnd: nodeEnd,
                byteSize: node.m_ByteSize,
                align4: align4,
                maxDepth: 1);
            return true;
        }

        // Typed Unity vector/Array container
        if (nodeIndex + 1 < nodeEnd && nodes[nodeIndex + 1].m_Type == "Array")
        {
            int arrayNodeIdx = nodeIndex + 1;
            int arrayEnd = nextSibling[arrayNodeIdx];
            if (arrayEnd != nodeEnd)
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MALFORMED_ARRAY",
                    $"Array container '{fieldPath}' ({node.m_Type}) has unexpected sibling nodes alongside Array.",
                    fieldPath);
                return false;
            }

            int sizeIdx = arrayNodeIdx + 1;
            if (sizeIdx >= arrayEnd)
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MALFORMED_ARRAY",
                    $"Array container '{fieldPath}' is missing its size child node.",
                    fieldPath);
                return false;
            }

            var sizeNode = nodes[sizeIdx];
            int elemIdx = nextSibling[sizeIdx];
            if (sizeNode.m_Type is not ("int" or "SInt32")
                || elemIdx >= arrayEnd
                || nextSibling[elemIdx] != arrayEnd)
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MALFORMED_ARRAY",
                    $"Array container '{fieldPath}' must declare an int/SInt32 size followed by a single element node.",
                    fieldPath);
                return false;
            }

            if (IsMapContainerType(node.m_Type))
            {
                var pairNode = nodes[elemIdx];
                int pairEnd = nextSibling[elemIdx];
                int firstIdx = elemIdx + 1;
                int secondIdx = firstIdx < pairEnd ? nextSibling[firstIdx] : pairEnd;
                if (pairNode.m_Type != "pair"
                    || firstIdx >= pairEnd
                    || secondIdx >= pairEnd
                    || nextSibling[secondIdx] != pairEnd
                    || !string.Equals(nodes[firstIdx].m_Name, "first", StringComparison.Ordinal)
                    || !string.Equals(nodes[secondIdx].m_Name, "second", StringComparison.Ordinal))
                {
                    rejection = new StructuredContractRejection(
                        "CONTRACT_MALFORMED_MAP",
                        $"Map container '{fieldPath}' element must be a 'pair' containing direct 'first' and 'second' child nodes.",
                        fieldPath);
                    return false;
                }
            }

            if (!TryBuildContractCore(nodes, nextSibling, elemIdx, $"{fieldPath}[]", out var elemContract, out var elemRejection, depth + 1, managedPayload)
                || elemContract == null)
            {
                rejection = elemRejection ?? new StructuredContractRejection(
                    "CONTRACT_UNSUPPORTED_ARRAY_ELEMENT",
                    $"Array container '{fieldPath}' element type '{nodes[elemIdx].m_Type}' does not satisfy a verified contract.",
                    fieldPath);
                return false;
            }

            bool arrayNodeAlign4 = (nodes[arrayNodeIdx].m_MetaFlag & 0x4000) != 0;
            contract = new StructuredTypeContract(
                kind: StructuredContractKind.TypedArray,
                typeName: node.m_Type,
                nodeIndex: nodeIndex,
                nodeEnd: nodeEnd,
                byteSize: node.m_ByteSize,
                align4: align4,
                maxDepth: elemContract.MaxDepth + 1,
                elementContract: elemContract,
                arrayNodeAlign4: arrayNodeAlign4);
            return true;
        }

        // Reject standalone raw "Array" node without wrapper or unknown leaf types with 0 children
        if (node.m_Type == "Array" || nodeEnd == nodeIndex + 1)
        {
            rejection = new StructuredContractRejection(
                "UNSUPPORTED_UNKNOWN_TYPE",
                $"TypeTree field '{fieldPath}' has unrecognized leaf type '{node.m_Type}' without an explicit serialization contract.",
                fieldPath);
            return false;
        }

        // Check flat float composite contract first (Vector2/3/4, Quaternion, Color, Rect)
        bool isFlatFloat = StructuredCompositeValue.TryGetContract(nodes, nextSibling, nodeIndex, out var flatContract);

        var fields = new List<StructuredFieldContract>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        int maxChildDepth = 0;

        for (int child = nodeIndex + 1; child < nodeEnd; child = nextSibling[child])
        {
            var childNode = nodes[child];
            string childPath = string.IsNullOrEmpty(fieldPath)
                ? childNode.m_Name
                : $"{fieldPath}.{childNode.m_Name}";

            if (string.IsNullOrWhiteSpace(childNode.m_Name))
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_MISSING_METADATA",
                    $"Struct '{fieldPath}' ({node.m_Type}) contains a child with an empty field name.",
                    childPath);
                return false;
            }

            if (!seenNames.Add(childNode.m_Name))
            {
                rejection = new StructuredContractRejection(
                    "CONTRACT_DUPLICATE_SIBLING_NAME",
                    $"Struct '{fieldPath}' ({node.m_Type}) contains duplicate sibling field '{childNode.m_Name}'.",
                    childPath);
                return false;
            }

            if (!TryBuildContractCore(nodes, nextSibling, child, childPath, out var childContract, out var childRejection, depth + 1, managedPayload)
                || childContract == null)
            {
                rejection = childRejection ?? new StructuredContractRejection(
                    "UNSUPPORTED_COMPOSITE_LAYOUT",
                    $"Struct '{fieldPath}' ({node.m_Type}) child '{childNode.m_Name}' ({childNode.m_Type}) has no verified contract.",
                    childPath);
                return false;
            }

            if (childContract.MaxDepth > maxChildDepth)
            {
                maxChildDepth = childContract.MaxDepth;
            }

            fields.Add(new StructuredFieldContract(
                Name: childNode.m_Name,
                NodeIndex: child,
                NodeEnd: nextSibling[child],
                Align4: (childNode.m_MetaFlag & 0x4000) != 0,
                Contract: childContract));
        }

        if (fields.Count == 0)
        {
            rejection = new StructuredContractRejection(
                "UNSUPPORTED_COMPOSITE_LAYOUT",
                $"Composite field '{fieldPath}' ({node.m_Type}) has zero verified child fields.",
                fieldPath);
            return false;
        }

        contract = new StructuredTypeContract(
            kind: isFlatFloat ? StructuredContractKind.FlatFloatComposite : StructuredContractKind.CompositeStruct,
            typeName: node.m_Type,
            nodeIndex: nodeIndex,
            nodeEnd: nodeEnd,
            byteSize: node.m_ByteSize,
            align4: align4,
            maxDepth: maxChildDepth + 1,
            flatCompositeContract: isFlatFloat ? flatContract : null,
            fields: fields);
        return true;
    }

    public static TypeTreeContractSummary SummarizeTypeTreeContracts(TypeTree? typeTree)
    {
        if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count <= 1)
        {
            return new TypeTreeContractSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<StructuredContractRejection>());
        }

        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        int total = 0;
        int primitives = 0;
        int strings = 0;
        int pptrs = 0;
        int flatComposites = 0;
        int compositeStructs = 0;
        int typedArrays = 0;
        int rejected = 0;
        int maxDepth = 0;
        var rejections = new List<StructuredContractRejection>();

        for (int i = 1; i < nodes.Count; i = nextSibling[i])
        {
            total++;
            var node = nodes[i];
            if (TryBuildContract(nodes, nextSibling, i, node.m_Name, out var contract, out var rejection) && contract != null)
            {
                if (contract.MaxDepth > maxDepth)
                {
                    maxDepth = contract.MaxDepth;
                }

                switch (contract.Kind)
                {
                    case StructuredContractKind.Primitive: primitives++; break;
                    case StructuredContractKind.String: strings++; break;
                    case StructuredContractKind.PPtr: pptrs++; break;
                    case StructuredContractKind.FlatFloatComposite: flatComposites++; break;
                    case StructuredContractKind.CompositeStruct: compositeStructs++; break;
                    case StructuredContractKind.TypedArray: typedArrays++; break;
                }
            }
            else
            {
                rejected++;
                if (rejection != null)
                {
                    rejections.Add(rejection);
                }
            }
        }

        return new TypeTreeContractSummary(
            total,
            primitives,
            strings,
            pptrs,
            flatComposites,
            compositeStructs,
            typedArrays,
            rejected,
            maxDepth,
            rejections);
    }

        public static bool TryFindContractForPath(
            TypeTree? typeTree,
            string? fieldPath,
            out StructuredTypeContract? contract)
        {
            contract = null;
            if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count <= 1 || string.IsNullOrWhiteSpace(fieldPath))
            {
                return false;
            }

            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            int containerStart = 1;
            int containerEnd = nodes.Count;
            int matchedNode = -1;

            foreach (var rawSegment in fieldPath.Trim().Split('.'))
            {
                int firstBracket = rawSegment.IndexOf('[');
                string name = firstBracket >= 0 ? rawSegment[..firstBracket] : rawSegment;

                if (name.Length > 0)
                {
                    int found = -1;
                    for (int idx = containerStart; idx < containerEnd; idx = nextSibling[idx])
                    {
                        if (string.Equals(nodes[idx].m_Name, name, StringComparison.Ordinal))
                        {
                            found = idx;
                            break;
                        }
                    }
                    if (found < 0)
                    {
                        return false;
                    }
                    matchedNode = found;
                }

                if (matchedNode < 0)
                {
                    return false;
                }

                if (firstBracket >= 0)
                {
                    int cursor = firstBracket;
                    while (cursor < rawSegment.Length)
                    {
                        if (rawSegment[cursor] != '[')
                        {
                            return false;
                        }
                        int close = rawSegment.IndexOf(']', cursor + 1);
                        if (close < 0)
                        {
                            return false;
                        }

                        int mEnd = nextSibling[matchedNode];
                        if (matchedNode + 1 >= mEnd
                            || nodes[matchedNode + 1].m_Type != "Array"
                            || matchedNode + 3 >= nextSibling[matchedNode + 1])
                        {
                            return false;
                        }

                        matchedNode += 3;
                        cursor = close + 1;
                    }
                }

                containerStart = matchedNode + 1;
                containerEnd = nextSibling[matchedNode];
            }

            return matchedNode >= 1 && TryBuildContract(nodes, nextSibling, matchedNode, fieldPath.Trim(), out contract, out _);
        }

    private static bool TryInspectPPtrContract(
        IReadOnlyList<TypeTreeNode> nodes,
        IReadOnlyList<int> nextSibling,
        int nodeIndex,
        out int pathIdByteSize,
        out bool fileIdAlign4,
        out bool pathIdAlign4,
        out string error)
    {
        pathIdByteSize = 0;
        fileIdAlign4 = false;
        pathIdAlign4 = false;
        error = string.Empty;

        int nodeEnd = nextSibling[nodeIndex];
        int fileIdIndex = nodeIndex + 1;
        if (fileIdIndex >= nodeEnd)
        {
            error = "PPtr is missing its m_FileID child.";
            return false;
        }

        int pathIdIndex = nextSibling[fileIdIndex];
        if (pathIdIndex >= nodeEnd
            || nextSibling[pathIdIndex] != nodeEnd
            || !string.Equals(nodes[fileIdIndex].m_Name, "m_FileID", StringComparison.Ordinal)
            || !string.Equals(nodes[pathIdIndex].m_Name, "m_PathID", StringComparison.Ordinal)
            || nodes[fileIdIndex].m_Type is not ("int" or "SInt32")
            || nodes[pathIdIndex].m_Type is not ("int" or "SInt32" or "long long" or "SInt64"))
        {
            error = "PPtr must contain direct m_FileID and m_PathID primitive children.";
            return false;
        }

        fileIdAlign4 = (nodes[fileIdIndex].m_MetaFlag & 0x4000) != 0;
        pathIdAlign4 = (nodes[pathIdIndex].m_MetaFlag & 0x4000) != 0;
        pathIdByteSize = nodes[pathIdIndex].m_Type is "long long" or "SInt64" ? 8 : 4;
        return true;
    }
}

/// <summary>
/// Dependency-chain and PPtr reference integrity validator enforcing target existence,
/// external file table bounds, Unity class type compatibility, and cycle prevention
/// BEFORE any mutation is staged or written.
/// </summary>
public static class StructuredReferenceValidator
{
    private static readonly HashSet<string> BuiltInUnityClassNames = BuildBuiltInClassNameSet();

    private static HashSet<string> BuildBuiltInClassNameSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in Enum.GetNames(typeof(ClassIDType)))
        {
            set.Add(name);
        }

        set.Add("Object");
        set.Add("NamedObject");
        set.Add("EditorExtension");
        set.Add("Component");
        set.Add("Behaviour");
        set.Add("Renderer");
        set.Add("Texture");
        set.Add("Motion");
        set.Add("Collider");
        set.Add("Collider2D");
        set.Add("RuntimeAnimatorController");
        set.Add("ScriptableObject");
        set.Add("PhysicsMaterial");
        return set;
    }

    public static void ValidatePPtrReference(
        SerializedFile? sourceFile,
        ObjectInfo? ownerInfo,
        string fieldPath,
        string? expectedTargetTypeName,
        int fileId,
        long pathId,
        List<AssetEditValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);

        if (fileId < 0)
        {
            issues.Add(new AssetEditValidationIssue(
                "PPTR_NEGATIVE_FILE_ID",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{fieldPath}' has negative fileID ({fileId}).",
                fieldPath));
            return;
        }

        if (pathId == 0)
        {
            if (fileId > 0)
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_NULL_WITH_NONZERO_FILE_ID",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' specifies non-zero fileID={fileId} with null pathID=0; use fileID=0,pathID=0 to clear a reference.",
                    fieldPath));
            }
            return;
        }

        if (sourceFile == null)
        {
            return;
        }

        string? normalizedExpected = NormalizeExpectedTypeName(expectedTargetTypeName);

        if (fileId == 0)
        {
            if (sourceFile.ObjectInfoDic == null || !sourceFile.ObjectInfoDic.TryGetValue(pathId, out var targetInfo))
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_TARGET_NOT_FOUND",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' references local PathID {pathId}, which does not exist in '{sourceFile.fileName}'.",
                    fieldPath));
                return;
            }

            var targetClass = (ClassIDType)targetInfo.classID;
            if (!string.IsNullOrEmpty(normalizedExpected) && !IsClassCompatibleWithPPtrType(targetClass, normalizedExpected))
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_TARGET_TYPE_MISMATCH",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' expects '{normalizedExpected}', but local PathID {pathId} is '{targetClass}'.",
                    fieldPath));
                return;
            }

            ValidateLocalCircularReference(sourceFile, ownerInfo, fieldPath, pathId, issues);
            return;
        }

        var externals = sourceFile.m_Externals;
        int externalCount = externals?.Count ?? 0;
        if (externals == null || fileId > externalCount)
        {
            issues.Add(new AssetEditValidationIssue(
                "PPTR_INVALID_EXTERNAL_FILE_ID",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{fieldPath}' references external fileID={fileId}, but '{sourceFile.fileName}' only declares {externalCount} external file(s).",
                fieldPath));
            return;
        }

        var extEntry = externals[fileId - 1];
        if (extEntry == null || (string.IsNullOrWhiteSpace(extEntry.fileName) && string.IsNullOrWhiteSpace(extEntry.pathName)))
        {
            issues.Add(new AssetEditValidationIssue(
                "PPTR_INVALID_EXTERNAL_ENTRY",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{fieldPath}' references m_Externals[{fileId - 1}], which has no valid file or path name.",
                fieldPath));
            return;
        }

        if (sourceFile.assetsManager != null
            && sourceFile.assetsManager.TryFindSerializedFile(extEntry.fileName, extEntry.pathName, out var extFile)
            && extFile != null)
        {
            if (extFile.ObjectInfoDic == null || !extFile.ObjectInfoDic.TryGetValue(pathId, out var extTargetInfo))
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_TARGET_NOT_FOUND",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' references PathID {pathId} in external file '{extFile.fileName}', which does not exist.",
                    fieldPath));
                return;
            }

            var extClass = (ClassIDType)extTargetInfo.classID;
            if (!string.IsNullOrEmpty(normalizedExpected) && !IsClassCompatibleWithPPtrType(extClass, normalizedExpected))
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_TARGET_TYPE_MISMATCH",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' expects '{normalizedExpected}', but '{extFile.fileName}#{pathId}' is '{extClass}'.",
                    fieldPath));
            }
        }
        else
        {
            string extLabel = !string.IsNullOrWhiteSpace(extEntry.fileName) ? extEntry.fileName : extEntry.pathName;
            issues.Add(new AssetEditValidationIssue(
                "PPTR_EXTERNAL_TARGET_UNVERIFIED",
                AssetEditValidationSeverity.Warning,
                $"External target '{extLabel}#{pathId}' (fileID={fileId}) is declared in m_Externals but not currently loaded for deep target verification.",
                fieldPath));
        }
    }

    public static void ValidateMaterialReferences(
        Material material,
        SerializedFile sourceFile,
        MaterialEditSpec spec,
        List<AssetEditValidationIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(issues);

        sourceFile.ObjectInfoDic.TryGetValue(material.m_PathID, out var ownerInfo);

        if (spec.ShaderPPtr.HasValue)
        {
            ValidatePPtrReference(
                sourceFile,
                ownerInfo,
                "m_Shader",
                "Shader",
                spec.ShaderPPtr.Value.FileId,
                spec.ShaderPPtr.Value.PathId,
                issues);
        }

        if (spec.Textures != null)
        {
            foreach (var tex in spec.Textures)
            {
                if (tex == null || string.IsNullOrWhiteSpace(tex.PropertyName))
                {
                    continue;
                }

                if (tex.FileId.HasValue || tex.PathId.HasValue)
                {
                    int fileId = tex.FileId ?? 0;
                    long pathId = tex.PathId ?? 0;
                    ValidatePPtrReference(
                        sourceFile,
                        ownerInfo,
                        $"m_SavedProperties.m_TexEnvs.{tex.PropertyName}.m_Texture",
                        "Texture",
                        fileId,
                        pathId,
                        issues);
                }
            }
        }
    }

    public static bool IsClassCompatibleWithPPtrType(ClassIDType actualClass, string? expectedTypeName)
    {
        string? expected = NormalizeExpectedTypeName(expectedTypeName);
        if (string.IsNullOrEmpty(expected) || expected.Equals("Object", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(actualClass.ToString(), expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (expected.Equals("Transform", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Transform or ClassIDType.RectTransform;
        }

        if (expected.Equals("Texture", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Texture
                or ClassIDType.Texture2D
                or ClassIDType.Texture3D
                or ClassIDType.Texture2DArray
                or ClassIDType.Cubemap
                or ClassIDType.CubemapArray
                or ClassIDType.RenderTexture
                or ClassIDType.CustomRenderTexture
                or ClassIDType.SparseTexture
                or ClassIDType.MovieTexture;
        }

        if (expected.Equals("Renderer", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Renderer
                or ClassIDType.MeshRenderer
                or ClassIDType.SkinnedMeshRenderer
                or ClassIDType.SpriteRenderer
                or ClassIDType.ParticleSystemRenderer
                or ClassIDType.TrailRenderer
                or ClassIDType.LineRenderer
                or ClassIDType.TilemapRenderer
                or ClassIDType.BillboardRenderer
                or ClassIDType.VFXRenderer;
        }

        if (expected.Equals("RuntimeAnimatorController", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.RuntimeAnimatorController
                or ClassIDType.AnimatorController
                or ClassIDType.AnimatorOverrideController;
        }

        if (expected.Equals("Motion", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Motion
                or ClassIDType.AnimationClip
                or ClassIDType.BlendTree;
        }

        if (expected.Equals("Collider", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Collider
                or ClassIDType.BoxCollider
                or ClassIDType.SphereCollider
                or ClassIDType.CapsuleCollider
                or ClassIDType.MeshCollider
                or ClassIDType.TerrainCollider
                or ClassIDType.WheelCollider
                or ClassIDType.CharacterController;
        }

        if (expected.Equals("Collider2D", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass is ClassIDType.Collider2D
                or ClassIDType.BoxCollider2D
                or ClassIDType.CircleCollider2D
                or ClassIDType.PolygonCollider2D
                or ClassIDType.EdgeCollider2D
                or ClassIDType.CapsuleCollider2D
                or ClassIDType.CompositeCollider2D
                or ClassIDType.TilemapCollider2D;
        }

        if (expected.Equals("Behaviour", StringComparison.OrdinalIgnoreCase))
        {
            return IsBehaviourClass(actualClass);
        }

        if (expected.Equals("Component", StringComparison.OrdinalIgnoreCase))
        {
            return IsComponentClass(actualClass);
        }

        if (expected.Equals("ScriptableObject", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass == ClassIDType.MonoBehaviour;
        }

        if (expected.Equals("EditorExtension", StringComparison.OrdinalIgnoreCase)
            || expected.Equals("NamedObject", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass != ClassIDType.UnknownType;
        }

        if (expected.Equals("PhysicsMaterial", StringComparison.OrdinalIgnoreCase))
        {
            return actualClass == ClassIDType.PhysicMaterial;
        }

        // Custom user script / ScriptableObject class referenced as PPtr<$MyScript> -> serialized as MonoBehaviour
        if (!BuiltInUnityClassNames.Contains(expected))
        {
            return actualClass == ClassIDType.MonoBehaviour;
        }

        return false;
    }

    private static void ValidateLocalCircularReference(
        SerializedFile sourceFile,
        ObjectInfo? ownerInfo,
        string fieldPath,
        long newTargetPathId,
        List<AssetEditValidationIssue> issues)
    {
        if (ownerInfo == null || newTargetPathId == 0)
        {
            return;
        }

        var ownerClass = (ClassIDType)ownerInfo.classID;
        long ownerPathId = ownerInfo.m_PathID;

        // 1. Transform / RectTransform m_Father self-parenting or descendant cycle
        if (ownerClass is ClassIDType.Transform or ClassIDType.RectTransform
            && string.Equals(fieldPath, "m_Father", StringComparison.Ordinal))
        {
            if (newTargetPathId == ownerPathId)
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_CIRCULAR_DEPENDENCY",
                    AssetEditValidationSeverity.Error,
                    $"Transform PathID {ownerPathId} cannot set m_Father to itself.",
                    fieldPath));
                return;
            }

            // Walk upward from proposed new father: if we reach ownerPathId, a cycle would be created.
            var visited = new HashSet<long> { ownerPathId };
            long cursor = newTargetPathId;
            for (int hop = 0; hop < 1024 && cursor != 0; hop++)
            {
                if (!visited.Add(cursor))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "PPTR_CIRCULAR_DEPENDENCY",
                        AssetEditValidationSeverity.Error,
                        $"Setting Transform PathID {ownerPathId} m_Father to PathID {newTargetPathId} would create a circular Transform hierarchy.",
                        fieldPath));
                    return;
                }

                if (!sourceFile.TryGetObject(cursor, out var obj) || obj is not Transform tr)
                {
                    break;
                }

                if (tr.m_Father == null || tr.m_Father.IsNull || tr.m_Father.m_FileID != 0)
                {
                    break;
                }

                cursor = tr.m_Father.m_PathID;
            }
        }

        // 2. Material m_Parent self/ancestor cycle
        if (ownerClass == ClassIDType.Material
            && string.Equals(fieldPath, "m_Parent", StringComparison.Ordinal))
        {
            if (newTargetPathId == ownerPathId)
            {
                issues.Add(new AssetEditValidationIssue(
                    "PPTR_CIRCULAR_DEPENDENCY",
                    AssetEditValidationSeverity.Error,
                    $"Material PathID {ownerPathId} cannot set m_Parent to itself.",
                    fieldPath));
                return;
            }

            var visited = new HashSet<long> { ownerPathId };
            long cursor = newTargetPathId;
            for (int hop = 0; hop < 1024 && cursor != 0; hop++)
            {
                if (!visited.Add(cursor))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "PPTR_CIRCULAR_DEPENDENCY",
                        AssetEditValidationSeverity.Error,
                        $"Setting Material PathID {ownerPathId} m_Parent to PathID {newTargetPathId} would create a circular Material Variant chain.",
                        fieldPath));
                    return;
                }

                if (!sourceFile.TryGetObject(cursor, out var obj) || obj is not Material mat)
                {
                    break;
                }

                if (mat.m_Parent == null || mat.m_Parent.IsNull || mat.m_Parent.m_FileID != 0)
                {
                    break;
                }

                cursor = mat.m_Parent.m_PathID;
            }
        }

        // 3. GameObject component self-reference
        if (ownerClass == ClassIDType.GameObject
            && newTargetPathId == ownerPathId
            && fieldPath.StartsWith("m_Component", StringComparison.Ordinal))
        {
            issues.Add(new AssetEditValidationIssue(
                "PPTR_CIRCULAR_DEPENDENCY",
                AssetEditValidationSeverity.Error,
                $"GameObject PathID {ownerPathId} cannot reference itself in '{fieldPath}'.",
                fieldPath));
        }
    }

    private static string? NormalizeExpectedTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        string trimmed = typeName.Trim();
        if (StructuredTypeContractBuilder.IsPPtrType(trimmed))
        {
            return StructuredTypeContractBuilder.ExtractPPtrTargetTypeName(trimmed);
        }

        if (trimmed.StartsWith('$'))
        {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? trimmed : null;
    }

    private static bool IsBehaviourClass(ClassIDType c) => c is
        ClassIDType.Behaviour
        or ClassIDType.MonoBehaviour
        or ClassIDType.Camera
        or ClassIDType.Light
        or ClassIDType.Animator
        or ClassIDType.Animation
        or ClassIDType.AudioSource
        or ClassIDType.AudioListener
        or ClassIDType.Canvas
        or ClassIDType.VideoPlayer
        or ClassIDType.NavMeshAgent
        or ClassIDType.PlayableDirector
        or ClassIDType.ReflectionProbe
        or ClassIDType.LightProbeGroup
        or ClassIDType.Terrain
        or ClassIDType.CanvasGroup;

    private static bool IsComponentClass(ClassIDType c) =>
        IsBehaviourClass(c)
        || c is ClassIDType.Component
            or ClassIDType.Transform
            or ClassIDType.RectTransform
            or ClassIDType.MeshFilter
            or ClassIDType.Renderer
            or ClassIDType.MeshRenderer
            or ClassIDType.SkinnedMeshRenderer
            or ClassIDType.SpriteRenderer
            or ClassIDType.ParticleSystem
            or ClassIDType.ParticleSystemRenderer
            or ClassIDType.TrailRenderer
            or ClassIDType.LineRenderer
            or ClassIDType.CanvasRenderer
            or ClassIDType.Rigidbody
            or ClassIDType.Rigidbody2D
            or ClassIDType.Collider
            or ClassIDType.BoxCollider
            or ClassIDType.SphereCollider
            or ClassIDType.CapsuleCollider
            or ClassIDType.MeshCollider
            or ClassIDType.TerrainCollider
            or ClassIDType.WheelCollider
            or ClassIDType.CharacterController
            or ClassIDType.Collider2D
            or ClassIDType.BoxCollider2D
            or ClassIDType.CircleCollider2D
            or ClassIDType.PolygonCollider2D
            or ClassIDType.EdgeCollider2D
            or ClassIDType.CapsuleCollider2D
            or ClassIDType.CompositeCollider2D
            or ClassIDType.TilemapCollider2D
            or ClassIDType.LODGroup
            or ClassIDType.TilemapRenderer
            or ClassIDType.BillboardRenderer
            or ClassIDType.VFXRenderer;
}

/// <summary>
/// Deterministic formatter, strict fail-closed parser/validator, binary writer, and
/// read-back verifier for verified <see cref="StructuredTypeContract"/> values,
/// including nested and heterogeneous structs and typed arrays.
/// </summary>
public static class StructuredContractValueCodec
{
    private static readonly JsonWriterOptions CompactJsonWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = StructuredTypeContractBuilder.MaxContractDepth + 8
    };

    public static bool TryFormat(
        object? parsedValue,
        StructuredTypeContract contract,
        out string formattedText)
    {
        formattedText = string.Empty;
        if (contract == null)
        {
            return false;
        }

        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                formattedText = FormatPrimitiveText(contract.TypeName, parsedValue);
                return true;

            case StructuredContractKind.String:
                formattedText = parsedValue as string ?? Convert.ToString(parsedValue, CultureInfo.InvariantCulture) ?? string.Empty;
                return true;

            case StructuredContractKind.PPtr:
                if (parsedValue is IDictionary pptrDict && TryExtractPPtr(pptrDict, out int fileId, out long pathId))
                {
                    formattedText = string.Create(CultureInfo.InvariantCulture, $"fileID={fileId},pathID={pathId}");
                    return true;
                }
                return false;

            case StructuredContractKind.FlatFloatComposite:
                return contract.FlatCompositeContract.HasValue
                    && parsedValue is IDictionary flatDict
                    && StructuredCompositeValue.TryFormat(flatDict, contract.FlatCompositeContract.Value, out formattedText);

            case StructuredContractKind.CompositeStruct:
            case StructuredContractKind.TypedArray:
                try
                {
                    using var ms = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(ms, CompactJsonWriterOptions))
                    {
                        if (!TryWriteJsonValue(writer, parsedValue, contract))
                        {
                            return false;
                        }
                    }

                    formattedText = Encoding.UTF8.GetString(ms.ToArray());
                    return true;
                }
                catch
                {
                    return false;
                }

            default:
                return false;
        }
    }

    public static bool TryParseAndValidate(
        string? text,
        StructuredTypeContract contract,
        string fieldPath,
        SerializedFile? sourceFile,
        ObjectInfo? ownerInfo,
        List<AssetEditValidationIssue> issues,
        out StructuredContractValue? parsedValue)
    {
        parsedValue = null;
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(issues);

        int errorsBefore = CountErrors(issues);

        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                parsedValue = ParsePrimitiveFromText(text, contract, fieldPath, issues);
                return CountErrors(issues) == errorsBefore && parsedValue != null;

            case StructuredContractKind.String:
                if (text == null)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_FIELD_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"String field '{fieldPath}' value cannot be null.",
                        fieldPath));
                    return false;
                }
                parsedValue = new StructuredStringValue(text);
                return true;

            case StructuredContractKind.PPtr:
                if (!TryParsePPtrString(text, contract.PPtrPathIdByteSize, out int fileId, out long pathId, out string pptrError))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_FIELD_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"Cannot parse PPtr value for '{fieldPath}': {pptrError}",
                        fieldPath));
                    return false;
                }
                StructuredReferenceValidator.ValidatePPtrReference(
                    sourceFile,
                    ownerInfo,
                    fieldPath,
                    contract.PPtrTargetTypeName,
                    fileId,
                    pathId,
                    issues);
                if (CountErrors(issues) > errorsBefore)
                {
                    return false;
                }
                parsedValue = new StructuredPPtrValue(fileId, pathId);
                return true;

            case StructuredContractKind.FlatFloatComposite:
                {
                    string compError = "Missing flat float composite contract.";
                    if (!contract.FlatCompositeContract.HasValue
                        || !StructuredCompositeValue.TryParse(text, contract.FlatCompositeContract.Value, out float[] floats, out compError))
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "INVALID_COMPOSITE_VALUE",
                            AssetEditValidationSeverity.Error,
                            $"Cannot parse composite value for '{fieldPath}' ({contract.TypeName}): {compError}",
                            fieldPath));
                        return false;
                    }
                    var flatMap = new Dictionary<string, StructuredContractValue>(floats.Length, StringComparer.Ordinal);
                    for (int i = 0; i < contract.Fields.Count; i++)
                    {
                        flatMap[contract.Fields[i].Name] = new StructuredPrimitiveValue("float", floats[i]);
                    }
                    parsedValue = new StructuredStructValue(flatMap);
                    return true;
                }

            case StructuredContractKind.CompositeStruct:
            case StructuredContractKind.TypedArray:
                if (string.IsNullOrWhiteSpace(text))
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_COMPOSITE_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"Field '{fieldPath}' ({contract.TypeName}) requires a JSON {(contract.Kind == StructuredContractKind.TypedArray ? "array" : "object")} matching its TypeTree contract.",
                        fieldPath));
                    return false;
                }

                try
                {
                    using var doc = JsonDocument.Parse(text, StrictJsonDocumentOptions);
                    parsedValue = ParseFromJsonElement(doc.RootElement, contract, fieldPath, sourceFile, ownerInfo, issues);
                }
                catch (JsonException ex)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_COMPOSITE_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"Cannot parse JSON contract value for '{fieldPath}' ({contract.TypeName}): {ex.Message}",
                        fieldPath));
                    return false;
                }

                return CountErrors(issues) == errorsBefore && parsedValue != null;

            default:
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_COMPOSITE_LAYOUT",
                    AssetEditValidationSeverity.Error,
                    $"Unsupported structured contract kind '{contract.Kind}' at '{fieldPath}'.",
                    fieldPath));
                return false;
        }
    }

    public static void WriteBinary(
        MemoryStream outMs,
        StructuredTypeContract contract,
        StructuredContractValue value,
        string fieldPath)
    {
        WriteBinary(outMs, contract, value, fieldPath, alignmentBaseOffset: 0);
    }

    public static void WriteBinary(
        MemoryStream outMs,
        StructuredTypeContract contract,
        StructuredContractValue value,
        string fieldPath,
        long alignmentBaseOffset)
    {
        ArgumentNullException.ThrowIfNull(outMs);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(value);

        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                if (value is not StructuredPrimitiveValue prim)
                {
                    throw new InvalidDataException($"Expected primitive value for '{fieldPath}' ({contract.TypeName}).");
                }
                WritePrimitiveBinary(outMs, contract.TypeName, contract.ByteSize, prim.Value, fieldPath);
                if (contract.Align4)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                break;

            case StructuredContractKind.String:
                if (value is not StructuredStringValue strVal)
                {
                    throw new InvalidDataException($"Expected string value for '{fieldPath}'.");
                }
                byte[] utf8 = Encoding.UTF8.GetBytes(strVal.Text);
                WriteInt32LE(outMs, utf8.Length);
                if (utf8.Length > 0)
                {
                    outMs.Write(utf8);
                }
                AlignStream4(outMs, alignmentBaseOffset);
                break;

            case StructuredContractKind.PPtr:
                if (value is not StructuredPPtrValue pptr)
                {
                    throw new InvalidDataException($"Expected PPtr value for '{fieldPath}'.");
                }
                WriteInt32LE(outMs, pptr.FileId);
                if (contract.PPtrFileIdAlign4)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                if (contract.PPtrPathIdByteSize == 8)
                {
                    WriteInt64LE(outMs, pptr.PathId);
                }
                else
                {
                    WriteInt32LE(outMs, checked((int)pptr.PathId));
                }
                if (contract.PPtrPathIdAlign4 || contract.Align4)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                break;

            case StructuredContractKind.FlatFloatComposite:
            case StructuredContractKind.CompositeStruct:
                if (value is not StructuredStructValue structVal)
                {
                    throw new InvalidDataException($"Expected struct value for '{fieldPath}' ({contract.TypeName}).");
                }
                foreach (var field in contract.Fields)
                {
                    if (!structVal.Fields.TryGetValue(field.Name, out var childVal))
                    {
                        throw new InvalidDataException($"Missing required field '{field.Name}' in '{fieldPath}' ({contract.TypeName}).");
                    }
                    WriteBinary(outMs, field.Contract, childVal, $"{fieldPath}.{field.Name}", alignmentBaseOffset);
                }
                if (contract.Align4)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                break;

            case StructuredContractKind.TypedArray:
                if (value is not StructuredArrayValue arrVal || contract.ElementContract == null)
                {
                    throw new InvalidDataException($"Expected array value for '{fieldPath}' ({contract.TypeName}).");
                }
                WriteInt32LE(outMs, arrVal.Elements.Count);
                for (int idx = 0; idx < arrVal.Elements.Count; idx++)
                {
                    WriteBinary(outMs, contract.ElementContract, arrVal.Elements[idx], $"{fieldPath}[{idx}]", alignmentBaseOffset);
                }
                if (contract.Align4 || contract.ArrayNodeAlign4)
                {
                    AlignStream4(outMs, alignmentBaseOffset);
                }
                break;

            default:
                throw new NotSupportedException($"Unsupported structured contract kind '{contract.Kind}' at '{fieldPath}'.");
        }
    }

    public static bool VerifyParsedValue(
        object? actualParsed,
        StructuredTypeContract contract,
        string expectedText,
        string fieldPath,
        out string error)
    {
        error = string.Empty;
        var parseIssues = new List<AssetEditValidationIssue>();
        if (!TryParseAndValidate(expectedText, contract, fieldPath, sourceFile: null, ownerInfo: null, parseIssues, out var expectedValue)
            || expectedValue == null)
        {
            error = parseIssues.FirstOrDefault()?.Message ?? $"Expected value for '{fieldPath}' could not be parsed.";
            return false;
        }

        return VerifyValueRecursive(actualParsed, contract, expectedValue, fieldPath, out error);
    }

    private static bool VerifyValueRecursive(
        object? actual,
        StructuredTypeContract contract,
        StructuredContractValue expected,
        string path,
        out string error)
    {
        error = string.Empty;
        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                if (expected is not StructuredPrimitiveValue expPrim)
                {
                    error = $"Expected primitive value at '{path}'.";
                    return false;
                }
                if (!PrimitivesMatch(actual, contract.TypeName, expPrim.Value))
                {
                    error = $"Read-back mismatch at '{path}': actual='{actual}', expected='{expPrim.Value}'.";
                    return false;
                }
                return true;

            case StructuredContractKind.String:
                if (expected is not StructuredStringValue expStr || actual is not string actStr
                    || !string.Equals(actStr, expStr.Text, StringComparison.Ordinal))
                {
                    error = $"String read-back mismatch at '{path}': actual='{actual}', expected='{(expected as StructuredStringValue)?.Text}'.";
                    return false;
                }
                return true;

            case StructuredContractKind.PPtr:
                if (expected is not StructuredPPtrValue expPPtr
                    || actual is not IDictionary pptrDict
                    || !TryExtractPPtr(pptrDict, out int actFileId, out long actPathId)
                    || actFileId != expPPtr.FileId
                    || actPathId != expPPtr.PathId)
                {
                    error = $"PPtr read-back mismatch at '{path}'.";
                    return false;
                }
                return true;

            case StructuredContractKind.FlatFloatComposite:
            case StructuredContractKind.CompositeStruct:
                if (expected is not StructuredStructValue expStruct)
                {
                    error = $"Struct read-back type mismatch at '{path}'.";
                    return false;
                }
                if (actual is KeyValuePair<object, object> kvp
                    && contract.Fields.Count == 2
                    && string.Equals(contract.Fields[0].Name, "first", StringComparison.Ordinal)
                    && string.Equals(contract.Fields[1].Name, "second", StringComparison.Ordinal))
                {
                    return VerifyValueRecursive(kvp.Key, contract.Fields[0].Contract, expStruct.Fields["first"], $"{path}.first", out error)
                        && VerifyValueRecursive(kvp.Value, contract.Fields[1].Contract, expStruct.Fields["second"], $"{path}.second", out error);
                }
                if (actual is not IDictionary actDict)
                {
                    error = $"Struct read-back type mismatch at '{path}'.";
                    return false;
                }
                foreach (var field in contract.Fields)
                {
                    if (!actDict.Contains(field.Name))
                    {
                        error = $"Read-back struct '{path}' is missing field '{field.Name}'.";
                        return false;
                    }
                    if (!VerifyValueRecursive(actDict[field.Name], field.Contract, expStruct.Fields[field.Name], $"{path}.{field.Name}", out error))
                    {
                        return false;
                    }
                }
                return true;

            case StructuredContractKind.TypedArray:
                if (expected is not StructuredArrayValue expArr || contract.ElementContract == null || actual is not IList actList)
                {
                    error = $"Array read-back type mismatch at '{path}'.";
                    return false;
                }
                if (actList.Count != expArr.Elements.Count)
                {
                    error = $"Array length mismatch at '{path}': actual={actList.Count}, expected={expArr.Elements.Count}.";
                    return false;
                }
                for (int i = 0; i < expArr.Elements.Count; i++)
                {
                    if (!VerifyValueRecursive(actList[i], contract.ElementContract, expArr.Elements[i], $"{path}[{i}]", out error))
                    {
                        return false;
                    }
                }
                return true;

            default:
                error = $"Unsupported contract kind '{contract.Kind}' at '{path}'.";
                return false;
        }
    }

    private static bool TryWriteJsonValue(Utf8JsonWriter writer, object? value, StructuredTypeContract contract)
    {
        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                return TryWritePrimitiveJson(writer, contract.TypeName, value);

            case StructuredContractKind.String:
                writer.WriteStringValue(value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return true;

            case StructuredContractKind.PPtr:
                if (value is not IDictionary pptrDict || !TryExtractPPtr(pptrDict, out int fileId, out long pathId))
                {
                    return false;
                }
                writer.WriteStartObject();
                writer.WriteNumber("fileID", fileId);
                writer.WriteNumber("pathID", pathId);
                writer.WriteEndObject();
                return true;

            case StructuredContractKind.FlatFloatComposite:
            case StructuredContractKind.CompositeStruct:
                if (value is KeyValuePair<object, object> kvp
                    && contract.Fields.Count == 2
                    && string.Equals(contract.Fields[0].Name, "first", StringComparison.Ordinal)
                    && string.Equals(contract.Fields[1].Name, "second", StringComparison.Ordinal))
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("first");
                    if (!TryWriteJsonValue(writer, kvp.Key, contract.Fields[0].Contract))
                    {
                        return false;
                    }
                    writer.WritePropertyName("second");
                    if (!TryWriteJsonValue(writer, kvp.Value, contract.Fields[1].Contract))
                    {
                        return false;
                    }
                    writer.WriteEndObject();
                    return true;
                }
                if (value is not IDictionary dict)
                {
                    return false;
                }
                writer.WriteStartObject();
                foreach (var field in contract.Fields)
                {
                    if (!dict.Contains(field.Name))
                    {
                        return false;
                    }
                    writer.WritePropertyName(field.Name);
                    if (!TryWriteJsonValue(writer, dict[field.Name], field.Contract))
                    {
                        return false;
                    }
                }
                writer.WriteEndObject();
                return true;

            case StructuredContractKind.TypedArray:
                if (contract.ElementContract == null || value is not IEnumerable enumerable || value is string)
                {
                    return false;
                }
                writer.WriteStartArray();
                foreach (object? item in enumerable)
                {
                    if (!TryWriteJsonValue(writer, item, contract.ElementContract))
                    {
                        return false;
                    }
                }
                writer.WriteEndArray();
                return true;

            default:
                return false;
        }
    }

    private static bool TryWritePrimitiveJson(Utf8JsonWriter writer, string typeName, object? value)
    {
        if (value == null)
        {
            return false;
        }

        var inv = CultureInfo.InvariantCulture;
        switch (typeName)
        {
            case "bool":
                writer.WriteBooleanValue(Convert.ToBoolean(value, inv));
                return true;
            case "char":
                char ch = value is char c ? c : Convert.ToChar(value, inv);
                writer.WriteStringValue(ch.ToString());
                return true;
            case "SInt8":
                writer.WriteNumberValue(Convert.ToSByte(value, inv));
                return true;
            case "UInt8":
                writer.WriteNumberValue(value is bool b8 ? (byte)(b8 ? 1 : 0) : Convert.ToByte(value, inv));
                return true;
            case "short":
            case "SInt16":
                writer.WriteNumberValue(Convert.ToInt16(value, inv));
                return true;
            case "UInt16":
            case "unsigned short":
                writer.WriteNumberValue(Convert.ToUInt16(value, inv));
                return true;
            case "int":
            case "SInt32":
                writer.WriteNumberValue(Convert.ToInt32(value, inv));
                return true;
            case "UInt32":
            case "unsigned int":
            case "Type*":
                writer.WriteNumberValue(Convert.ToUInt32(value, inv));
                return true;
            case "long long":
            case "SInt64":
                writer.WriteNumberValue(Convert.ToInt64(value, inv));
                return true;
            case "UInt64":
            case "unsigned long long":
            case "FileSize":
                writer.WriteNumberValue(Convert.ToUInt64(value, inv));
                return true;
            case "float":
                float f = Convert.ToSingle(value, inv);
                if (!float.IsFinite(f))
                {
                    return false;
                }
                writer.WriteNumberValue(f);
                return true;
            case "double":
                double d = Convert.ToDouble(value, inv);
                if (!double.IsFinite(d))
                {
                    return false;
                }
                writer.WriteNumberValue(d);
                return true;
            default:
                return false;
        }
    }

    private static StructuredContractValue? ParseFromJsonElement(
        JsonElement element,
        StructuredTypeContract contract,
        string fieldPath,
        SerializedFile? sourceFile,
        ObjectInfo? ownerInfo,
        List<AssetEditValidationIssue> issues)
    {
        switch (contract.Kind)
        {
            case StructuredContractKind.Primitive:
                return ParsePrimitiveFromJson(element, contract, fieldPath, issues);

            case StructuredContractKind.String:
                if (element.ValueKind != JsonValueKind.String)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_FIELD_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"Field '{fieldPath}' expects a JSON string, found {element.ValueKind}.",
                        fieldPath));
                    return null;
                }
                string str = element.GetString() ?? string.Empty;
                return new StructuredStringValue(str);

            case StructuredContractKind.PPtr:
                return ParsePPtrFromJson(element, contract, fieldPath, sourceFile, ownerInfo, issues);

            case StructuredContractKind.FlatFloatComposite:
                if (element.ValueKind == JsonValueKind.String && contract.FlatCompositeContract.HasValue)
                {
                    if (!StructuredCompositeValue.TryParse(element.GetString(), contract.FlatCompositeContract.Value, out float[] floats, out string err))
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "INVALID_COMPOSITE_VALUE",
                            AssetEditValidationSeverity.Error,
                            $"Cannot parse composite '{fieldPath}' ({contract.TypeName}): {err}",
                            fieldPath));
                        return null;
                    }
                    var dict = new Dictionary<string, StructuredContractValue>(floats.Length, StringComparer.Ordinal);
                    for (int i = 0; i < contract.Fields.Count; i++)
                    {
                        dict[contract.Fields[i].Name] = new StructuredPrimitiveValue("float", floats[i]);
                    }
                    return new StructuredStructValue(dict);
                }
                return ParseStructFromJson(element, contract, fieldPath, sourceFile, ownerInfo, issues);

            case StructuredContractKind.CompositeStruct:
                return ParseStructFromJson(element, contract, fieldPath, sourceFile, ownerInfo, issues);

            case StructuredContractKind.TypedArray:
                if (element.ValueKind != JsonValueKind.Array || contract.ElementContract == null)
                {
                    issues.Add(new AssetEditValidationIssue(
                        "INVALID_COMPOSITE_VALUE",
                        AssetEditValidationSeverity.Error,
                        $"Field '{fieldPath}' ({contract.TypeName}) expects a JSON array, found {element.ValueKind}.",
                        fieldPath));
                    return null;
                }
                var items = new List<StructuredContractValue>();
                int idx = 0;
                foreach (var elem in element.EnumerateArray())
                {
                    var parsedElem = ParseFromJsonElement(elem, contract.ElementContract, $"{fieldPath}[{idx}]", sourceFile, ownerInfo, issues);
                    if (parsedElem != null)
                    {
                        items.Add(parsedElem);
                    }
                    idx++;
                }
                return new StructuredArrayValue(items);

            default:
                issues.Add(new AssetEditValidationIssue(
                    "UNSUPPORTED_COMPOSITE_LAYOUT",
                    AssetEditValidationSeverity.Error,
                    $"Unsupported contract kind '{contract.Kind}' at '{fieldPath}'.",
                    fieldPath));
                return null;
        }
    }

    private static StructuredStructValue? ParseStructFromJson(
        JsonElement element,
        StructuredTypeContract contract,
        string fieldPath,
        SerializedFile? sourceFile,
        ObjectInfo? ownerInfo,
        List<AssetEditValidationIssue> issues)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_COMPOSITE_VALUE",
                AssetEditValidationSeverity.Error,
                $"Composite field '{fieldPath}' ({contract.TypeName}) expects a JSON object, found {element.ValueKind}.",
                fieldPath));
            return null;
        }

        var expectedByName = contract.Fields.ToDictionary(static f => f.Name, StringComparer.Ordinal);
        var jsonProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var prop in element.EnumerateObject())
        {
            if (!jsonProps.TryAdd(prop.Name, prop.Value))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_DUPLICATE_KEY",
                    AssetEditValidationSeverity.Error,
                    $"JSON object for '{fieldPath}' ({contract.TypeName}) contains duplicate property '{prop.Name}'.",
                    $"{fieldPath}.{prop.Name}"));
                continue;
            }

            if (!expectedByName.ContainsKey(prop.Name))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_UNKNOWN_PROPERTY",
                    AssetEditValidationSeverity.Error,
                    $"Property '{prop.Name}' is not part of the verified TypeTree contract for '{fieldPath}' ({contract.TypeName}).",
                    $"{fieldPath}.{prop.Name}"));
            }
        }

        var parsedFields = new Dictionary<string, StructuredContractValue>(contract.Fields.Count, StringComparer.Ordinal);
        foreach (var field in contract.Fields)
        {
            string childPath = $"{fieldPath}.{field.Name}";
            if (!jsonProps.TryGetValue(field.Name, out var childEl))
            {
                issues.Add(new AssetEditValidationIssue(
                    "CONTRACT_MISSING_FIELD",
                    AssetEditValidationSeverity.Error,
                    $"Missing required field '{field.Name}' ({field.Contract.TypeName}) in '{fieldPath}' ({contract.TypeName}).",
                    childPath));
                continue;
            }

            var childVal = ParseFromJsonElement(childEl, field.Contract, childPath, sourceFile, ownerInfo, issues);
            if (childVal != null)
            {
                parsedFields[field.Name] = childVal;
            }
        }

        return new StructuredStructValue(parsedFields);
    }

    private static StructuredPPtrValue? ParsePPtrFromJson(
        JsonElement element,
        StructuredTypeContract contract,
        string fieldPath,
        SerializedFile? sourceFile,
        ObjectInfo? ownerInfo,
        List<AssetEditValidationIssue> issues)
    {
        int fileId;
        long pathId;
        int errorsBefore = CountErrors(issues);

        if (element.ValueKind == JsonValueKind.String)
        {
            if (!TryParsePPtrString(element.GetString(), contract.PPtrPathIdByteSize, out fileId, out pathId, out string err))
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_FIELD_VALUE",
                    AssetEditValidationSeverity.Error,
                    $"Cannot parse PPtr value for '{fieldPath}': {err}",
                    fieldPath));
                return null;
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            bool hasFileId = false;
            bool hasPathId = false;
            fileId = 0;
            pathId = 0;
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name is "fileID" or "m_FileID")
                {
                    if (hasFileId || prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out fileId))
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "INVALID_FIELD_VALUE",
                            AssetEditValidationSeverity.Error,
                            $"PPtr field '{fieldPath}' requires an integer fileID.",
                            fieldPath));
                        return null;
                    }
                    hasFileId = true;
                }
                else if (prop.Name is "pathID" or "m_PathID")
                {
                    if (hasPathId || prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt64(out pathId))
                    {
                        issues.Add(new AssetEditValidationIssue(
                            "INVALID_FIELD_VALUE",
                            AssetEditValidationSeverity.Error,
                            $"PPtr field '{fieldPath}' requires an integer pathID.",
                            fieldPath));
                        return null;
                    }
                    hasPathId = true;
                }
                else
                {
                    issues.Add(new AssetEditValidationIssue(
                        "CONTRACT_UNKNOWN_PROPERTY",
                        AssetEditValidationSeverity.Error,
                        $"PPtr field '{fieldPath}' does not allow unknown property '{prop.Name}'.",
                        fieldPath));
                    return null;
                }
            }

            if (!hasFileId || !hasPathId)
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_FIELD_VALUE",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' requires both fileID and pathID.",
                    fieldPath));
                return null;
            }

            if (contract.PPtrPathIdByteSize == 4 && (pathId < int.MinValue || pathId > int.MaxValue))
            {
                issues.Add(new AssetEditValidationIssue(
                    "INVALID_FIELD_VALUE",
                    AssetEditValidationSeverity.Error,
                    $"PPtr field '{fieldPath}' pathID {pathId} does not fit 32-bit m_PathID.",
                    fieldPath));
                return null;
            }
        }
        else
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                $"PPtr field '{fieldPath}' expects an object {{\"fileID\":0,\"pathID\":0}} or string 'fileID=0,pathID=0'.",
                fieldPath));
            return null;
        }

        StructuredReferenceValidator.ValidatePPtrReference(
            sourceFile,
            ownerInfo,
            fieldPath,
            contract.PPtrTargetTypeName,
            fileId,
            pathId,
            issues);
        if (CountErrors(issues) > errorsBefore)
        {
            return null;
        }

        return new StructuredPPtrValue(fileId, pathId);
    }

    private static StructuredPrimitiveValue? ParsePrimitiveFromJson(
        JsonElement element,
        StructuredTypeContract contract,
        string fieldPath,
        List<AssetEditValidationIssue> issues)
    {
        try
        {
            switch (contract.TypeName)
            {
                case "bool":
                    if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        return new StructuredPrimitiveValue("bool", element.GetBoolean());
                    }
                    if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int bInt) && bInt is 0 or 1)
                    {
                        return new StructuredPrimitiveValue("bool", bInt == 1);
                    }
                    throw new FormatException($"Expected JSON boolean for '{fieldPath}'.");

                case "char":
                    if (element.ValueKind != JsonValueKind.String)
                    {
                        throw new FormatException($"Expected single-character JSON string for '{fieldPath}'.");
                    }
                    string s = element.GetString() ?? string.Empty;
                    if (s.Length != 1)
                    {
                        throw new FormatException("char field requires exactly one character.");
                    }
                    if (contract.ByteSize != 2 && s[0] > byte.MaxValue)
                    {
                        throw new OverflowException("1-byte char must be in range 0..255.");
                    }
                    return new StructuredPrimitiveValue("char", s[0]);

                case "SInt8":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetSByte(out sbyte s8))
                    {
                        throw new FormatException("Expected signed 8-bit integer (-128..127).");
                    }
                    return new StructuredPrimitiveValue("SInt8", s8);

                case "UInt8":
                    if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        return new StructuredPrimitiveValue("UInt8", element.GetBoolean() ? (byte)1 : (byte)0);
                    }
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetByte(out byte u8))
                    {
                        throw new FormatException("Expected unsigned 8-bit integer (0..255) or boolean.");
                    }
                    return new StructuredPrimitiveValue("UInt8", u8);

                case "short":
                case "SInt16":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt16(out short s16))
                    {
                        throw new FormatException("Expected signed 16-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, s16);

                case "UInt16":
                case "unsigned short":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetUInt16(out ushort u16))
                    {
                        throw new FormatException("Expected unsigned 16-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, u16);

                case "int":
                case "SInt32":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int s32))
                    {
                        throw new FormatException("Expected signed 32-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, s32);

                case "UInt32":
                case "unsigned int":
                case "Type*":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetUInt32(out uint u32))
                    {
                        throw new FormatException("Expected unsigned 32-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, u32);

                case "long long":
                case "SInt64":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long s64))
                    {
                        throw new FormatException("Expected signed 64-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, s64);

                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetUInt64(out ulong u64))
                    {
                        throw new FormatException("Expected unsigned 64-bit integer.");
                    }
                    return new StructuredPrimitiveValue(contract.TypeName, u64);

                case "float":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetSingle(out float f) || !float.IsFinite(f))
                    {
                        throw new FormatException("Expected finite 32-bit float.");
                    }
                    return new StructuredPrimitiveValue("float", f);

                case "double":
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out double d) || !double.IsFinite(d))
                    {
                        throw new FormatException("Expected finite 64-bit double.");
                    }
                    return new StructuredPrimitiveValue("double", d);

                default:
                    throw new NotSupportedException($"Unsupported primitive type '{contract.TypeName}'.");
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                $"Cannot parse '{fieldPath}' ({contract.TypeName}): {ex.Message}",
                fieldPath));
            return null;
        }
    }

    private static StructuredPrimitiveValue? ParsePrimitiveFromText(
        string? text,
        StructuredTypeContract contract,
        string fieldPath,
        List<AssetEditValidationIssue> issues)
    {
        if (text == null)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                $"Field '{fieldPath}' ({contract.TypeName}) value cannot be null.",
                fieldPath));
            return null;
        }

        var inv = CultureInfo.InvariantCulture;
        try
        {
            object parsed = contract.TypeName switch
            {
                "SInt8" => sbyte.Parse(text, inv),
                "UInt8" => ParseUInt8OrBool(text, inv),
                "char" => ParseChar(text, contract.ByteSize),
                "short" or "SInt16" => short.Parse(text, inv),
                "UInt16" or "unsigned short" => ushort.Parse(text, inv),
                "int" or "SInt32" => int.Parse(text, inv),
                "UInt32" or "unsigned int" or "Type*" => uint.Parse(text, inv),
                "long long" or "SInt64" => long.Parse(text, inv),
                "UInt64" or "unsigned long long" or "FileSize" => ulong.Parse(text, inv),
                "float" => ParseFiniteFloat(text, fieldPath, inv),
                "double" => ParseFiniteDouble(text, fieldPath, inv),
                "bool" => ParseBool(text),
                _ => throw new NotSupportedException($"Unsupported primitive type '{contract.TypeName}'.")
            };
            return new StructuredPrimitiveValue(contract.TypeName, parsed);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or NotSupportedException)
        {
            issues.Add(new AssetEditValidationIssue(
                "INVALID_FIELD_VALUE",
                AssetEditValidationSeverity.Error,
                $"Cannot parse value '{text}' for field '{fieldPath}' ({contract.TypeName}): {ex.Message}",
                fieldPath));
            return null;
        }
    }

    private static void WritePrimitiveBinary(
        MemoryStream outMs,
        string typeName,
        int byteSize,
        object value,
        string fieldPath)
    {
        switch (typeName)
        {
            case "SInt8":
                outMs.WriteByte(unchecked((byte)(sbyte)value));
                break;
            case "UInt8":
                outMs.WriteByte((byte)value);
                break;
            case "char":
                char ch = (char)value;
                if (byteSize == 2)
                {
                    Span<byte> b2 = stackalloc byte[2];
                    BinaryPrimitives.WriteUInt16LittleEndian(b2, ch);
                    outMs.Write(b2);
                }
                else
                {
                    outMs.WriteByte(checked((byte)ch));
                }
                break;
            case "short":
            case "SInt16":
                {
                    Span<byte> b = stackalloc byte[2];
                    BinaryPrimitives.WriteInt16LittleEndian(b, (short)value);
                    outMs.Write(b);
                    break;
                }
            case "UInt16":
            case "unsigned short":
                {
                    Span<byte> b = stackalloc byte[2];
                    BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)value);
                    outMs.Write(b);
                    break;
                }
            case "int":
            case "SInt32":
                WriteInt32LE(outMs, (int)value);
                break;
            case "UInt32":
            case "unsigned int":
            case "Type*":
                {
                    Span<byte> b = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)value);
                    outMs.Write(b);
                    break;
                }
            case "long long":
            case "SInt64":
                WriteInt64LE(outMs, (long)value);
                break;
            case "UInt64":
            case "unsigned long long":
            case "FileSize":
                {
                    Span<byte> b = stackalloc byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(b, (ulong)value);
                    outMs.Write(b);
                    break;
                }
            case "float":
                {
                    float f = (float)value;
                    if (!float.IsFinite(f))
                    {
                        throw new InvalidDataException($"float field '{fieldPath}' requires a finite value.");
                    }
                    Span<byte> b = stackalloc byte[4];
                    BinaryPrimitives.WriteSingleLittleEndian(b, f);
                    outMs.Write(b);
                    break;
                }
            case "double":
                {
                    double d = (double)value;
                    if (!double.IsFinite(d))
                    {
                        throw new InvalidDataException($"double field '{fieldPath}' requires a finite value.");
                    }
                    Span<byte> b = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleLittleEndian(b, d);
                    outMs.Write(b);
                    break;
                }
            case "bool":
                outMs.WriteByte((bool)value ? (byte)1 : (byte)0);
                break;
            default:
                throw new NotSupportedException($"Unsupported primitive type '{typeName}' at '{fieldPath}'.");
        }
    }

    private static bool PrimitivesMatch(object? actual, string typeName, object expected)
    {
        if (actual == null)
        {
            return false;
        }

        var inv = CultureInfo.InvariantCulture;
        try
        {
            return typeName switch
            {
                "bool" => Convert.ToBoolean(actual, inv) == (bool)expected,
                "SInt8" => Convert.ToSByte(actual, inv) == (sbyte)expected,
                "UInt8" => (actual is bool ab ? (byte)(ab ? 1 : 0) : Convert.ToByte(actual, inv)) == (byte)expected,
                "char" => Convert.ToChar(actual, inv) == (char)expected,
                "short" or "SInt16" => Convert.ToInt16(actual, inv) == (short)expected,
                "UInt16" or "unsigned short" => Convert.ToUInt16(actual, inv) == (ushort)expected,
                "int" or "SInt32" => Convert.ToInt32(actual, inv) == (int)expected,
                "UInt32" or "unsigned int" or "Type*" => Convert.ToUInt32(actual, inv) == (uint)expected,
                "long long" or "SInt64" => Convert.ToInt64(actual, inv) == (long)expected,
                "UInt64" or "unsigned long long" or "FileSize" => Convert.ToUInt64(actual, inv) == (ulong)expected,
                "float" => BitConverter.SingleToInt32Bits(Convert.ToSingle(actual, inv)) == BitConverter.SingleToInt32Bits((float)expected),
                "double" => BitConverter.DoubleToInt64Bits(Convert.ToDouble(actual, inv)) == BitConverter.DoubleToInt64Bits((double)expected),
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private static string FormatPrimitiveText(string fieldType, object? value)
    {
        if (value == null)
        {
            return fieldType == "bool" ? "false" : string.Empty;
        }

        return value switch
        {
            bool b => b ? "true" : "false",
            char c => c.ToString(),
            float f => f.ToString("G9", CultureInfo.InvariantCulture),
            double d => d.ToString("G17", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static bool TryExtractPPtr(IDictionary dict, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (dict.Count != 2 || !dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
        {
            return false;
        }

        try
        {
            fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
            pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParsePPtrString(
        string? text,
        int pathIdByteSize,
        out int fileId,
        out long pathId,
        out string error)
    {
        fileId = 0;
        pathId = 0;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "expected 'fileID=<int>,pathID=<long>'.";
            return false;
        }

        string[] parts = text.Split(',', StringSplitOptions.None);
        if (parts.Length != 2
            || !TryParsePart(parts[0], "fileID", out string fileIdText)
            || !TryParsePart(parts[1], "pathID", out string pathIdText)
            || !int.TryParse(fileIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId)
            || !long.TryParse(pathIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId))
        {
            error = "expected 'fileID=<int>,pathID=<long>'.";
            return false;
        }

        if (fileId < 0)
        {
            error = "fileID must be zero or positive.";
            return false;
        }

        if (pathIdByteSize == 4 && (pathId < int.MinValue || pathId > int.MaxValue))
        {
            error = "pathID does not fit the TypeTree's 32-bit m_PathID field.";
            return false;
        }

        return true;
    }

    private static bool TryParsePart(string part, string expectedName, out string value)
    {
        value = string.Empty;
        int equals = part.IndexOf('=');
        if (equals <= 0 || equals != part.LastIndexOf('='))
        {
            return false;
        }

        string name = part[..equals].Trim();
        value = part[(equals + 1)..].Trim();
        return string.Equals(name, expectedName, StringComparison.Ordinal) && value.Length > 0;
    }

    private static byte ParseUInt8OrBool(string text, IFormatProvider inv)
    {
        string trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1;
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0;
        return byte.Parse(trimmed, inv);
    }

    private static char ParseChar(string text, int byteSize)
    {
        if (text.Length != 1)
        {
            throw new FormatException("char field requires exactly one character.");
        }
        if (byteSize != 2 && text[0] > byte.MaxValue)
        {
            throw new OverflowException("1-byte char must be in range 0..255.");
        }
        return text[0];
    }

    private static float ParseFiniteFloat(string text, string fieldPath, IFormatProvider inv)
    {
        float f = float.Parse(text, inv);
        if (!float.IsFinite(f))
        {
            throw new FormatException($"float field '{fieldPath}' requires a finite value (got '{text}').");
        }
        return f;
    }

    private static double ParseFiniteDouble(string text, string fieldPath, IFormatProvider inv)
    {
        double d = double.Parse(text, inv);
        if (!double.IsFinite(d))
        {
            throw new FormatException($"double field '{fieldPath}' requires a finite value (got '{text}').");
        }
        return d;
    }

    private static bool ParseBool(string text) => text.Trim().ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw new FormatException($"Invalid bool value '{text}'.")
    };

    private static int CountErrors(List<AssetEditValidationIssue> issues)
    {
        int count = 0;
        for (int i = 0; i < issues.Count; i++)
        {
            if (issues[i].Severity == AssetEditValidationSeverity.Error)
            {
                count++;
            }
        }
        return count;
    }

    private static void AlignStream4(MemoryStream ms, long alignmentBaseOffset = 0)
    {
        while (((ms.Position + alignmentBaseOffset) & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64LE(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        s.Write(buf);
    }
}
