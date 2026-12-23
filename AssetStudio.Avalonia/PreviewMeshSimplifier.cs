using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;

internal sealed class PreviewMeshGeometry
{
    public PreviewMeshGeometry(Vector3[] vertices, int[] indices, int[] sourceVertexIndices, int[]? subMeshIndexCounts = null)
    {
        Vertices = vertices;
        Indices = indices;
        SourceVertexIndices = sourceVertexIndices;
        SubMeshIndexCounts = subMeshIndexCounts;
    }

    public Vector3[] Vertices { get; }
    public int[] Indices { get; }
    public int[] SourceVertexIndices { get; }
    public int[]? SubMeshIndexCounts { get; }
}

internal static class PreviewMeshSimplifier
{
    public const float DefaultDensityPercent = 100f;
    public const float MinDensityPercent = 1f;
    public const float MaxDensityPercent = 100f;

    private const double DensityCurvePower = 1.5;
    private const int PreferredMinimumPreviewVertices = 32;
    private const int MaximumGridAxisResolution = 1024;

    public static PreviewMeshGeometry Build(Vector3[] sourceVertices, List<uint> sourceIndices, Vector3 min, Vector3 max, float densityPercent, IReadOnlyList<int>? subMeshIndexCounts = null)
    {
        if (sourceVertices.Length == 0 || sourceIndices.Count < 3)
        {
            return Empty(subMeshIndexCounts);
        }

        var triangles = CollectTriangles(sourceVertices, sourceIndices, subMeshIndexCounts);
        if (triangles.Count == 0)
        {
            return Empty(subMeshIndexCounts);
        }

        densityPercent = Math.Clamp(densityPercent, MinDensityPercent, MaxDensityPercent);
        int sectionCount = subMeshIndexCounts?.Count ?? 0;
        if (densityPercent >= MaxDensityPercent - 0.01f)
        {
            return CompactOriginalTriangles(sourceVertices, triangles, sectionCount);
        }

        var sourceVertexScores = ArrayPool<double>.Shared.Rent(sourceVertices.Length);
        Array.Clear(sourceVertexScores, 0, sourceVertices.Length);
        var usedVertexIndices = ArrayPool<int>.Shared.Rent(sourceVertices.Length);
        try
        {
            FillVertexScores(sourceVertexScores, triangles);
            int usedVertexCount = CollectUsedVertices(sourceVertexScores, sourceVertices.Length, usedVertexIndices);
            int targetVertexCount = ComputeTargetVertexCount(usedVertexCount, densityPercent);
            if (targetVertexCount >= usedVertexCount)
            {
                return CompactOriginalTriangles(sourceVertices, triangles, sectionCount);
            }

            int axisResolution = FindGridAxisResolution(sourceVertices, usedVertexIndices, usedVertexCount, min, max, targetVertexCount);
            var clustered = BuildClusteredMesh(sourceVertices, triangles, usedVertexIndices, usedVertexCount, sourceVertexScores, min, max, axisResolution, sectionCount);
            if (clustered.Indices.Length > 0)
            {
                return clustered;
            }

            return CompactOriginalTriangles(sourceVertices, triangles, sectionCount);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(sourceVertexScores);
            ArrayPool<int>.Shared.Return(usedVertexIndices);
        }
    }

    private static PreviewMeshGeometry Empty(IReadOnlyList<int>? subMeshIndexCounts = null)
    {
        var emptySectionCounts = subMeshIndexCounts == null || subMeshIndexCounts.Count == 0
            ? null
            : new int[subMeshIndexCounts.Count];
        return new PreviewMeshGeometry(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<int>(), emptySectionCounts);
    }

    private static List<Triangle> CollectTriangles(Vector3[] sourceVertices, List<uint> sourceIndices, IReadOnlyList<int>? subMeshIndexCounts)
    {
        var triangles = new List<Triangle>(sourceIndices.Count / 3);
        if (subMeshIndexCounts == null || subMeshIndexCounts.Count == 0)
        {
            CollectTriangleRange(sourceVertices, sourceIndices, 0, sourceIndices.Count, 0, triangles);
            return triangles;
        }

        int offset = 0;
        for (int section = 0; section < subMeshIndexCounts.Count && offset < sourceIndices.Count; section++)
        {
            int sectionIndexCount = Math.Max(0, subMeshIndexCounts[section]);
            int end = Math.Min(sourceIndices.Count, offset + sectionIndexCount);
            CollectTriangleRange(sourceVertices, sourceIndices, offset, end, section, triangles);
            offset = end;
        }

        return triangles;
    }

    private static void CollectTriangleRange(Vector3[] sourceVertices, List<uint> sourceIndices, int start, int end, int section, List<Triangle> triangles)
    {
        for (int offset = start; offset + 2 < end; offset += 3)
        {
            if (TryReadTriangle(sourceIndices, offset, sourceVertices.Length, out int i0, out int i1, out int i2))
            {
                var area = GetTriangleArea(sourceVertices[i0], sourceVertices[i1], sourceVertices[i2]);
                if (area > 1e-12f)
                {
                    triangles.Add(new Triangle(i0, i1, i2, area, section));
                }
            }
        }
    }

    private static bool TryReadTriangle(List<uint> sourceIndices, int offset, int vertexCount, out int i0, out int i1, out int i2)
    {
        i0 = i1 = i2 = 0;
        if (offset < 0 || offset + 2 >= sourceIndices.Count)
        {
            return false;
        }

        uint u0 = sourceIndices[offset];
        uint u1 = sourceIndices[offset + 1];
        uint u2 = sourceIndices[offset + 2];
        uint vertexLimit = (uint)vertexCount;
        if (u0 >= vertexLimit || u1 >= vertexLimit || u2 >= vertexLimit)
        {
            return false;
        }

        i0 = (int)u0;
        i1 = (int)u1;
        i2 = (int)u2;
        return i0 != i1 && i1 != i2 && i2 != i0;
    }

    private static float GetTriangleArea(Vector3 a, Vector3 b, Vector3 c)
    {
        var cross = Vector3.Cross(b - a, c - a);
        return float.IsFinite(cross.X) && float.IsFinite(cross.Y) && float.IsFinite(cross.Z)
            ? cross.Length * 0.5f
            : 0f;
    }

    private static void FillVertexScores(double[] scores, List<Triangle> triangles)
    {
        for (int i = 0; i < triangles.Count; i++)
        {
            var triangle = triangles[i];
            scores[triangle.A] += triangle.Area;
            scores[triangle.B] += triangle.Area;
            scores[triangle.C] += triangle.Area;
        }
    }

    private static int CollectUsedVertices(double[] vertexScores, int vertexCount, int[] usedVertexIndices)
    {
        int count = 0;
        for (int i = 0; i < vertexCount; i++)
        {
            if (vertexScores[i] > 0)
            {
                usedVertexIndices[count++] = i;
            }
        }

        return count;
    }

    private static int ComputeTargetVertexCount(int usedVertexCount, float densityPercent)
    {
        if (usedVertexCount <= 0)
        {
            return 0;
        }

        double slider = Math.Clamp(densityPercent / 100.0, 0.0, 1.0);
        double curvedDensity = Math.Pow(slider, DensityCurvePower);
        int target = (int)Math.Ceiling(usedVertexCount * curvedDensity);
        int minimum = Math.Min(usedVertexCount, PreferredMinimumPreviewVertices);
        return Math.Clamp(Math.Max(target, minimum), Math.Min(3, usedVertexCount), usedVertexCount);
    }

    private static int FindGridAxisResolution(Vector3[] sourceVertices, int[] usedVertexIndices, int usedVertexCount, Vector3 min, Vector3 max, int targetVertexCount)
    {
        if (targetVertexCount <= 1)
        {
            return 1;
        }

        var occupiedSet = new PooledLongHashSet(Math.Min(usedVertexCount, targetVertexCount));
        try
        {
            int low = 1;
            int high = 2;
            int lowCount = -1;
            int highCount = CountOccupiedCells(sourceVertices, usedVertexIndices, usedVertexCount, min, max, high, ref occupiedSet);
            while (high < MaximumGridAxisResolution && highCount < targetVertexCount)
            {
                low = high;
                lowCount = highCount;
                high = Math.Min(high * 2, MaximumGridAxisResolution);
                highCount = CountOccupiedCells(sourceVertices, usedVertexIndices, usedVertexCount, min, max, high, ref occupiedSet);
            }

            while (low + 1 < high)
            {
                int mid = low + (high - low) / 2;
                int midCount = CountOccupiedCells(sourceVertices, usedVertexIndices, usedVertexCount, min, max, mid, ref occupiedSet);
                if (midCount < targetVertexCount)
                {
                    low = mid;
                    lowCount = midCount;
                }
                else
                {
                    high = mid;
                    highCount = midCount;
                }
            }

            if (lowCount < 0)
            {
                lowCount = CountOccupiedCells(sourceVertices, usedVertexIndices, usedVertexCount, min, max, low, ref occupiedSet);
            }

            return Math.Abs(highCount - targetVertexCount) < Math.Abs(targetVertexCount - lowCount)
                ? high
                : low;
        }
        finally
        {
            occupiedSet.Dispose();
        }
    }

    private static int CountOccupiedCells(
        Vector3[] sourceVertices,
        int[] usedVertexIndices,
        int usedVertexCount,
        Vector3 min,
        Vector3 max,
        int axisResolution,
        ref PooledLongHashSet occupied)
    {
        var grid = CreateGrid(min, max, axisResolution);
        occupied.Clear();
        for (int i = 0; i < usedVertexCount; i++)
        {
            occupied.Add(grid.GetCellKey(sourceVertices[usedVertexIndices[i]]));
        }

        return occupied.Count;
    }

    private static PreviewMeshGeometry BuildClusteredMesh(
        Vector3[] sourceVertices,
        List<Triangle> triangles,
        int[] usedVertexIndices,
        int usedVertexCount,
        double[] sourceVertexScores,
        Vector3 min,
        Vector3 max,
        int axisResolution,
        int sectionCount)
    {
        var grid = CreateGrid(min, max, axisResolution);
        bool trackSections = sectionCount > 1;
        var previewSectionIndexCounts = sectionCount > 0 ? new int[sectionCount] : null;
        var clusters = new PooledClusterTable(Math.Max(16, usedVertexCount), trackSections);
        var emittedTriangles = default(PooledTriangleKeySet);
        int[]? vertexToCell = null;
        int[]? memberNext = null;
        int[]? lastSectionSeen = null;
        int[]? cellRepSourceIndex = null;
        int[]? cellToCompactIndex = null;
        int[]? emittedIndices = null;
        Vector3[]? compactVertices = null;
        int[]? compactSourceIndices = null;

        try
        {
            if (trackSections)
            {
                lastSectionSeen = ArrayPool<int>.Shared.Rent(sourceVertices.Length);
                Array.Fill(lastSectionSeen, -1, 0, sourceVertices.Length);
                for (int i = 0; i < triangles.Count; i++)
                {
                    var triangle = triangles[i];
                    int sec = Math.Max(0, triangle.Section);
                    AccumulateMultiSectionVertex(ref clusters, grid, sourceVertices, sourceVertexScores, lastSectionSeen, sec, triangle.A);
                    AccumulateMultiSectionVertex(ref clusters, grid, sourceVertices, sourceVertexScores, lastSectionSeen, sec, triangle.B);
                    AccumulateMultiSectionVertex(ref clusters, grid, sourceVertices, sourceVertexScores, lastSectionSeen, sec, triangle.C);
                }
            }
            else
            {
                vertexToCell = ArrayPool<int>.Shared.Rent(sourceVertices.Length);
                Array.Fill(vertexToCell, -1, 0, sourceVertices.Length);
                memberNext = ArrayPool<int>.Shared.Rent(sourceVertices.Length);
                for (int i = 0; i < usedVertexCount; i++)
                {
                    int sourceIndex = usedVertexIndices[i];
                    var vertex = sourceVertices[sourceIndex];
                    int cellIndex = clusters.GetOrAddSingleSection(grid.GetCellKey(vertex));
                    vertexToCell[sourceIndex] = cellIndex;
                    double weight = Math.Max(sourceVertexScores[sourceIndex], 1e-12);
                    clusters.AccumulateSingleSection(cellIndex, sourceIndex, vertex, weight, memberNext);
                }
            }

            int cellCount = clusters.CellCount;
            if (cellCount == 0)
            {
                return new PreviewMeshGeometry(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<int>(), previewSectionIndexCounts);
            }

            cellRepSourceIndex = ArrayPool<int>.Shared.Rent(cellCount);
            double safeCellSizeSquared = Math.Max((double)grid.CellSize * grid.CellSize, 1e-12);
            for (int cellIndex = 0; cellIndex < cellCount; cellIndex++)
            {
                cellRepSourceIndex[cellIndex] = clusters.ChooseRepresentativeVertex(
                    cellIndex,
                    sourceVertices,
                    sourceVertexScores,
                    safeCellSizeSquared,
                    memberNext);
            }

            cellToCompactIndex = ArrayPool<int>.Shared.Rent(cellCount);
            Array.Fill(cellToCompactIndex, -1, 0, cellCount);
            emittedIndices = ArrayPool<int>.Shared.Rent(triangles.Count * 3);
            compactVertices = ArrayPool<Vector3>.Shared.Rent(cellCount);
            compactSourceIndices = ArrayPool<int>.Shared.Rent(cellCount);

            int expectedTriangles = (int)Math.Min(triangles.Count, Math.Max(64L, (long)cellCount * 3L));
            emittedTriangles = new PooledTriangleKeySet(expectedTriangles);
            int emittedIndexCount = 0;
            int compactVertexCount = 0;

            int AssignCompactIndex(int cellIndex)
            {
                int compactIndex = cellToCompactIndex[cellIndex];
                if (compactIndex < 0)
                {
                    compactIndex = compactVertexCount++;
                    cellToCompactIndex[cellIndex] = compactIndex;
                    int repSourceIndex = cellRepSourceIndex[cellIndex];
                    compactVertices[compactIndex] = sourceVertices[repSourceIndex];
                    compactSourceIndices[compactIndex] = repSourceIndex;
                }

                return compactIndex;
            }

            for (int i = 0; i < triangles.Count; i++)
            {
                var triangle = triangles[i];
                int c0, c1, c2;
                if (trackSections)
                {
                    int sec = Math.Max(0, triangle.Section);
                    c0 = clusters.FindMultiSection(sec, grid.GetCellKey(sourceVertices[triangle.A]));
                    c1 = clusters.FindMultiSection(sec, grid.GetCellKey(sourceVertices[triangle.B]));
                    c2 = clusters.FindMultiSection(sec, grid.GetCellKey(sourceVertices[triangle.C]));
                }
                else
                {
                    c0 = vertexToCell![triangle.A];
                    c1 = vertexToCell[triangle.B];
                    c2 = vertexToCell[triangle.C];
                }

                if (c0 < 0 || c1 < 0 || c2 < 0 || c0 == c1 || c1 == c2 || c2 == c0)
                {
                    continue;
                }

                if (!emittedTriangles.Add(c0, c1, c2, triangle.Section))
                {
                    continue;
                }

                emittedIndices[emittedIndexCount++] = AssignCompactIndex(c0);
                emittedIndices[emittedIndexCount++] = AssignCompactIndex(c1);
                emittedIndices[emittedIndexCount++] = AssignCompactIndex(c2);
                if (previewSectionIndexCounts != null && triangle.Section >= 0 && triangle.Section < previewSectionIndexCounts.Length)
                {
                    previewSectionIndexCounts[triangle.Section] += 3;
                }
            }

            if (emittedIndexCount == 0)
            {
                return new PreviewMeshGeometry(Array.Empty<Vector3>(), Array.Empty<int>(), Array.Empty<int>(), previewSectionIndexCounts);
            }

            return new PreviewMeshGeometry(
                compactVertices.AsSpan(0, compactVertexCount).ToArray(),
                emittedIndices.AsSpan(0, emittedIndexCount).ToArray(),
                compactSourceIndices.AsSpan(0, compactVertexCount).ToArray(),
                previewSectionIndexCounts);
        }
        finally
        {
            emittedTriangles.Dispose();
            clusters.Dispose();
            if (vertexToCell != null) ArrayPool<int>.Shared.Return(vertexToCell);
            if (memberNext != null) ArrayPool<int>.Shared.Return(memberNext);
            if (lastSectionSeen != null) ArrayPool<int>.Shared.Return(lastSectionSeen);
            if (cellRepSourceIndex != null) ArrayPool<int>.Shared.Return(cellRepSourceIndex);
            if (cellToCompactIndex != null) ArrayPool<int>.Shared.Return(cellToCompactIndex);
            if (emittedIndices != null) ArrayPool<int>.Shared.Return(emittedIndices);
            if (compactVertices != null) ArrayPool<Vector3>.Shared.Return(compactVertices);
            if (compactSourceIndices != null) ArrayPool<int>.Shared.Return(compactSourceIndices);
        }
    }

    private static void AccumulateMultiSectionVertex(
        ref PooledClusterTable clusters,
        UniformGrid grid,
        Vector3[] sourceVertices,
        double[] sourceVertexScores,
        int[] lastSectionSeen,
        int section,
        int sourceIndex)
    {
        if (lastSectionSeen[sourceIndex] == section)
        {
            return;
        }

        lastSectionSeen[sourceIndex] = section;
        var vertex = sourceVertices[sourceIndex];
        int cellIndex = clusters.GetOrAddMultiSection(section, grid.GetCellKey(vertex));
        double weight = Math.Max(sourceVertexScores[sourceIndex], 1e-12);
        clusters.AccumulateMultiSection(cellIndex, sourceIndex, vertex, weight);
    }

    private static PreviewMeshGeometry CompactOriginalTriangles(Vector3[] sourceVertices, List<Triangle> triangles, int sectionCount)
    {
        var vertexRemap = new Dictionary<int, int>();
        var previewVertices = new List<Vector3>();
        var previewSourceIndices = new List<int>();
        var previewIndices = new List<int>(triangles.Count * 3);
        var previewSectionIndexCounts = sectionCount > 0 ? new int[sectionCount] : null;

        int GetPreviewVertexIndex(int sourceIndex)
        {
            if (vertexRemap.TryGetValue(sourceIndex, out int previewIndex))
            {
                return previewIndex;
            }

            previewIndex = previewVertices.Count;
            vertexRemap[sourceIndex] = previewIndex;
            previewVertices.Add(sourceVertices[sourceIndex]);
            previewSourceIndices.Add(sourceIndex);
            return previewIndex;
        }

        foreach (var triangle in triangles)
        {
            previewIndices.Add(GetPreviewVertexIndex(triangle.A));
            previewIndices.Add(GetPreviewVertexIndex(triangle.B));
            previewIndices.Add(GetPreviewVertexIndex(triangle.C));
            if (previewSectionIndexCounts != null && triangle.Section >= 0 && triangle.Section < previewSectionIndexCounts.Length)
            {
                previewSectionIndexCounts[triangle.Section] += 3;
            }
        }

        return new PreviewMeshGeometry(previewVertices.ToArray(), previewIndices.ToArray(), previewSourceIndices.ToArray(), previewSectionIndexCounts);
    }

    private static UniformGrid CreateGrid(Vector3 min, Vector3 max, int axisResolution)
    {
        var size = max - min;
        float maxExtent = Math.Max(Math.Max(Math.Abs(size.X), Math.Abs(size.Y)), Math.Abs(size.Z));
        if (!float.IsFinite(maxExtent) || maxExtent <= 1e-5f)
        {
            maxExtent = 1f;
        }

        float cellSize = maxExtent / Math.Max(1, axisResolution);
        return new UniformGrid(min, cellSize);
    }

    private static int ComputeInitialCapacity(int expectedCount)
    {
        long needed = Math.Max(16L, (long)Math.Max(0, expectedCount) * 10L / 7L + 1L);
        if (needed >= (1L << 30))
        {
            return 1 << 30;
        }

        return (int)BitOperations.RoundUpToPowerOf2((uint)needed);
    }

    private static int ComputeThreshold(int capacity) => (int)((long)capacity * 7L / 10L);

    private static int MixHash(long key)
    {
        unchecked
        {
            ulong z = (ulong)key;
            z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
            z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
            return (int)(z ^ (z >> 31));
        }
    }

    private static int MixCellHash(int section, long cellKey, bool trackSections)
    {
        if (!trackSections)
        {
            return MixHash(cellKey);
        }

        unchecked
        {
            return MixHash(cellKey ^ ((long)section * unchecked((long)0x9e3779b97f4a7c15UL)));
        }
    }

    private static int MixTriangleHash(int a, int b, int c, int section)
    {
        unchecked
        {
            ulong h = (ulong)(uint)a * 0x9e3779b97f4a7c15UL;
            h ^= (ulong)(uint)b * 0xbf58476d1ce4e5b9UL;
            h ^= (ulong)(uint)c * 0x94d049bb133111ebUL;
            h ^= (ulong)(uint)section * 0x517cc1b727220a95UL;
            h ^= h >> 30;
            h *= 0xbf58476d1ce4e5b9UL;
            h ^= h >> 27;
            return (int)(h ^ (h >> 31));
        }
    }

    private static void GrowPooledArray<T>(ref T[]? array, int oldCount, int newCapacity)
    {
        var next = ArrayPool<T>.Shared.Rent(newCapacity);
        if (array != null)
        {
            if (oldCount > 0)
            {
                Array.Copy(array, next, oldCount);
            }
            ArrayPool<T>.Shared.Return(array);
        }

        array = next;
    }

    private static void ReturnPooledArray<T>(ref T[]? array)
    {
        var current = array;
        array = null;
        if (current != null)
        {
            ArrayPool<T>.Shared.Return(current);
        }
    }

    private readonly record struct Triangle(int A, int B, int C, float Area, int Section);

    private struct PooledLongHashSet : IDisposable
    {
        // Packed cell keys only occupy bits 0..62 (three 21-bit fields), so bit 63 is always zero.
        private const long EmptyKey = -1L;
        private long[]? _keys;
        private int _capacity;
        private int _threshold;
        private int _count;

        public int Count => _count;

        public PooledLongHashSet(int initialExpectedCount)
        {
            _capacity = ComputeInitialCapacity(initialExpectedCount);
            _keys = ArrayPool<long>.Shared.Rent(_capacity);
            Array.Fill(_keys, EmptyKey, 0, _capacity);
            _threshold = ComputeThreshold(_capacity);
            _count = 0;
        }

        public void Clear()
        {
            if (_count == 0 || _keys == null)
            {
                return;
            }

            Array.Fill(_keys, EmptyKey, 0, _capacity);
            _count = 0;
        }

        public void Add(long key)
        {
            if (_count >= _threshold)
            {
                Grow();
            }

            var keys = _keys!;
            int mask = _capacity - 1;
            int slot = MixHash(key) & mask;
            while (true)
            {
                long existing = keys[slot];
                if (existing == key)
                {
                    return;
                }

                if (existing == EmptyKey)
                {
                    keys[slot] = key;
                    _count++;
                    return;
                }

                slot = (slot + 1) & mask;
            }
        }

        private void Grow()
        {
            int newCapacity = checked(_capacity * 2);
            var newKeys = ArrayPool<long>.Shared.Rent(newCapacity);
            Array.Fill(newKeys, EmptyKey, 0, newCapacity);

            var oldKeys = _keys!;
            int oldCapacity = _capacity;
            int mask = newCapacity - 1;
            for (int i = 0; i < oldCapacity; i++)
            {
                long key = oldKeys[i];
                if (key == EmptyKey)
                {
                    continue;
                }

                int slot = MixHash(key) & mask;
                while (newKeys[slot] != EmptyKey)
                {
                    slot = (slot + 1) & mask;
                }

                newKeys[slot] = key;
            }

            ArrayPool<long>.Shared.Return(oldKeys);
            _keys = newKeys;
            _capacity = newCapacity;
            _threshold = ComputeThreshold(newCapacity);
        }

        public void Dispose()
        {
            ReturnPooledArray(ref _keys);
            _capacity = 0;
            _threshold = 0;
            _count = 0;
        }
    }

    private struct PooledClusterTable : IDisposable
    {
        private readonly bool _trackSections;
        private int[]? _slotToCell;
        private int _slotCapacity;
        private int _slotThreshold;

        private int[]? _cellSection;
        private long[]? _cellKeys;
        private double[]? _weightedX;
        private double[]? _weightedY;
        private double[]? _weightedZ;
        private double[]? _weight;
        private int[]? _cellHead;
        private int[]? _cellTail;
        private int _cellCapacity;
        private int _cellCount;

        private int[]? _memberSource;
        private int[]? _memberNext;
        private int _memberCapacity;
        private int _memberCount;

        public int CellCount => _cellCount;

        public PooledClusterTable(int initialExpectedCells, bool trackSections)
        {
            _trackSections = trackSections;
            _slotCapacity = ComputeInitialCapacity(initialExpectedCells);
            _slotToCell = ArrayPool<int>.Shared.Rent(_slotCapacity);
            Array.Fill(_slotToCell, -1, 0, _slotCapacity);
            _slotThreshold = ComputeThreshold(_slotCapacity);

            _cellCapacity = Math.Max(16, initialExpectedCells);
            _cellSection = trackSections ? ArrayPool<int>.Shared.Rent(_cellCapacity) : null;
            _cellKeys = ArrayPool<long>.Shared.Rent(_cellCapacity);
            _weightedX = ArrayPool<double>.Shared.Rent(_cellCapacity);
            _weightedY = ArrayPool<double>.Shared.Rent(_cellCapacity);
            _weightedZ = ArrayPool<double>.Shared.Rent(_cellCapacity);
            _weight = ArrayPool<double>.Shared.Rent(_cellCapacity);
            _cellHead = ArrayPool<int>.Shared.Rent(_cellCapacity);
            _cellTail = ArrayPool<int>.Shared.Rent(_cellCapacity);
            _cellCount = 0;

            if (trackSections)
            {
                _memberCapacity = Math.Max(16, initialExpectedCells);
                _memberSource = ArrayPool<int>.Shared.Rent(_memberCapacity);
                _memberNext = ArrayPool<int>.Shared.Rent(_memberCapacity);
            }
            else
            {
                _memberCapacity = 0;
                _memberSource = null;
                _memberNext = null;
            }
            _memberCount = 0;
        }

        public int GetOrAddSingleSection(long cellKey) => GetOrAddCell(0, cellKey);

        public int GetOrAddMultiSection(int section, long cellKey) => GetOrAddCell(section, cellKey);

        private int GetOrAddCell(int section, long cellKey)
        {
            if (_cellCount >= _slotThreshold)
            {
                GrowSlots();
            }

            var slots = _slotToCell!;
            var cellKeys = _cellKeys!;
            var cellSections = _cellSection;
            int mask = _slotCapacity - 1;
            int slot = MixCellHash(section, cellKey, _trackSections) & mask;
            while (true)
            {
                int existing = slots[slot];
                if (existing < 0)
                {
                    if (_cellCount >= _cellCapacity)
                    {
                        GrowCells();
                        cellKeys = _cellKeys!;
                        cellSections = _cellSection;
                    }

                    int cellIndex = _cellCount++;
                    if (_trackSections)
                    {
                        cellSections![cellIndex] = section;
                    }

                    cellKeys[cellIndex] = cellKey;
                    _weightedX![cellIndex] = 0.0;
                    _weightedY![cellIndex] = 0.0;
                    _weightedZ![cellIndex] = 0.0;
                    _weight![cellIndex] = 0.0;
                    _cellHead![cellIndex] = -1;
                    _cellTail![cellIndex] = -1;
                    slots[slot] = cellIndex;
                    return cellIndex;
                }

                if (cellKeys[existing] == cellKey && (!_trackSections || cellSections![existing] == section))
                {
                    return existing;
                }

                slot = (slot + 1) & mask;
            }
        }

        public int FindMultiSection(int section, long cellKey)
        {
            var slots = _slotToCell!;
            var cellKeys = _cellKeys!;
            var cellSections = _cellSection!;
            int mask = _slotCapacity - 1;
            int slot = MixCellHash(section, cellKey, trackSections: true) & mask;
            while (true)
            {
                int existing = slots[slot];
                if (existing < 0)
                {
                    return -1;
                }

                if (cellKeys[existing] == cellKey && cellSections[existing] == section)
                {
                    return existing;
                }

                slot = (slot + 1) & mask;
            }
        }

        public void AccumulateSingleSection(int cellIndex, int sourceIndex, Vector3 vertex, double weight, int[] memberNext)
        {
            _weightedX![cellIndex] += vertex.X * weight;
            _weightedY![cellIndex] += vertex.Y * weight;
            _weightedZ![cellIndex] += vertex.Z * weight;
            _weight![cellIndex] += weight;

            memberNext[sourceIndex] = -1;
            int tail = _cellTail![cellIndex];
            if (tail < 0)
            {
                _cellHead![cellIndex] = sourceIndex;
            }
            else
            {
                memberNext[tail] = sourceIndex;
            }

            _cellTail[cellIndex] = sourceIndex;
        }

        public void AccumulateMultiSection(int cellIndex, int sourceIndex, Vector3 vertex, double weight)
        {
            _weightedX![cellIndex] += vertex.X * weight;
            _weightedY![cellIndex] += vertex.Y * weight;
            _weightedZ![cellIndex] += vertex.Z * weight;
            _weight![cellIndex] += weight;

            if (_memberCount >= _memberCapacity)
            {
                int newCapacity = checked(_memberCapacity * 2);
                GrowPooledArray(ref _memberSource, _memberCount, newCapacity);
                GrowPooledArray(ref _memberNext, _memberCount, newCapacity);
                _memberCapacity = newCapacity;
            }

            int node = _memberCount++;
            _memberSource![node] = sourceIndex;
            _memberNext![node] = -1;
            int tail = _cellTail![cellIndex];
            if (tail < 0)
            {
                _cellHead![cellIndex] = node;
            }
            else
            {
                _memberNext[tail] = node;
            }

            _cellTail[cellIndex] = node;
        }

        public int ChooseRepresentativeVertex(
            int cellIndex,
            Vector3[] sourceVertices,
            double[] sourceVertexScores,
            double safeCellSizeSquared,
            int[]? singleSectionMemberNext)
        {
            int head = _cellHead![cellIndex];
            int firstSourceIndex = _trackSections ? _memberSource![head] : head;
            double totalWeight = _weight![cellIndex];
            double cx, cy, cz;
            if (totalWeight > 0)
            {
                cx = _weightedX![cellIndex] / totalWeight;
                cy = _weightedY![cellIndex] / totalWeight;
                cz = _weightedZ![cellIndex] / totalWeight;
            }
            else
            {
                var first = sourceVertices[firstSourceIndex];
                cx = first.X;
                cy = first.Y;
                cz = first.Z;
            }

            int bestIndex = firstSourceIndex;
            double bestScore = double.NegativeInfinity;
            var nextArray = _trackSections ? _memberNext! : singleSectionMemberNext!;
            var memberSource = _memberSource;
            for (int node = head; node >= 0; node = nextArray[node])
            {
                int sourceIndex = _trackSections ? memberSource![node] : node;
                var vertex = sourceVertices[sourceIndex];
                double dx = vertex.X - cx;
                double dy = vertex.Y - cy;
                double dz = vertex.Z - cz;
                double distancePenalty = (dx * dx + dy * dy + dz * dz) / safeCellSizeSquared;
                double score = sourceVertexScores[sourceIndex] / (1.0 + distancePenalty);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = sourceIndex;
                }
            }

            return bestIndex;
        }

        private void GrowSlots()
        {
            int newCapacity = checked(_slotCapacity * 2);
            var newSlots = ArrayPool<int>.Shared.Rent(newCapacity);
            Array.Fill(newSlots, -1, 0, newCapacity);

            var cellKeys = _cellKeys!;
            var cellSections = _cellSection;
            int mask = newCapacity - 1;
            for (int cellIndex = 0; cellIndex < _cellCount; cellIndex++)
            {
                int sec = _trackSections ? cellSections![cellIndex] : 0;
                int slot = MixCellHash(sec, cellKeys[cellIndex], _trackSections) & mask;
                while (newSlots[slot] >= 0)
                {
                    slot = (slot + 1) & mask;
                }

                newSlots[slot] = cellIndex;
            }

            ArrayPool<int>.Shared.Return(_slotToCell!);
            _slotToCell = newSlots;
            _slotCapacity = newCapacity;
            _slotThreshold = ComputeThreshold(newCapacity);
        }

        private void GrowCells()
        {
            int newCapacity = checked(_cellCapacity * 2);
            if (_trackSections)
            {
                GrowPooledArray(ref _cellSection, _cellCount, newCapacity);
            }

            GrowPooledArray(ref _cellKeys, _cellCount, newCapacity);
            GrowPooledArray(ref _weightedX, _cellCount, newCapacity);
            GrowPooledArray(ref _weightedY, _cellCount, newCapacity);
            GrowPooledArray(ref _weightedZ, _cellCount, newCapacity);
            GrowPooledArray(ref _weight, _cellCount, newCapacity);
            GrowPooledArray(ref _cellHead, _cellCount, newCapacity);
            GrowPooledArray(ref _cellTail, _cellCount, newCapacity);
            _cellCapacity = newCapacity;
        }

        public void Dispose()
        {
            ReturnPooledArray(ref _slotToCell);
            ReturnPooledArray(ref _cellSection);
            ReturnPooledArray(ref _cellKeys);
            ReturnPooledArray(ref _weightedX);
            ReturnPooledArray(ref _weightedY);
            ReturnPooledArray(ref _weightedZ);
            ReturnPooledArray(ref _weight);
            ReturnPooledArray(ref _cellHead);
            ReturnPooledArray(ref _cellTail);
            ReturnPooledArray(ref _memberSource);
            ReturnPooledArray(ref _memberNext);
            _slotCapacity = 0;
            _slotThreshold = 0;
            _cellCapacity = 0;
            _cellCount = 0;
            _memberCapacity = 0;
            _memberCount = 0;
        }
    }

    private struct PooledTriangleKeySet : IDisposable
    {
        // Empty slots set a == -1 because cell indices are always non-negative.
        private const int IntsPerSlot = 4;
        private int[]? _slots;
        private int _capacity;
        private int _threshold;
        private int _count;

        public PooledTriangleKeySet(int initialExpectedCount)
        {
            _capacity = ComputeInitialCapacity(initialExpectedCount);
            _slots = ArrayPool<int>.Shared.Rent(_capacity * IntsPerSlot);
            ClearEmptySentinels(_slots, _capacity);
            _threshold = ComputeThreshold(_capacity);
            _count = 0;
        }

        public bool Add(int a, int b, int c, int section)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);

            if (_count >= _threshold)
            {
                Grow();
            }

            var slots = _slots!;
            int mask = _capacity - 1;
            int slot = MixTriangleHash(a, b, c, section) & mask;
            while (true)
            {
                int baseIdx = slot * IntsPerSlot;
                int existingA = slots[baseIdx];
                if (existingA == -1)
                {
                    slots[baseIdx] = a;
                    slots[baseIdx + 1] = b;
                    slots[baseIdx + 2] = c;
                    slots[baseIdx + 3] = section;
                    _count++;
                    return true;
                }

                if (existingA == a
                    && slots[baseIdx + 1] == b
                    && slots[baseIdx + 2] == c
                    && slots[baseIdx + 3] == section)
                {
                    return false;
                }

                slot = (slot + 1) & mask;
            }
        }

        private void Grow()
        {
            int newCapacity = checked(_capacity * 2);
            var newSlots = ArrayPool<int>.Shared.Rent(newCapacity * IntsPerSlot);
            ClearEmptySentinels(newSlots, newCapacity);

            var oldSlots = _slots!;
            int oldCapacity = _capacity;
            int mask = newCapacity - 1;
            for (int i = 0; i < oldCapacity; i++)
            {
                int oldBase = i * IntsPerSlot;
                int a = oldSlots[oldBase];
                if (a == -1)
                {
                    continue;
                }

                int b = oldSlots[oldBase + 1];
                int c = oldSlots[oldBase + 2];
                int section = oldSlots[oldBase + 3];
                int slot = MixTriangleHash(a, b, c, section) & mask;
                while (newSlots[slot * IntsPerSlot] != -1)
                {
                    slot = (slot + 1) & mask;
                }

                int newBase = slot * IntsPerSlot;
                newSlots[newBase] = a;
                newSlots[newBase + 1] = b;
                newSlots[newBase + 2] = c;
                newSlots[newBase + 3] = section;
            }

            ArrayPool<int>.Shared.Return(oldSlots);
            _slots = newSlots;
            _capacity = newCapacity;
            _threshold = ComputeThreshold(newCapacity);
        }

        private static void ClearEmptySentinels(int[] slots, int capacity)
        {
            for (int i = 0; i < capacity; i++)
            {
                slots[i * IntsPerSlot] = -1;
            }
        }

        public void Dispose()
        {
            ReturnPooledArray(ref _slots);
            _capacity = 0;
            _threshold = 0;
            _count = 0;
        }
    }

    private readonly struct UniformGrid
    {
        private readonly Vector3 origin;

        public UniformGrid(Vector3 origin, float cellSize)
        {
            this.origin = origin;
            CellSize = Math.Max(cellSize, 1e-5f);
        }

        public float CellSize { get; }

        public long GetCellKey(Vector3 point)
        {
            int x = Quantize(point.X, origin.X);
            int y = Quantize(point.Y, origin.Y);
            int z = Quantize(point.Z, origin.Z);
            return PackCellKey(x, y, z);
        }

        private int Quantize(float value, float min)
        {
            if (!float.IsFinite(value) || !float.IsFinite(min))
            {
                return 0;
            }

            return (int)Math.Floor((value - min) / CellSize);
        }

        private static long PackCellKey(int x, int y, int z)
        {
            unchecked
            {
                const long offset = 1_048_576;
                return ((x + offset) & 0x1fffffL)
                    | (((y + offset) & 0x1fffffL) << 21)
                    | (((z + offset) & 0x1fffffL) << 42);
            }
        }
    }
}
}
