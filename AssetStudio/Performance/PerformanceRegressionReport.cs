#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Performance;

public sealed record PerformanceRegressionReport(
    int SchemaVersion,
    DateTimeOffset GeneratedUtc,
    bool IsSanitized,
    bool DetailedCollectionEnabled,
    string AppVersion,
    string RuntimeFramework,
    string OsFamily,
    string ProcessArchitecture,
    int ProcessorCount,
    PerformanceMetricSnapshot Metrics)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record PerformanceRegressionDelta(
    string Metric,
    double BaselineValue,
    double CurrentValue,
    double Delta,
    double? DeltaPercent);

public sealed record PerformanceRegressionComparison(
    int SchemaVersion,
    DateTimeOffset ComparedUtc,
    DateTimeOffset BaselineGeneratedUtc,
    DateTimeOffset CurrentGeneratedUtc,
    IReadOnlyList<PerformanceRegressionDelta> Deltas);
