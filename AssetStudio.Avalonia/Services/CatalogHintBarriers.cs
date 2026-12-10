using System;
using System.Collections.Generic;
using AssetStudio.Analysis;

namespace AssetStudio.Avalonia.Services;

internal static class CatalogHintBarriers
{
    public const int MaxExamples = 10;

    public static List<StreamEncryptionBarrier> Select(IReadOnlyList<DecryptionHintEntry>? hints)
    {
        var barriers = new List<StreamEncryptionBarrier>();
        if (hints == null || hints.Count == 0)
        {
            return barriers;
        }

        var kinds = new HashSet<(string Provider, string Reason)>();
        var extraExamples = new List<DecryptionHintEntry>();
        foreach (var hint in hints)
        {
            if (hint == null || UnityHeaderProbe.IsNonStreamDiagnosticHint(hint.Provider))
            {
                continue;
            }

            if (kinds.Add((hint.Provider ?? string.Empty, hint.Reason ?? string.Empty)))
            {
                barriers.Add(ToBarrier(hint));
            }
            else if (extraExamples.Count < MaxExamples)
            {
                extraExamples.Add(hint);
            }
        }

        for (var i = 0; i < extraExamples.Count && barriers.Count < MaxExamples; i++)
        {
            barriers.Add(ToBarrier(extraExamples[i]));
        }

        return barriers;
    }

    private static StreamEncryptionBarrier ToBarrier(DecryptionHintEntry hint)
    {
        var targetPath = !string.IsNullOrWhiteSpace(hint.Bundle) ? hint.Bundle : hint.CatalogPath;
        var candidates = UnityHeaderProbe.AnalyzeEncryptionCandidates(
            ReadOnlySpan<byte>.Empty,
            totalStreamLength: 0,
            filePath: targetPath,
            providerHint: hint.Provider,
            reasonHint: hint.Reason);
        return new StreamEncryptionBarrier(
            providerId: hint.Provider,
            filePath: targetPath,
            reason: hint.Reason,
            confidence: hint.Confidence,
            headerPrefixHex: hint.MetadataSummary,
            candidateAlgorithms: candidates);
    }
}
