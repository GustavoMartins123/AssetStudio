#nullable enable

using System;
using System.Runtime.InteropServices;

namespace AssetStudio.Indexing.Graph;

public enum CompactEvidenceKind : byte
{
    SerializedPPtr = 0,
    ExternalFileReference = 1,
    AddressablesCatalog = 2,
    TypeTreeReference = 3,
    HeuristicMatch = 4,
    ContainerBinding = 5
}

public enum CompactResolutionStatus : byte
{
    Resolved = 0,
    Missing = 1,
    Ambiguous = 2,
    Incompatible = 3,
    Circular = 4
}

[Flags]
public enum CompactEdgeFlags : byte
{
    None = 0,
    IsStructuralBackLink = 1 << 0,
    IsHierarchyFather = 1 << 1,
    IsMainSlot = 1 << 2,
    HasAmbiguousCandidates = 1 << 3,
    HasAuxData = 1 << 4
}

public readonly struct CompactEdgeFilter : IEquatable<CompactEdgeFilter>
{
    public CompactEdgeFilter(
        bool includeProven,
        bool includeHeuristic,
        bool includeAmbiguous,
        bool includeMissing,
        bool includeIncompatible,
        bool includeCircular)
    {
        IncludeProven = includeProven;
        IncludeHeuristic = includeHeuristic;
        IncludeAmbiguous = includeAmbiguous;
        IncludeMissing = includeMissing;
        IncludeIncompatible = includeIncompatible;
        IncludeCircular = includeCircular;
    }

    public bool IncludeProven { get; init; }

    public bool IncludeHeuristic { get; init; }

    public bool IncludeAmbiguous { get; init; }

    public bool IncludeMissing { get; init; }

    public bool IncludeIncompatible { get; init; }

    public bool IncludeCircular { get; init; }

    public static CompactEdgeFilter All => new(
        includeProven: true,
        includeHeuristic: true,
        includeAmbiguous: true,
        includeMissing: true,
        includeIncompatible: true,
        includeCircular: true);

    public static CompactEdgeFilter ProvenOnly => new(
        includeProven: true,
        includeHeuristic: false,
        includeAmbiguous: false,
        includeMissing: false,
        includeIncompatible: false,
        includeCircular: false);

    public static CompactEdgeFilter ProvenAndCircular => new(
        includeProven: true,
        includeHeuristic: false,
        includeAmbiguous: false,
        includeMissing: false,
        includeIncompatible: false,
        includeCircular: true);

    public static CompactEdgeFilter ResolvedIncludingHeuristic => new(
        includeProven: true,
        includeHeuristic: true,
        includeAmbiguous: false,
        includeMissing: false,
        includeIncompatible: false,
        includeCircular: false);

    public static CompactEdgeFilter BrokenOnly => new(
        includeProven: false,
        includeHeuristic: false,
        includeAmbiguous: true,
        includeMissing: true,
        includeIncompatible: true,
        includeCircular: true);

    public bool Equals(CompactEdgeFilter other) =>
        IncludeProven == other.IncludeProven &&
        IncludeHeuristic == other.IncludeHeuristic &&
        IncludeAmbiguous == other.IncludeAmbiguous &&
        IncludeMissing == other.IncludeMissing &&
        IncludeIncompatible == other.IncludeIncompatible &&
        IncludeCircular == other.IncludeCircular;

    public override bool Equals(object? obj) => obj is CompactEdgeFilter other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(
        IncludeProven,
        IncludeHeuristic,
        IncludeAmbiguous,
        IncludeMissing,
        IncludeIncompatible,
        IncludeCircular);

    public static bool operator ==(CompactEdgeFilter left, CompactEdgeFilter right) => left.Equals(right);

    public static bool operator !=(CompactEdgeFilter left, CompactEdgeFilter right) => !left.Equals(right);
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct CompactEdgeRecord : IEquatable<CompactEdgeRecord>
{
    public const ushort DefaultConfidenceBasisPoints = 10000;
    public const CompactEdgeFlags DefinedFlagsMask =
        CompactEdgeFlags.IsStructuralBackLink |
        CompactEdgeFlags.IsHierarchyFather |
        CompactEdgeFlags.IsMainSlot |
        CompactEdgeFlags.HasAmbiguousCandidates |
        CompactEdgeFlags.HasAuxData;

    public readonly int SourceNode;
    public readonly int TargetNode;
    public readonly int LabelId;
    public readonly int LabelSlotIndex;
    public readonly int AuxIndex;
    public readonly byte PackedKindAndStatus;
    public readonly byte Flags;
    public readonly ushort ConfidenceBasisPoints;

    public CompactEdgeRecord(
        int sourceNode,
        int targetNode,
        int labelId,
        CompactEvidenceKind evidenceKind,
        CompactResolutionStatus resolutionStatus,
        int labelSlotIndex = -1,
        int auxIndex = -1,
        CompactEdgeFlags flags = CompactEdgeFlags.None,
        ushort confidenceBasisPoints = DefaultConfidenceBasisPoints)
    {
        if (confidenceBasisPoints > DefaultConfidenceBasisPoints)
        {
            throw new ArgumentOutOfRangeException(
                nameof(confidenceBasisPoints),
                confidenceBasisPoints,
                $"Confidence basis points must be between 0 and {DefaultConfidenceBasisPoints}.");
        }

        SourceNode = sourceNode;
        TargetNode = targetNode;
        LabelId = labelId;
        LabelSlotIndex = labelSlotIndex;
        AuxIndex = auxIndex;
        PackedKindAndStatus = PackKindAndStatus(evidenceKind, resolutionStatus);
        Flags = (byte)flags;
        ConfidenceBasisPoints = confidenceBasisPoints;
    }

    internal CompactEdgeRecord(
        int sourceNode,
        int targetNode,
        int labelId,
        int labelSlotIndex,
        int auxIndex,
        byte packedKindAndStatus,
        byte flags,
        ushort confidenceBasisPoints)
    {
        SourceNode = sourceNode;
        TargetNode = targetNode;
        LabelId = labelId;
        LabelSlotIndex = labelSlotIndex;
        AuxIndex = auxIndex;
        PackedKindAndStatus = packedKindAndStatus;
        Flags = flags;
        ConfidenceBasisPoints = confidenceBasisPoints;
    }

    public CompactEvidenceKind EvidenceKind => (CompactEvidenceKind)(PackedKindAndStatus & 0x0F);

    public CompactResolutionStatus ResolutionStatus => (CompactResolutionStatus)((PackedKindAndStatus >> 4) & 0x0F);

    public CompactEdgeFlags EdgeFlags => (CompactEdgeFlags)Flags;

    public bool IsProven =>
        EvidenceKind != CompactEvidenceKind.HeuristicMatch &&
        ResolutionStatus == CompactResolutionStatus.Resolved;

    public bool IsHeuristic => EvidenceKind == CompactEvidenceKind.HeuristicMatch;

    public bool IsAmbiguous => ResolutionStatus == CompactResolutionStatus.Ambiguous;

    public bool IsBroken => ResolutionStatus != CompactResolutionStatus.Resolved;

    public bool IsStructuralBackLink => (EdgeFlags & CompactEdgeFlags.IsStructuralBackLink) != 0;

    public bool IsHierarchyFather => (EdgeFlags & CompactEdgeFlags.IsHierarchyFather) != 0;

    public bool IsMainSlot => (EdgeFlags & CompactEdgeFlags.IsMainSlot) != 0;

    public bool HasAmbiguousCandidates => (EdgeFlags & CompactEdgeFlags.HasAmbiguousCandidates) != 0;

    public bool HasAuxData => (EdgeFlags & CompactEdgeFlags.HasAuxData) != 0;

    public static byte PackKindAndStatus(
        CompactEvidenceKind evidenceKind,
        CompactResolutionStatus resolutionStatus)
    {
        byte kind = (byte)evidenceKind;
        byte status = (byte)resolutionStatus;
        if (kind > (byte)CompactEvidenceKind.ContainerBinding)
        {
            throw new ArgumentOutOfRangeException(nameof(evidenceKind), evidenceKind, "Evidence kind is not a defined value.");
        }

        if (status > (byte)CompactResolutionStatus.Circular)
        {
            throw new ArgumentOutOfRangeException(nameof(resolutionStatus), resolutionStatus, "Resolution status is not a defined value.");
        }

        return (byte)(kind | (status << 4));
    }

    public bool Matches(in CompactEdgeFilter filter) => ResolutionStatus switch
    {
        CompactResolutionStatus.Resolved => IsHeuristic ? filter.IncludeHeuristic : filter.IncludeProven,
        CompactResolutionStatus.Missing => filter.IncludeMissing,
        CompactResolutionStatus.Ambiguous => filter.IncludeAmbiguous,
        CompactResolutionStatus.Incompatible => filter.IncludeIncompatible,
        CompactResolutionStatus.Circular => filter.IncludeCircular,
        _ => false
    };

    public CompactEdgeRecord WithStatus(CompactResolutionStatus status) => new(
        SourceNode,
        TargetNode,
        LabelId,
        LabelSlotIndex,
        AuxIndex,
        PackKindAndStatus(EvidenceKind, status),
        Flags,
        ConfidenceBasisPoints);

    public CompactEdgeRecord WithTargetAndStatus(int targetNode, CompactResolutionStatus status) => new(
        SourceNode,
        targetNode,
        LabelId,
        LabelSlotIndex,
        AuxIndex,
        PackKindAndStatus(EvidenceKind, status),
        Flags,
        ConfidenceBasisPoints);

    public CompactEdgeRecord WithFlags(CompactEdgeFlags flags) => new(
        SourceNode,
        TargetNode,
        LabelId,
        LabelSlotIndex,
        AuxIndex,
        PackedKindAndStatus,
        (byte)flags,
        ConfidenceBasisPoints);

    public CompactEdgeRecord WithAuxAndFlags(int auxIndex, CompactEdgeFlags flags) => new(
        SourceNode,
        TargetNode,
        LabelId,
        LabelSlotIndex,
        auxIndex,
        PackedKindAndStatus,
        (byte)flags,
        ConfidenceBasisPoints);

    public bool Equals(CompactEdgeRecord other) =>
        SourceNode == other.SourceNode &&
        TargetNode == other.TargetNode &&
        LabelId == other.LabelId &&
        LabelSlotIndex == other.LabelSlotIndex &&
        AuxIndex == other.AuxIndex &&
        PackedKindAndStatus == other.PackedKindAndStatus &&
        Flags == other.Flags &&
        ConfidenceBasisPoints == other.ConfidenceBasisPoints;

    public override bool Equals(object? obj) => obj is CompactEdgeRecord other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(
        SourceNode,
        TargetNode,
        LabelId,
        LabelSlotIndex,
        AuxIndex,
        PackedKindAndStatus,
        Flags,
        ConfidenceBasisPoints);

    public static bool operator ==(CompactEdgeRecord left, CompactEdgeRecord right) => left.Equals(right);

    public static bool operator !=(CompactEdgeRecord left, CompactEdgeRecord right) => !left.Equals(right);
}
