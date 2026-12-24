#nullable enable
using System;
using System.Globalization;

namespace AssetStudio.Indexing;

public enum AssetReferenceDirection
{
    ReferencedBy = 0,
    References = 1
}

public enum AssetReferenceEvidenceKind : byte
{
    Unknown = 0,
    DirectPPtr = 1,
    ExternalFile = 2,
    Addressables = 3,
    TypeTree = 4,
    Heuristic = 5,
    Container = 6
}

public enum AssetReferenceResolutionStatus : byte
{
    Resolved = 0,
    Missing = 1,
    Ambiguous = 2,
    Incompatible = 3,
    Circular = 4
}

public sealed class AssetReferenceItem
{
    public string AssetUniqueId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public ClassIDType AssetType { get; init; }
    public string TypeName { get; init; } = string.Empty;
    public string Relation { get; init; } = string.Empty;
    public long PathId { get; init; }
    public string SerializedFileName { get; init; } = string.Empty;
    public AssetReferenceDirection Direction { get; init; }
    public AssetReferenceEvidenceKind EvidenceKind { get; init; } = AssetReferenceEvidenceKind.Unknown;
    public AssetReferenceResolutionStatus ResolutionStatus { get; init; } = AssetReferenceResolutionStatus.Resolved;
    public bool IsResolved { get; init; } = true;
    public float Confidence { get; init; } = 1.0f;

    public bool IsProven =>
        EvidenceKind != AssetReferenceEvidenceKind.Heuristic
        && ResolutionStatus == AssetReferenceResolutionStatus.Resolved
        && IsResolved;

    public string PathIdText => PathId != 0
        ? PathId.ToString(CultureInfo.InvariantCulture)
        : "-";

    public bool IsNavigable => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;

    public string DetailLine
    {
        get
        {
            var typeLabel = !string.IsNullOrWhiteSpace(TypeName)
                ? TypeName
                : AssetItem.GetCachedTypeString(AssetType);
            var rel = string.IsNullOrWhiteSpace(Relation) ? "Reference" : Relation;
            return $"{typeLabel} • {rel} • PathID: {PathIdText}";
        }
    }

    public bool MatchesFilter(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var needle = query.Trim();
        return (!string.IsNullOrEmpty(Name) && Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(TypeName) && TypeName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(Relation) && Relation.Contains(needle, StringComparison.OrdinalIgnoreCase))
            || PathIdText.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(SerializedFileName) && SerializedFileName.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }
}
