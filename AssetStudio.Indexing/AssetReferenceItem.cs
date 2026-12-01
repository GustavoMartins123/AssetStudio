#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Indexing;

public enum AssetReferenceDirection
{
    ReferencedBy = 0,
    References = 1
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
