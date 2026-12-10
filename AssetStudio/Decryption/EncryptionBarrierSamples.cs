using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    public static class EncryptionBarrierSamples
    {
        public static StringComparer PlatformPathComparer =>
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        public static List<StreamEncryptionBarrier> Select(
            IEnumerable<StreamEncryptionBarrier> barriers,
            int maxExamples,
            StringComparer pathComparer)
        {
            ArgumentNullException.ThrowIfNull(barriers);
            ArgumentNullException.ThrowIfNull(pathComparer);

            var firstOfEachKind = new Dictionary<StreamEncryptionBarrier, StreamEncryptionBarrier>(SameKind.Instance);
            var firstPaths = new PriorityQueue<StreamEncryptionBarrier, string>(
                Comparer<string>.Create((left, right) => pathComparer.Compare(right, left)));

            foreach (var barrier in barriers)
            {
                if (!firstOfEachKind.TryGetValue(barrier, out var current)
                    || pathComparer.Compare(barrier.FilePath, current.FilePath) < 0)
                {
                    firstOfEachKind[barrier] = barrier;
                }

                if (maxExamples <= 0)
                {
                    continue;
                }

                if (firstPaths.Count < maxExamples)
                {
                    firstPaths.Enqueue(barrier, barrier.FilePath);
                }
                else if (pathComparer.Compare(barrier.FilePath, firstPaths.Peek().FilePath) < 0)
                {
                    firstPaths.EnqueueDequeue(barrier, barrier.FilePath);
                }
            }

            var selected = firstOfEachKind.Values
                .OrderBy(static b => b.FilePath, pathComparer)
                .ToList();
            var selectedPaths = new HashSet<string>(selected.Select(static b => b.FilePath), pathComparer);
            var extraExamples = firstPaths.UnorderedItems
                .Select(static item => item.Element)
                .Where(b => !selectedPaths.Contains(b.FilePath))
                .OrderBy(static b => b.FilePath, pathComparer)
                .Take(Math.Max(0, maxExamples - selected.Count));
            selected.AddRange(extraExamples);
            return selected;
        }

        private sealed class SameKind : IEqualityComparer<StreamEncryptionBarrier>
        {
            public static readonly SameKind Instance = new();

            public bool Equals(StreamEncryptionBarrier x, StreamEncryptionBarrier y)
            {
                return string.Equals(x.ProviderId, y.ProviderId, StringComparison.OrdinalIgnoreCase)
                    && Path.GetExtension(x.FilePath.AsSpan()).Equals(Path.GetExtension(y.FilePath.AsSpan()), StringComparison.OrdinalIgnoreCase)
                    && SameSchemes(x.CandidateAlgorithms, y.CandidateAlgorithms);
            }

            public int GetHashCode(StreamEncryptionBarrier barrier)
            {
                var schemes = 0;
                var candidates = barrier.CandidateAlgorithms;
                if (candidates != null)
                {
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        schemes = unchecked(schemes + StringComparer.OrdinalIgnoreCase.GetHashCode(candidates[i].SchemeId));
                    }
                }

                return HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(barrier.ProviderId),
                    string.GetHashCode(Path.GetExtension(barrier.FilePath.AsSpan()), StringComparison.OrdinalIgnoreCase),
                    schemes);
            }

            private static bool SameSchemes(IReadOnlyList<DetectedCipherCandidate>? x, IReadOnlyList<DetectedCipherCandidate>? y)
            {
                var xCount = x?.Count ?? 0;
                var yCount = y?.Count ?? 0;
                if (xCount != yCount)
                {
                    return false;
                }

                for (var i = 0; i < xCount; i++)
                {
                    var scheme = x![i].SchemeId;
                    if (Occurrences(x, scheme) != Occurrences(y!, scheme))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static int Occurrences(IReadOnlyList<DetectedCipherCandidate> candidates, string scheme)
            {
                var count = 0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (string.Equals(candidates[i].SchemeId, scheme, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }
}
