#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

using Vector3 = System.Numerics.Vector3;

public readonly record struct Scene3DRegionKey(int X, int Z);

public sealed class Scene3DSpatialIndex
{
    public const float DefaultRegionSize = 64f;
    private const float OutlierExtentFactor = 0.75f;
    private const int LocationOverflow = -1;
    private const int LocationOutlier = -2;
    private const int LocationNonStandard = -3;
    private const int LooseOctreeLeafThreshold = 8;

    private struct LooseOctreeNode
    {
        public float CenterX;
        public float CenterY;
        public float CenterZ;
        public float HalfSize;
        public float MinX;
        public float MinY;
        public float MinZ;
        public float MaxX;
        public float MaxY;
        public float MaxZ;
        public int ChildStart;
        public int FirstItem;
        public int ItemCount;
    }

    private readonly float _regionSize;
    private readonly double _invRegionSize;
    private readonly float _outlierExtentThreshold;

    private int _itemCount;
    private int _regionCount;
    private int _activeRegionCount;
    private int _outlierCount;

    private float[] _itemMinX = Array.Empty<float>();
    private float[] _itemMinY = Array.Empty<float>();
    private float[] _itemMinZ = Array.Empty<float>();
    private float[] _itemMaxX = Array.Empty<float>();
    private float[] _itemMaxY = Array.Empty<float>();
    private float[] _itemMaxZ = Array.Empty<float>();
    private int[] _itemRegionId = Array.Empty<int>();
    private int[] _itemRegionSlot = Array.Empty<int>();
    private int[]? _externalIds;
    private Dictionary<int, int>? _externalToSlot;

    private float _gridMaxHalfExtentX;
    private float _gridMaxHalfExtentZ;

    private Scene3DRegionKey[] _regionTableKeys = Array.Empty<Scene3DRegionKey>();
    private int[] _regionTableValues = Array.Empty<int>();
    private int _regionTableMask;

    private Scene3DRegionKey[] _regionKeys = Array.Empty<Scene3DRegionKey>();
    private int[] _regionOffsets = Array.Empty<int>();
    private int[] _regionItems = Array.Empty<int>();
    private int[] _regionLiveCounts = Array.Empty<int>();
    private float[] _regionMinX = Array.Empty<float>();
    private float[] _regionMinY = Array.Empty<float>();
    private float[] _regionMinZ = Array.Empty<float>();
    private float[] _regionMaxX = Array.Empty<float>();
    private float[] _regionMaxY = Array.Empty<float>();
    private float[] _regionMaxZ = Array.Empty<float>();
    private bool[] _regionBoundsDirty = Array.Empty<bool>();
    private Scene3DFlatLbvh?[]? _regionLbvhs;

    private Dictionary<int, List<int>>? _regionOverflow;
    private int[]? _itemOverflowIndex;

    private int[] _outlierItems = Array.Empty<int>();
    private LooseOctreeNode[] _octreeNodes = Array.Empty<LooseOctreeNode>();
    private int _octreeNodeCount;
    private List<int>? _outlierOverflow;
    private int[]? _itemOutlierOverflowIndex;
    private float _outlierOverflowMinX = float.PositiveInfinity;
    private float _outlierOverflowMinY = float.PositiveInfinity;
    private float _outlierOverflowMinZ = float.PositiveInfinity;
    private float _outlierOverflowMaxX = float.NegativeInfinity;
    private float _outlierOverflowMaxY = float.NegativeInfinity;
    private float _outlierOverflowMaxZ = float.NegativeInfinity;
    private bool _outlierOverflowBoundsDirty;

    private int[] _nonStandardItems = Array.Empty<int>();
    private List<int>? _nonStandardOverflow;
    private readonly object _sync = new();
    private long _buildEpoch;
    private long[] _regionVersions = Array.Empty<long>();

    public float RegionSize => _regionSize;
    public int ItemCount { get { lock (_sync) { return _itemCount; } } }
    public int RegionCount { get { lock (_sync) { return _activeRegionCount; } } }
    public int OutlierCount { get { lock (_sync) { return _outlierCount; } } }

    public Scene3DSpatialIndex(float regionSize = DefaultRegionSize)
    {
        if (!float.IsFinite(regionSize) || regionSize <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(regionSize), regionSize, "Region size must be finite and positive.");
        }

        _regionSize = regionSize;
        _invRegionSize = 1.0 / regionSize;
        _outlierExtentThreshold = regionSize * OutlierExtentFactor;
    }

    public static Scene3DRegionKey GetRegionKey(Vector3 worldPos, float regionSize = DefaultRegionSize)
    {
        float size = float.IsFinite(regionSize) && regionSize > 0f ? regionSize : DefaultRegionSize;
        double inv = 1.0 / size;
        return new Scene3DRegionKey(FloorToRegionCoord(worldPos.X, inv), FloorToRegionCoord(worldPos.Z, inv));
    }

    public void Build(ReadOnlySpan<Vector3> mins, ReadOnlySpan<Vector3> maxs)
    {
        int count = Math.Min(mins.Length, maxs.Length);
        lock (_sync)
        {
            ResetState();
            if (count <= 0)
            {
                return;
            }

            AllocateItemArrays(count);
            for (int i = 0; i < count; i++)
            {
                _itemMinX[i] = mins[i].X;
                _itemMinY[i] = mins[i].Y;
                _itemMinZ[i] = mins[i].Z;
                _itemMaxX[i] = maxs[i].X;
                _itemMaxY[i] = maxs[i].Y;
                _itemMaxZ[i] = maxs[i].Z;
            }

            _externalIds = null;
            _externalToSlot = null;
            BuildCore(count);
        }
    }

    internal void BuildFromSoA(
        int count,
        float[] minX,
        float[] minY,
        float[] minZ,
        float[] maxX,
        float[] maxY,
        float[] maxZ,
        int[]? originalIndices = null)
    {
        lock (_sync)
        {
            ResetState();
            if (count <= 0)
            {
                return;
            }

            AllocateItemArrays(count);
            Array.Copy(minX, 0, _itemMinX, 0, count);
            Array.Copy(minY, 0, _itemMinY, 0, count);
            Array.Copy(minZ, 0, _itemMinZ, 0, count);
            Array.Copy(maxX, 0, _itemMaxX, 0, count);
            Array.Copy(maxY, 0, _itemMaxY, 0, count);
            Array.Copy(maxZ, 0, _itemMaxZ, 0, count);

            if (originalIndices != null)
            {
                _externalIds = new int[count];
                Array.Copy(originalIndices, 0, _externalIds, 0, count);
            }
            else
            {
                _externalIds = null;
            }

            _externalToSlot = null;
            BuildCore(count);
        }
    }

    public bool UpdateItemBounds(int itemIndex, Vector3 newMin, Vector3 newMax)
    {
        lock (_sync)
        {
            if (!TryResolveInternalSlot(itemIndex, out int slot))
            {
                return false;
            }

        float oldMinX = _itemMinX[slot];
        float oldMinY = _itemMinY[slot];
        float oldMinZ = _itemMinZ[slot];
        float oldMaxX = _itemMaxX[slot];
        float oldMaxY = _itemMaxY[slot];
        float oldMaxZ = _itemMaxZ[slot];
        if (oldMinX == newMin.X && oldMinY == newMin.Y && oldMinZ == newMin.Z
            && oldMaxX == newMax.X && oldMaxY == newMax.Y && oldMaxZ == newMax.Z)
        {
            return true;
        }

        _itemMinX[slot] = newMin.X;
        _itemMinY[slot] = newMin.Y;
        _itemMinZ[slot] = newMin.Z;
        _itemMaxX[slot] = newMax.X;
        _itemMaxY[slot] = newMax.Y;
        _itemMaxZ[slot] = newMax.Z;

        int oldRegionId = _itemRegionId[slot];
        int oldRegionSlot = _itemRegionSlot[slot];

        int newRegionId;
        Scene3DRegionKey newKey = default;
        if (!IsStandardFiniteBounds(newMin.X, newMin.Y, newMin.Z, newMax.X, newMax.Y, newMax.Z, out float cx, out _, out float cz))
        {
            newRegionId = LocationNonStandard;
        }
        else if (IsOutlierExtent(newMin.X, newMin.Y, newMin.Z, newMax.X, newMax.Y, newMax.Z))
        {
            newRegionId = LocationOutlier;
        }
        else
        {
            newKey = new Scene3DRegionKey(FloorToRegionCoord(cx, _invRegionSize), FloorToRegionCoord(cz, _invRegionSize));
            float hx = (newMax.X - newMin.X) * 0.5f;
            float hz = (newMax.Z - newMin.Z) * 0.5f;
            if (hx > _gridMaxHalfExtentX) _gridMaxHalfExtentX = hx;
            if (hz > _gridMaxHalfExtentZ) _gridMaxHalfExtentZ = hz;
            newRegionId = FindOrAddRegion(newKey);
        }

        if (newRegionId == oldRegionId)
        {
            if (newRegionId >= 0)
            {
                ExpandOrDirtyRegionBounds(newRegionId, oldMinX, oldMinY, oldMinZ, oldMaxX, oldMaxY, oldMaxZ, newMin, newMax);
                InvalidateRegionLbvh(newRegionId);
            }
            else if (newRegionId == LocationOutlier)
            {
                if (_itemOutlierOverflowIndex != null && _itemOutlierOverflowIndex[slot] >= 0)
                {
                    ExpandOrDirtyOutlierOverflowBounds(oldMinX, oldMinY, oldMinZ, oldMaxX, oldMaxY, oldMaxZ, newMin, newMax);
                }
                else
                {
                    RemoveFromOutlierBase(slot);
                    AddToOutlierOverflow(slot, newMin, newMax);
                }
            }
            return true;
        }

        if (oldRegionId >= 0)
        {
            RemoveFromRegion(oldRegionId, slot, oldRegionSlot);
        }
        else if (oldRegionId == LocationOutlier)
        {
            _outlierCount--;
            if (_itemOutlierOverflowIndex != null && _itemOutlierOverflowIndex[slot] >= 0)
            {
                RemoveFromOutlierOverflow(slot);
            }
            else
            {
                RemoveFromOutlierBase(slot);
            }
        }
        else if (oldRegionId == LocationNonStandard)
        {
            RemoveFromNonStandard(slot);
        }

        _itemRegionId[slot] = newRegionId;
        if (newRegionId >= 0)
        {
            AddToRegionOverflow(newRegionId, slot, newMin, newMax);
            InvalidateRegionLbvh(newRegionId);
        }
        else if (newRegionId == LocationOutlier)
        {
            _outlierCount++;
            AddToOutlierOverflow(slot, newMin, newMax);
        }
        else
        {
            _itemRegionSlot[slot] = LocationNonStandard;
            (_nonStandardOverflow ??= new List<int>(4)).Add(slot);
        }

        return true;
        }
    }

    public void QuerySphere(Vector3 center, float radius, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (radius < 0f
            || float.IsNaN(radius)
            || !float.IsFinite(center.X)
            || !float.IsFinite(center.Y)
            || !float.IsFinite(center.Z))
        {
            return;
        }

        lock (_sync)
        {
            if (_itemCount == 0)
            {
                return;
            }

            double cx = center.X;
            double cy = center.Y;
            double cz = center.Z;
            double r = radius;
            float cxF = center.X;
            float cyF = center.Y;
            float czF = center.Z;
            float rSq = radius * radius;

            if (_activeRegionCount > 0)
            {
                double padX = r + _gridMaxHalfExtentX + 1e-4;
                double padZ = r + _gridMaxHalfExtentZ + 1e-4;
                int x0 = FloorToRegionCoord(cx - padX, _invRegionSize);
                int x1 = FloorToRegionCoord(cx + padX, _invRegionSize);
                int z0 = FloorToRegionCoord(cz - padZ, _invRegionSize);
                int z1 = FloorToRegionCoord(cz + padZ, _invRegionSize);

                double spanX = (double)x1 - x0 + 1.0;
                double spanZ = (double)z1 - z0 + 1.0;
                if (spanX * spanZ <= (double)_regionCount * 4.0)
                {
                    for (int rz = z0; rz <= z1; rz++)
                    {
                        for (int rx = x0; rx <= x1; rx++)
                        {
                            if (TryGetRegionId(new Scene3DRegionKey(rx, rz), out int regionId))
                            {
                                QueryRegionSphere(regionId, cxF, cyF, czF, rSq, results);
                            }
                            if (rx == int.MaxValue) break;
                        }
                        if (rz == int.MaxValue) break;
                    }
                }
                else
                {
                    for (int regionId = 0; regionId < _regionCount; regionId++)
                    {
                        QueryRegionSphere(regionId, cxF, cyF, czF, rSq, results);
                    }
                }
            }

            if (_octreeNodeCount > 0)
            {
                QueryOutlierOctreeSphere(cxF, cyF, czF, rSq, results);
            }

            QueryOutlierOverflowSphere(cxF, cyF, czF, rSq, results);
            QueryNonStandardSphere(cxF, cyF, czF, rSq, results);
        }
    }

    public void QueryBox(Vector3 min, Vector3 max, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(min.Z)
            || !float.IsFinite(max.X) || !float.IsFinite(max.Y) || !float.IsFinite(max.Z)
            || min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            return;
        }

        lock (_sync)
        {
            if (_itemCount == 0)
            {
                return;
            }

            float qMinX = min.X, qMinY = min.Y, qMinZ = min.Z;
            float qMaxX = max.X, qMaxY = max.Y, qMaxZ = max.Z;

            if (_activeRegionCount > 0)
            {
                double padX = _gridMaxHalfExtentX + 1e-4;
                double padZ = _gridMaxHalfExtentZ + 1e-4;
                int x0 = FloorToRegionCoord((double)qMinX - padX, _invRegionSize);
                int x1 = FloorToRegionCoord((double)qMaxX + padX, _invRegionSize);
                int z0 = FloorToRegionCoord((double)qMinZ - padZ, _invRegionSize);
                int z1 = FloorToRegionCoord((double)qMaxZ + padZ, _invRegionSize);

                double spanX = (double)x1 - x0 + 1.0;
                double spanZ = (double)z1 - z0 + 1.0;
                if (spanX * spanZ <= (double)_regionCount * 4.0)
                {
                    for (int rz = z0; rz <= z1; rz++)
                    {
                        for (int rx = x0; rx <= x1; rx++)
                        {
                            if (TryGetRegionId(new Scene3DRegionKey(rx, rz), out int regionId))
                            {
                                QueryRegionBox(regionId, qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ, results);
                            }
                            if (rx == int.MaxValue) break;
                        }
                        if (rz == int.MaxValue) break;
                    }
                }
                else
                {
                    for (int regionId = 0; regionId < _regionCount; regionId++)
                    {
                        QueryRegionBox(regionId, qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ, results);
                    }
                }
            }

            if (_octreeNodeCount > 0)
            {
                QueryOutlierOctreeBox(qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ, results);
            }

            QueryOutlierOverflowBox(qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ, results);
            QueryNonStandardBox(qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ, results);
        }
    }

    public void QuerySweptEnvelope(
        Vector3 origin,
        Vector3 velocity,
        float lookAheadSeconds,
        float baseRadius,
        float verticalPad,
        List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z)
            || !float.IsFinite(baseRadius) || baseRadius < 0f
            || !float.IsFinite(verticalPad) || verticalPad < 0f)
        {
            return;
        }

        float dt = float.IsFinite(lookAheadSeconds) && lookAheadSeconds > 0f ? lookAheadSeconds : 0f;
        float endX = origin.X;
        float endY = origin.Y;
        float endZ = origin.Z;
        if (dt > 0f && float.IsFinite(velocity.X) && float.IsFinite(velocity.Y) && float.IsFinite(velocity.Z))
        {
            float tx = origin.X + velocity.X * dt;
            float ty = origin.Y + velocity.Y * dt;
            float tz = origin.Z + velocity.Z * dt;
            if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz))
            {
                endX = tx;
                endY = ty;
                endZ = tz;
            }
        }

        lock (_sync)
        {
            if (_itemCount == 0)
            {
                return;
            }

            float qMinX = MathF.Min(origin.X, endX) - baseRadius;
            float qMaxX = MathF.Max(origin.X, endX) + baseRadius;
            float qMinY = MathF.Min(origin.Y, endY) - verticalPad;
            float qMaxY = MathF.Max(origin.Y, endY) + verticalPad;
            float qMinZ = MathF.Min(origin.Z, endZ) - baseRadius;
            float qMaxZ = MathF.Max(origin.Z, endZ) + baseRadius;
            float radiusSq = baseRadius * baseRadius;

            if (_activeRegionCount > 0)
            {
                double padX = _gridMaxHalfExtentX + 1e-4;
                double padZ = _gridMaxHalfExtentZ + 1e-4;
                int x0 = FloorToRegionCoord((double)qMinX - padX, _invRegionSize);
                int x1 = FloorToRegionCoord((double)qMaxX + padX, _invRegionSize);
                int z0 = FloorToRegionCoord((double)qMinZ - padZ, _invRegionSize);
                int z1 = FloorToRegionCoord((double)qMaxZ + padZ, _invRegionSize);

                double spanX = (double)x1 - x0 + 1.0;
                double spanZ = (double)z1 - z0 + 1.0;
                if (spanX * spanZ <= (double)_regionCount * 4.0)
                {
                    for (int rz = z0; rz <= z1; rz++)
                    {
                        for (int rx = x0; rx <= x1; rx++)
                        {
                            if (!TryGetRegionId(new Scene3DRegionKey(rx, rz), out int regionId))
                            {
                                if (rx == int.MaxValue) break;
                                continue;
                            }

                            if (!RegionCanHitSwept(regionId, origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY))
                            {
                                if (rx == int.MaxValue) break;
                                continue;
                            }

                            QueryRegionSwept(regionId, origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY, results);
                            if (rx == int.MaxValue) break;
                        }
                        if (rz == int.MaxValue) break;
                    }
                }
                else
                {
                    for (int regionId = 0; regionId < _regionCount; regionId++)
                    {
                        if (!RegionCanHitSwept(regionId, origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY))
                        {
                            continue;
                        }

                        QueryRegionSwept(regionId, origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY, results);
                    }
                }
            }

            if (_octreeNodeCount > 0)
            {
                QueryOutlierOctreeSwept(origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY, results);
            }

            QueryOutlierOverflowSwept(origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY, results);
            QueryNonStandardSwept(origin.X, origin.Z, endX, endZ, radiusSq, qMinY, qMaxY, results);
        }
    }

    public void CollectRegionKeysInBounds(Vector3 min, Vector3 max, HashSet<Scene3DRegionKey> regionKeys)
    {
        ArgumentNullException.ThrowIfNull(regionKeys);
        if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(min.Z)
            || !float.IsFinite(max.X) || !float.IsFinite(max.Y) || !float.IsFinite(max.Z)
            || min.X > max.X || min.Y > max.Y || min.Z > max.Z)
        {
            return;
        }

        int x0 = FloorToRegionCoord(min.X, _invRegionSize);
        int x1 = FloorToRegionCoord(max.X, _invRegionSize);
        int z0 = FloorToRegionCoord(min.Z, _invRegionSize);
        int z1 = FloorToRegionCoord(max.Z, _invRegionSize);

        lock (_sync)
        {
            double spanX = (double)x1 - x0 + 1.0;
            double spanZ = (double)z1 - z0 + 1.0;
            if (spanX * spanZ > Math.Max(4096.0, (double)_regionCount * 4.0))
            {
                for (int r = 0; r < _regionCount; r++)
                {
                    if (_regionLiveCounts[r] <= 0) continue;
                    var key = _regionKeys[r];
                    if (key.X >= x0 && key.X <= x1 && key.Z >= z0 && key.Z <= z1)
                    {
                        regionKeys.Add(key);
                    }
                }
                return;
            }
        }

        for (int rz = z0; rz <= z1; rz++)
        {
            for (int rx = x0; rx <= x1; rx++)
            {
                regionKeys.Add(new Scene3DRegionKey(rx, rz));
                if (rx == int.MaxValue) break;
            }
            if (rz == int.MaxValue) break;
        }
    }

    public void CollectRegionKeysInSweptEnvelope(
        Vector3 origin,
        Vector3 velocity,
        float lookAheadSeconds,
        float baseRadius,
        HashSet<Scene3DRegionKey> regionKeys)
    {
        ArgumentNullException.ThrowIfNull(regionKeys);
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Z)
            || !float.IsFinite(baseRadius) || baseRadius < 0f)
        {
            return;
        }

        float dt = float.IsFinite(lookAheadSeconds) && lookAheadSeconds > 0f ? lookAheadSeconds : 0f;
        float endX = origin.X;
        float endZ = origin.Z;
        if (dt > 0f && float.IsFinite(velocity.X) && float.IsFinite(velocity.Z))
        {
            float tx = origin.X + velocity.X * dt;
            float tz = origin.Z + velocity.Z * dt;
            if (float.IsFinite(tx) && float.IsFinite(tz))
            {
                endX = tx;
                endZ = tz;
            }
        }

        float qMinX = MathF.Min(origin.X, endX) - baseRadius;
        float qMaxX = MathF.Max(origin.X, endX) + baseRadius;
        float qMinZ = MathF.Min(origin.Z, endZ) - baseRadius;
        float qMaxZ = MathF.Max(origin.Z, endZ) + baseRadius;
        float radiusSq = baseRadius * baseRadius;

        int x0 = FloorToRegionCoord(qMinX, _invRegionSize);
        int x1 = FloorToRegionCoord(qMaxX, _invRegionSize);
        int z0 = FloorToRegionCoord(qMinZ, _invRegionSize);
        int z1 = FloorToRegionCoord(qMaxZ, _invRegionSize);

        lock (_sync)
        {
            double spanX = (double)x1 - x0 + 1.0;
            double spanZ = (double)z1 - z0 + 1.0;
            if (spanX * spanZ > Math.Max(4096.0, (double)_regionCount * 4.0))
            {
                for (int r = 0; r < _regionCount; r++)
                {
                    if (_regionLiveCounts[r] <= 0) continue;
                    var key = _regionKeys[r];
                    if (key.X < x0 || key.X > x1 || key.Z < z0 || key.Z > z1) continue;
                    float cellMinX = key.X * _regionSize;
                    float cellMaxX = (key.X + 1L) * _regionSize;
                    float cellMinZ = key.Z * _regionSize;
                    float cellMaxZ = (key.Z + 1L) * _regionSize;
                    if (Segment2DIntersectsRect2DExpanded(origin.X, origin.Z, endX, endZ, cellMinX, cellMinZ, cellMaxX, cellMaxZ, radiusSq))
                    {
                        regionKeys.Add(key);
                    }
                }
                return;
            }
        }

        for (int rz = z0; rz <= z1; rz++)
        {
            float cellMinZ = rz * _regionSize;
            float cellMaxZ = (rz + 1L) * _regionSize;
            for (int rx = x0; rx <= x1; rx++)
            {
                float cellMinX = rx * _regionSize;
                float cellMaxX = (rx + 1L) * _regionSize;
                if (Segment2DIntersectsRect2DExpanded(origin.X, origin.Z, endX, endZ, cellMinX, cellMinZ, cellMaxX, cellMaxZ, radiusSq))
                {
                    regionKeys.Add(new Scene3DRegionKey(rx, rz));
                }
                if (rx == int.MaxValue) break;
            }
            if (rz == int.MaxValue) break;
        }
    }

    public void GetRegionItems(Scene3DRegionKey regionKey, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        lock (_sync)
        {
            if (!TryGetRegionId(regionKey, out int regionId) || _regionLiveCounts[regionId] <= 0)
            {
                return;
            }

            int start = _regionOffsets[regionId];
            int end = _regionOffsets[regionId + 1];
            for (int i = start; i < end; i++)
            {
                int slot = _regionItems[i];
                if (slot >= 0)
                {
                    results.Add(ToExternalId(slot));
                }
            }

            if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
            {
                for (int i = 0; i < overflow.Count; i++)
                {
                    results.Add(ToExternalId(overflow[i]));
                }
            }
        }
    }

    public bool GetRegionBounds(Scene3DRegionKey regionKey, out Vector3 min, out Vector3 max, out int itemCount)
    {
        lock (_sync)
        {
            if (!TryGetRegionId(regionKey, out int regionId) || _regionLiveCounts[regionId] <= 0)
            {
                min = default;
                max = default;
                itemCount = 0;
                return false;
            }

            EnsureRegionBoundsValid(regionId);
            min = new Vector3(_regionMinX[regionId], _regionMinY[regionId], _regionMinZ[regionId]);
            max = new Vector3(_regionMaxX[regionId], _regionMaxY[regionId], _regionMaxZ[regionId]);
            itemCount = _regionLiveCounts[regionId];
            return true;
        }
    }

    public IEnumerable<Scene3DRegionKey> EnumerateRegions()
    {
        Scene3DRegionKey[] snapshot;
        lock (_sync)
        {
            if (_activeRegionCount <= 0)
            {
                return Array.Empty<Scene3DRegionKey>();
            }

            snapshot = new Scene3DRegionKey[_activeRegionCount];
            int write = 0;
            for (int regionId = 0; regionId < _regionCount; regionId++)
            {
                if (_regionLiveCounts[regionId] > 0)
                {
                    snapshot[write++] = _regionKeys[regionId];
                }
            }
        }

        return snapshot;
    }

    public Scene3DFlatLbvh? GetOrBuildRegionLbvh(Scene3DRegionKey regionKey)
    {
        int regionId;
        long capturedBuildEpoch;
        long capturedVersion;
        int write;
        float[] bvhMinX;
        float[] bvhMinY;
        float[] bvhMinZ;
        float[] bvhMaxX;
        float[] bvhMaxY;
        float[] bvhMaxZ;
        uint[] flags;
        int[] ids;

        lock (_sync)
        {
            if (!TryGetRegionId(regionKey, out regionId) || _regionLiveCounts[regionId] <= 0)
            {
                return null;
            }

            if (_regionLbvhs == null)
            {
                _regionLbvhs = new Scene3DFlatLbvh?[_regionKeys.Length];
            }
            else if (_regionLbvhs.Length <= regionId)
            {
                Array.Resize(ref _regionLbvhs, _regionKeys.Length);
            }

            var existing = _regionLbvhs[regionId];
            if (existing != null)
            {
                return existing;
            }

            capturedBuildEpoch = _buildEpoch;
            capturedVersion = (uint)regionId < (uint)_regionVersions.Length ? _regionVersions[regionId] : 0L;
            int count = _regionLiveCounts[regionId];
            bvhMinX = new float[count];
            bvhMinY = new float[count];
            bvhMinZ = new float[count];
            bvhMaxX = new float[count];
            bvhMaxY = new float[count];
            bvhMaxZ = new float[count];
            flags = new uint[count];
            ids = new int[count];

            write = 0;
            int start = _regionOffsets[regionId];
            int end = _regionOffsets[regionId + 1];
            for (int i = start; i < end; i++)
            {
                int slot = _regionItems[i];
                if (slot < 0) continue;
                WriteRegionLbvhEntry(slot, write, bvhMinX, bvhMinY, bvhMinZ, bvhMaxX, bvhMaxY, bvhMaxZ, flags, ids);
                write++;
            }

            if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
            {
                for (int i = 0; i < overflow.Count; i++)
                {
                    WriteRegionLbvhEntry(overflow[i], write, bvhMinX, bvhMinY, bvhMinZ, bvhMaxX, bvhMaxY, bvhMaxZ, flags, ids);
                    write++;
                }
            }

            if (write == 0)
            {
                return null;
            }
        }

        var built = Scene3DFlatLbvh.BuildFromSoA(
            write,
            bvhMinX,
            bvhMinY,
            bvhMinZ,
            bvhMaxX,
            bvhMaxY,
            bvhMaxZ,
            flags,
            ids);

        lock (_sync)
        {
            if (_buildEpoch == capturedBuildEpoch
                && (uint)regionId < (uint)_regionCount
                && _regionLiveCounts[regionId] > 0
                && _regionKeys[regionId] == regionKey
                && (uint)regionId < (uint)_regionVersions.Length
                && _regionVersions[regionId] == capturedVersion)
            {
                if (_regionLbvhs == null)
                {
                    _regionLbvhs = new Scene3DFlatLbvh?[_regionKeys.Length];
                }
                else if (_regionLbvhs.Length <= regionId)
                {
                    Array.Resize(ref _regionLbvhs, _regionKeys.Length);
                }

                return _regionLbvhs[regionId] ??= built;
            }
        }

        return built;
    }

    private void WriteRegionLbvhEntry(
        int slot,
        int write,
        float[] bvhMinX,
        float[] bvhMinY,
        float[] bvhMinZ,
        float[] bvhMaxX,
        float[] bvhMaxY,
        float[] bvhMaxZ,
        uint[] flags,
        int[] ids)
    {
        float x0 = _itemMinX[slot];
        float y0 = _itemMinY[slot];
        float z0 = _itemMinZ[slot];
        float x1 = _itemMaxX[slot];
        float y1 = _itemMaxY[slot];
        float z1 = _itemMaxZ[slot];
        bvhMinX[write] = x0;
        bvhMinY[write] = y0;
        bvhMinZ[write] = z0;
        bvhMaxX[write] = x1;
        bvhMaxY[write] = y1;
        bvhMaxZ[write] = z1;
        bool nonStd = !Scene3DFlatLbvh.IsStandardFiniteAabb(x0, y0, z0, x1, y1, z1);
        flags[write] = Scene3DCullingAccelerator.FlagIsActive
            | Scene3DCullingAccelerator.FlagCastShadows
            | Scene3DCullingAccelerator.FlagHasMesh
            | (nonStd ? Scene3DCullingAccelerator.FlagNonStandardBounds : 0u);
        ids[write] = ToExternalId(slot);
    }

    private void ResetState()
    {
        _itemCount = 0;
        _regionCount = 0;
        _activeRegionCount = 0;
        _outlierCount = 0;
        _gridMaxHalfExtentX = 0f;
        _gridMaxHalfExtentZ = 0f;
        _regionTableMask = 0;
        _regionTableKeys = Array.Empty<Scene3DRegionKey>();
        _regionTableValues = Array.Empty<int>();
        _regionKeys = Array.Empty<Scene3DRegionKey>();
        _regionOffsets = Array.Empty<int>();
        _regionItems = Array.Empty<int>();
        _regionLiveCounts = Array.Empty<int>();
        _regionMinX = Array.Empty<float>();
        _regionMinY = Array.Empty<float>();
        _regionMinZ = Array.Empty<float>();
        _regionMaxX = Array.Empty<float>();
        _regionMaxY = Array.Empty<float>();
        _regionMaxZ = Array.Empty<float>();
        _regionBoundsDirty = Array.Empty<bool>();
        _regionLbvhs = null;
        _regionOverflow = null;
        _itemOverflowIndex = null;
        _outlierItems = Array.Empty<int>();
        _octreeNodes = Array.Empty<LooseOctreeNode>();
        _octreeNodeCount = 0;
        _outlierOverflow = null;
        _itemOutlierOverflowIndex = null;
        _outlierOverflowMinX = float.PositiveInfinity;
        _outlierOverflowMinY = float.PositiveInfinity;
        _outlierOverflowMinZ = float.PositiveInfinity;
        _outlierOverflowMaxX = float.NegativeInfinity;
        _outlierOverflowMaxY = float.NegativeInfinity;
        _outlierOverflowMaxZ = float.NegativeInfinity;
        _outlierOverflowBoundsDirty = false;
        _nonStandardItems = Array.Empty<int>();
        _nonStandardOverflow = null;
        _externalIds = null;
        _externalToSlot = null;
        _buildEpoch++;
        _regionVersions = Array.Empty<long>();
    }

    private void AllocateItemArrays(int count)
    {
        _itemCount = count;
        _itemMinX = new float[count];
        _itemMinY = new float[count];
        _itemMinZ = new float[count];
        _itemMaxX = new float[count];
        _itemMaxY = new float[count];
        _itemMaxZ = new float[count];
        _itemRegionId = new int[count];
        _itemRegionSlot = new int[count];
    }

    private void BuildCore(int count)
    {
        int initialRegionCap = Math.Max(16, (int)Math.Min(1024L, Math.Max(16L, count / 16L)));
        int initialTableCap = NextPowerOfTwo(initialRegionCap * 2);
        _regionTableKeys = new Scene3DRegionKey[initialTableCap];
        _regionTableValues = new int[initialTableCap];
        Array.Fill(_regionTableValues, -1);
        _regionTableMask = initialTableCap - 1;

        _regionKeys = new Scene3DRegionKey[initialRegionCap];
        _regionLiveCounts = new int[initialRegionCap];
        _regionMinX = new float[initialRegionCap];
        _regionMinY = new float[initialRegionCap];
        _regionMinZ = new float[initialRegionCap];
        _regionMaxX = new float[initialRegionCap];
        _regionMaxY = new float[initialRegionCap];
        _regionMaxZ = new float[initialRegionCap];
        _regionBoundsDirty = new bool[initialRegionCap];
        _regionVersions = new long[initialRegionCap];

        int gridItemCount = 0;
        int outlierCount = 0;
        List<int>? nonStandardList = null;

        for (int s = 0; s < count; s++)
        {
            float mnX = _itemMinX[s];
            float mnY = _itemMinY[s];
            float mnZ = _itemMinZ[s];
            float mxX = _itemMaxX[s];
            float mxY = _itemMaxY[s];
            float mxZ = _itemMaxZ[s];

            if (!IsStandardFiniteBounds(mnX, mnY, mnZ, mxX, mxY, mxZ, out float cx, out _, out float cz))
            {
                _itemRegionId[s] = LocationNonStandard;
                _itemRegionSlot[s] = LocationNonStandard;
                (nonStandardList ??= new List<int>(4)).Add(s);
                continue;
            }

            if (IsOutlierExtent(mnX, mnY, mnZ, mxX, mxY, mxZ))
            {
                _itemRegionId[s] = LocationOutlier;
                _itemRegionSlot[s] = LocationOutlier;
                outlierCount++;
                continue;
            }

            float hx = (mxX - mnX) * 0.5f;
            float hz = (mxZ - mnZ) * 0.5f;
            if (hx > _gridMaxHalfExtentX) _gridMaxHalfExtentX = hx;
            if (hz > _gridMaxHalfExtentZ) _gridMaxHalfExtentZ = hz;

            var key = new Scene3DRegionKey(FloorToRegionCoord(cx, _invRegionSize), FloorToRegionCoord(cz, _invRegionSize));
            int regionId = FindOrAddRegion(key);
            _itemRegionId[s] = regionId;
            if (_regionLiveCounts[regionId] == 0)
            {
                _regionMinX[regionId] = mnX;
                _regionMinY[regionId] = mnY;
                _regionMinZ[regionId] = mnZ;
                _regionMaxX[regionId] = mxX;
                _regionMaxY[regionId] = mxY;
                _regionMaxZ[regionId] = mxZ;
            }
            else
            {
                if (mnX < _regionMinX[regionId]) _regionMinX[regionId] = mnX;
                if (mnY < _regionMinY[regionId]) _regionMinY[regionId] = mnY;
                if (mnZ < _regionMinZ[regionId]) _regionMinZ[regionId] = mnZ;
                if (mxX > _regionMaxX[regionId]) _regionMaxX[regionId] = mxX;
                if (mxY > _regionMaxY[regionId]) _regionMaxY[regionId] = mxY;
                if (mxZ > _regionMaxZ[regionId]) _regionMaxZ[regionId] = mxZ;
            }

            _regionLiveCounts[regionId]++;
            gridItemCount++;
        }

        _activeRegionCount = _regionCount;
        _outlierCount = outlierCount;
        _nonStandardItems = nonStandardList != null ? nonStandardList.ToArray() : Array.Empty<int>();

        _regionOffsets = new int[_regionKeys.Length + 1];
        int running = 0;
        for (int r = 0; r < _regionCount; r++)
        {
            _regionOffsets[r] = running;
            running += _regionLiveCounts[r];
        }
        for (int r = _regionCount; r < _regionOffsets.Length; r++)
        {
            _regionOffsets[r] = running;
        }

        _regionItems = gridItemCount > 0 ? new int[gridItemCount] : Array.Empty<int>();
        _outlierItems = outlierCount > 0 ? new int[outlierCount] : Array.Empty<int>();

        var cursors = _regionCount > 0 ? ArrayPool<int>.Shared.Rent(_regionCount) : null;
        try
        {
            if (cursors != null)
            {
                Array.Copy(_regionOffsets, 0, cursors, 0, _regionCount);
            }

            int outlierCursor = 0;
            for (int s = 0; s < count; s++)
            {
                int loc = _itemRegionId[s];
                if (loc >= 0)
                {
                    int dst = cursors![loc]++;
                    _regionItems[dst] = s;
                    _itemRegionSlot[s] = dst;
                }
                else if (loc == LocationOutlier)
                {
                    _outlierItems[outlierCursor++] = s;
                }
            }
        }
        finally
        {
            if (cursors != null)
            {
                ArrayPool<int>.Shared.Return(cursors, clearArray: false);
            }
        }

        if (outlierCount > 0)
        {
            BuildOutlierLooseOctree(outlierCount);
        }
    }

    private void BuildOutlierLooseOctree(int outlierCount)
    {
        float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
        float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
        for (int i = 0; i < outlierCount; i++)
        {
            int s = _outlierItems[i];
            float cx = (_itemMinX[s] + _itemMaxX[s]) * 0.5f;
            float cy = (_itemMinY[s] + _itemMaxY[s]) * 0.5f;
            float cz = (_itemMinZ[s] + _itemMaxZ[s]) * 0.5f;
            if (cx < mnX) mnX = cx;
            if (cy < mnY) mnY = cy;
            if (cz < mnZ) mnZ = cz;
            if (cx > mxX) mxX = cx;
            if (cy > mxY) mxY = cy;
            if (cz > mxZ) mxZ = cz;
        }

        float rootCx = (mnX + mxX) * 0.5f;
        float rootCy = (mnY + mxY) * 0.5f;
        float rootCz = (mnZ + mxZ) * 0.5f;
        float span = MathF.Max(mxX - mnX, MathF.Max(mxY - mnY, mxZ - mnZ));
        float rootHalf = MathF.Max(_regionSize, span * 0.5f);
        if (!float.IsFinite(rootCx) || !float.IsFinite(rootCy) || !float.IsFinite(rootCz) || !float.IsFinite(rootHalf))
        {
            rootCx = 0f;
            rootCy = 0f;
            rootCz = 0f;
            rootHalf = _regionSize;
        }

        _octreeNodes = new LooseOctreeNode[Math.Max(16, Math.Min(outlierCount * 2, 1024))];
        _octreeNodeCount = 1;
        BuildLooseOctreeNodeInto(0, 0, outlierCount, rootCx, rootCy, rootCz, rootHalf);
    }

    private void BuildLooseOctreeNodeInto(int nodeIdx, int first, int count, float cx, float cy, float cz, float halfSize)
    {
        float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
        float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
        int end = first + count;
        for (int i = first; i < end; i++)
        {
            int s = _outlierItems[i];
            if (_itemMinX[s] < mnX) mnX = _itemMinX[s];
            if (_itemMinY[s] < mnY) mnY = _itemMinY[s];
            if (_itemMinZ[s] < mnZ) mnZ = _itemMinZ[s];
            if (_itemMaxX[s] > mxX) mxX = _itemMaxX[s];
            if (_itemMaxY[s] > mxY) mxY = _itemMaxY[s];
            if (_itemMaxZ[s] > mxZ) mxZ = _itemMaxZ[s];
        }

        float childHalf = halfSize * 0.5f;
        bool canSubdivide = count > LooseOctreeLeafThreshold
            && halfSize > _regionSize
            && childHalf < halfSize;

        if (!canSubdivide)
        {
            _octreeNodes[nodeIdx] = new LooseOctreeNode
            {
                CenterX = cx,
                CenterY = cy,
                CenterZ = cz,
                HalfSize = halfSize,
                MinX = mnX,
                MinY = mnY,
                MinZ = mnZ,
                MaxX = mxX,
                MaxY = mxY,
                MaxZ = mxZ,
                ChildStart = -1,
                FirstItem = first,
                ItemCount = count
            };
            return;
        }

        Span<int> childCounts = stackalloc int[8];
        childCounts.Clear();
        int stayCount = 0;

        var octants = ArrayPool<int>.Shared.Rent(count);
        var tempItems = ArrayPool<int>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int s = _outlierItems[first + i];
                float extX = _itemMaxX[s] - _itemMinX[s];
                float extY = _itemMaxY[s] - _itemMinY[s];
                float extZ = _itemMaxZ[s] - _itemMinZ[s];
                float maxExt = MathF.Max(extX, MathF.Max(extY, extZ));
                if (maxExt > childHalf)
                {
                    octants[i] = 8;
                    stayCount++;
                }
                else
                {
                    float ix = (_itemMinX[s] + _itemMaxX[s]) * 0.5f;
                    float iy = (_itemMinY[s] + _itemMaxY[s]) * 0.5f;
                    float iz = (_itemMinZ[s] + _itemMaxZ[s]) * 0.5f;
                    int oct = (ix >= cx ? 1 : 0) | (iy >= cy ? 2 : 0) | (iz >= cz ? 4 : 0);
                    octants[i] = oct;
                    childCounts[oct]++;
                }
            }

            if (stayCount == count)
            {
                _octreeNodes[nodeIdx] = new LooseOctreeNode
                {
                    CenterX = cx,
                    CenterY = cy,
                    CenterZ = cz,
                    HalfSize = halfSize,
                    MinX = mnX,
                    MinY = mnY,
                    MinZ = mnZ,
                    MaxX = mxX,
                    MaxY = mxY,
                    MaxZ = mxZ,
                    ChildStart = -1,
                    FirstItem = first,
                    ItemCount = count
                };
                return;
            }

            Span<int> cursors = stackalloc int[9];
            int running = 0;
            for (int o = 0; o < 8; o++)
            {
                cursors[o] = running;
                running += childCounts[o];
            }
            cursors[8] = running;

            for (int i = 0; i < count; i++)
            {
                tempItems[cursors[octants[i]]++] = _outlierItems[first + i];
            }
            Array.Copy(tempItems, 0, _outlierItems, first, count);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(octants, clearArray: false);
            ArrayPool<int>.Shared.Return(tempItems, clearArray: false);
        }

        int childStart = _octreeNodeCount;
        int needed = childStart + 8;
        if (needed > _octreeNodes.Length)
        {
            int newCap = Math.Max(needed, _octreeNodes.Length * 2);
            Array.Resize(ref _octreeNodes, newCap);
        }
        _octreeNodeCount = needed;

        int childCursor = first;
        for (int o = 0; o < 8; o++)
        {
            int cCount = childCounts[o];
            int childIdx = childStart + o;
            if (cCount == 0)
            {
                _octreeNodes[childIdx] = new LooseOctreeNode { ChildStart = -1, FirstItem = 0, ItemCount = 0 };
                continue;
            }

            float ccx = cx + ((o & 1) != 0 ? childHalf * 0.5f : -childHalf * 0.5f);
            float ccy = cy + ((o & 2) != 0 ? childHalf * 0.5f : -childHalf * 0.5f);
            float ccz = cz + ((o & 4) != 0 ? childHalf * 0.5f : -childHalf * 0.5f);
            BuildLooseOctreeNodeInto(childIdx, childCursor, cCount, ccx, ccy, ccz, childHalf);
            childCursor += cCount;
        }

        _octreeNodes[nodeIdx] = new LooseOctreeNode
        {
            CenterX = cx,
            CenterY = cy,
            CenterZ = cz,
            HalfSize = halfSize,
            MinX = mnX,
            MinY = mnY,
            MinZ = mnZ,
            MaxX = mxX,
            MaxY = mxY,
            MaxZ = mxZ,
            ChildStart = childStart,
            FirstItem = childCursor,
            ItemCount = stayCount
        };
    }

    private void QueryRegionSphere(int regionId, float cx, float cy, float cz, float rSq, List<int> results)
    {
        if (_regionLiveCounts[regionId] <= 0)
        {
            return;
        }

        EnsureRegionBoundsValid(regionId);
        if (!IntersectsSphereSq(_regionMinX[regionId], _regionMinY[regionId], _regionMinZ[regionId], _regionMaxX[regionId], _regionMaxY[regionId], _regionMaxZ[regionId], cx, cy, cz, rSq))
        {
            return;
        }

        int start = _regionOffsets[regionId];
        int end = _regionOffsets[regionId + 1];
        for (int i = start; i < end; i++)
        {
            int slot = _regionItems[i];
            if (slot >= 0 && IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
        {
            for (int i = 0; i < overflow.Count; i++)
            {
                int slot = overflow[i];
                if (IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private void QueryRegionBox(int regionId, float qMinX, float qMinY, float qMinZ, float qMaxX, float qMaxY, float qMaxZ, List<int> results)
    {
        if (_regionLiveCounts[regionId] <= 0)
        {
            return;
        }

        EnsureRegionBoundsValid(regionId);
        if (!IntersectsBox(_regionMinX[regionId], _regionMinY[regionId], _regionMinZ[regionId], _regionMaxX[regionId], _regionMaxY[regionId], _regionMaxZ[regionId], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
        {
            return;
        }

        int start = _regionOffsets[regionId];
        int end = _regionOffsets[regionId + 1];
        for (int i = start; i < end; i++)
        {
            int slot = _regionItems[i];
            if (slot >= 0 && IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
        {
            for (int i = 0; i < overflow.Count; i++)
            {
                int slot = overflow[i];
                if (IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private bool RegionCanHitSwept(int regionId, float ax, float az, float bx, float bz, float radiusSq, float minY, float maxY)
    {
        if (_regionLiveCounts[regionId] <= 0)
        {
            return false;
        }

        EnsureRegionBoundsValid(regionId);
        return _regionMaxY[regionId] >= minY
            && _regionMinY[regionId] <= maxY
            && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _regionMinX[regionId], _regionMinZ[regionId], _regionMaxX[regionId], _regionMaxZ[regionId], radiusSq);
    }

    private void QueryRegionSwept(int regionId, float ax, float az, float bx, float bz, float radiusSq, float minY, float maxY, List<int> results)
    {
        int start = _regionOffsets[regionId];
        int end = _regionOffsets[regionId + 1];
        for (int i = start; i < end; i++)
        {
            int slot = _regionItems[i];
            if (slot >= 0
                && _itemMaxY[slot] >= minY
                && _itemMinY[slot] <= maxY
                && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
        {
            for (int i = 0; i < overflow.Count; i++)
            {
                int slot = overflow[i];
                if (_itemMaxY[slot] >= minY
                    && _itemMinY[slot] <= maxY
                    && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private void QueryOutlierOctreeSphere(float cx, float cy, float cz, float rSq, List<int> results)
    {
        Span<int> stack = stackalloc int[128];
        int[]? pooled = null;
        int sp = 0;
        stack[sp++] = 0;
        try
        {
            while (sp > 0)
            {
                ref readonly var node = ref _octreeNodes[stack[--sp]];
                if (!IntersectsSphereSq(node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ, cx, cy, cz, rSq))
                {
                    continue;
                }

                int end = node.FirstItem + node.ItemCount;
                for (int i = node.FirstItem; i < end; i++)
                {
                    int slot = _outlierItems[i];
                    if (slot >= 0 && IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
                    {
                        results.Add(ToExternalId(slot));
                    }
                }

                if (node.ChildStart >= 0)
                {
                    if (sp + 8 > stack.Length)
                    {
                        pooled = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooled);
                        stack = pooled;
                    }
                    for (int o = 0; o < 8; o++)
                    {
                        int cIdx = node.ChildStart + o;
                        ref readonly var child = ref _octreeNodes[cIdx];
                        if (child.ItemCount > 0 || child.ChildStart >= 0)
                        {
                            stack[sp++] = cIdx;
                        }
                    }
                }
            }
        }
        finally
        {
            if (pooled != null)
            {
                ArrayPool<int>.Shared.Return(pooled, clearArray: false);
            }
        }
    }

    private void QueryOutlierOctreeBox(float qMinX, float qMinY, float qMinZ, float qMaxX, float qMaxY, float qMaxZ, List<int> results)
    {
        Span<int> stack = stackalloc int[128];
        int[]? pooled = null;
        int sp = 0;
        stack[sp++] = 0;
        try
        {
            while (sp > 0)
            {
                ref readonly var node = ref _octreeNodes[stack[--sp]];
                if (!IntersectsBox(node.MinX, node.MinY, node.MinZ, node.MaxX, node.MaxY, node.MaxZ, qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
                {
                    continue;
                }

                int end = node.FirstItem + node.ItemCount;
                for (int i = node.FirstItem; i < end; i++)
                {
                    int slot = _outlierItems[i];
                    if (slot >= 0 && IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
                    {
                        results.Add(ToExternalId(slot));
                    }
                }

                if (node.ChildStart >= 0)
                {
                    if (sp + 8 > stack.Length)
                    {
                        pooled = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooled);
                        stack = pooled;
                    }
                    for (int o = 0; o < 8; o++)
                    {
                        int cIdx = node.ChildStart + o;
                        ref readonly var child = ref _octreeNodes[cIdx];
                        if (child.ItemCount > 0 || child.ChildStart >= 0)
                        {
                            stack[sp++] = cIdx;
                        }
                    }
                }
            }
        }
        finally
        {
            if (pooled != null)
            {
                ArrayPool<int>.Shared.Return(pooled, clearArray: false);
            }
        }
    }

    private void QueryOutlierOctreeSwept(float ax, float az, float bx, float bz, float radiusSq, float minY, float maxY, List<int> results)
    {
        Span<int> stack = stackalloc int[128];
        int[]? pooled = null;
        int sp = 0;
        stack[sp++] = 0;
        try
        {
            while (sp > 0)
            {
                ref readonly var node = ref _octreeNodes[stack[--sp]];
                if (node.MaxY < minY
                    || node.MinY > maxY
                    || !Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, node.MinX, node.MinZ, node.MaxX, node.MaxZ, radiusSq))
                {
                    continue;
                }

                int end = node.FirstItem + node.ItemCount;
                for (int i = node.FirstItem; i < end; i++)
                {
                    int slot = _outlierItems[i];
                    if (slot >= 0
                        && _itemMaxY[slot] >= minY
                        && _itemMinY[slot] <= maxY
                        && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
                    {
                        results.Add(ToExternalId(slot));
                    }
                }

                if (node.ChildStart >= 0)
                {
                    if (sp + 8 > stack.Length)
                    {
                        pooled = Scene3DFlatLbvh.GrowTraversalStack(stack, sp, pooled);
                        stack = pooled;
                    }
                    for (int o = 0; o < 8; o++)
                    {
                        int cIdx = node.ChildStart + o;
                        ref readonly var child = ref _octreeNodes[cIdx];
                        if (child.ItemCount > 0 || child.ChildStart >= 0)
                        {
                            stack[sp++] = cIdx;
                        }
                    }
                }
            }
        }
        finally
        {
            if (pooled != null)
            {
                ArrayPool<int>.Shared.Return(pooled, clearArray: false);
            }
        }
    }

    private void QueryOutlierOverflowSphere(float cx, float cy, float cz, float rSq, List<int> results)
    {
        if (_outlierOverflow == null || _outlierOverflow.Count == 0)
        {
            return;
        }

        EnsureOutlierOverflowBoundsValid();
        if (!IntersectsSphereSq(_outlierOverflowMinX, _outlierOverflowMinY, _outlierOverflowMinZ, _outlierOverflowMaxX, _outlierOverflowMaxY, _outlierOverflowMaxZ, cx, cy, cz, rSq))
        {
            return;
        }

        for (int i = 0; i < _outlierOverflow.Count; i++)
        {
            int slot = _outlierOverflow[i];
            if (IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
            {
                results.Add(ToExternalId(slot));
            }
        }
    }

    private void QueryOutlierOverflowBox(float qMinX, float qMinY, float qMinZ, float qMaxX, float qMaxY, float qMaxZ, List<int> results)
    {
        if (_outlierOverflow == null || _outlierOverflow.Count == 0)
        {
            return;
        }

        EnsureOutlierOverflowBoundsValid();
        if (!IntersectsBox(_outlierOverflowMinX, _outlierOverflowMinY, _outlierOverflowMinZ, _outlierOverflowMaxX, _outlierOverflowMaxY, _outlierOverflowMaxZ, qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
        {
            return;
        }

        for (int i = 0; i < _outlierOverflow.Count; i++)
        {
            int slot = _outlierOverflow[i];
            if (IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
            {
                results.Add(ToExternalId(slot));
            }
        }
    }

    private void QueryOutlierOverflowSwept(float ax, float az, float bx, float bz, float radiusSq, float minY, float maxY, List<int> results)
    {
        if (_outlierOverflow == null || _outlierOverflow.Count == 0)
        {
            return;
        }

        EnsureOutlierOverflowBoundsValid();
        if (_outlierOverflowMaxY < minY
            || _outlierOverflowMinY > maxY
            || !Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _outlierOverflowMinX, _outlierOverflowMinZ, _outlierOverflowMaxX, _outlierOverflowMaxZ, radiusSq))
        {
            return;
        }

        for (int i = 0; i < _outlierOverflow.Count; i++)
        {
            int slot = _outlierOverflow[i];
            if (_itemMaxY[slot] >= minY
                && _itemMinY[slot] <= maxY
                && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
            {
                results.Add(ToExternalId(slot));
            }
        }
    }

    private void QueryNonStandardSphere(float cx, float cy, float cz, float rSq, List<int> results)
    {
        for (int i = 0; i < _nonStandardItems.Length; i++)
        {
            int slot = _nonStandardItems[i];
            if (slot >= 0 && IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_nonStandardOverflow != null)
        {
            for (int i = 0; i < _nonStandardOverflow.Count; i++)
            {
                int slot = _nonStandardOverflow[i];
                if (IntersectsSphereSq(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], cx, cy, cz, rSq))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private void QueryNonStandardBox(float qMinX, float qMinY, float qMinZ, float qMaxX, float qMaxY, float qMaxZ, List<int> results)
    {
        for (int i = 0; i < _nonStandardItems.Length; i++)
        {
            int slot = _nonStandardItems[i];
            if (slot >= 0 && IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_nonStandardOverflow != null)
        {
            for (int i = 0; i < _nonStandardOverflow.Count; i++)
            {
                int slot = _nonStandardOverflow[i];
                if (IntersectsBox(_itemMinX[slot], _itemMinY[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxY[slot], _itemMaxZ[slot], qMinX, qMinY, qMinZ, qMaxX, qMaxY, qMaxZ))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private void QueryNonStandardSwept(float ax, float az, float bx, float bz, float radiusSq, float minY, float maxY, List<int> results)
    {
        for (int i = 0; i < _nonStandardItems.Length; i++)
        {
            int slot = _nonStandardItems[i];
            if (slot >= 0
                && _itemMaxY[slot] >= minY
                && _itemMinY[slot] <= maxY
                && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
            {
                results.Add(ToExternalId(slot));
            }
        }

        if (_nonStandardOverflow != null)
        {
            for (int i = 0; i < _nonStandardOverflow.Count; i++)
            {
                int slot = _nonStandardOverflow[i];
                if (_itemMaxY[slot] >= minY
                    && _itemMinY[slot] <= maxY
                    && Segment2DIntersectsRect2DExpanded(ax, az, bx, bz, _itemMinX[slot], _itemMinZ[slot], _itemMaxX[slot], _itemMaxZ[slot], radiusSq))
                {
                    results.Add(ToExternalId(slot));
                }
            }
        }
    }

    private bool TryResolveInternalSlot(int itemIndex, out int slot)
    {
        if (_externalIds == null)
        {
            if ((uint)itemIndex < (uint)_itemCount)
            {
                slot = itemIndex;
                return true;
            }
            slot = -1;
            return false;
        }

        var map = Volatile.Read(ref _externalToSlot);
        if (map == null)
        {
            var built = new Dictionary<int, int>(_itemCount);
            for (int i = 0; i < _itemCount; i++)
            {
                built[_externalIds[i]] = i;
            }
            map = Interlocked.CompareExchange(ref _externalToSlot, built, null) ?? built;
        }

        return map.TryGetValue(itemIndex, out slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ToExternalId(int slot) => _externalIds != null ? _externalIds[slot] : slot;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetRegionId(Scene3DRegionKey key, out int regionId)
    {
        if (_regionCount == 0)
        {
            regionId = -1;
            return false;
        }

        int idx = HashRegionKey(key) & _regionTableMask;
        while (true)
        {
            int val = _regionTableValues[idx];
            if (val < 0)
            {
                regionId = -1;
                return false;
            }
            if (_regionTableKeys[idx] == key)
            {
                regionId = val;
                return true;
            }
            idx = (idx + 1) & _regionTableMask;
        }
    }

    private int FindOrAddRegion(Scene3DRegionKey key)
    {
        int idx = HashRegionKey(key) & _regionTableMask;
        while (true)
        {
            int val = _regionTableValues[idx];
            if (val < 0)
            {
                break;
            }
            if (_regionTableKeys[idx] == key)
            {
                return val;
            }
            idx = (idx + 1) & _regionTableMask;
        }

        if ((_regionCount + 1) * 2 > _regionTableValues.Length)
        {
            GrowRegionHashTable();
            idx = HashRegionKey(key) & _regionTableMask;
            while (_regionTableValues[idx] >= 0)
            {
                idx = (idx + 1) & _regionTableMask;
            }
        }

        int regionId = _regionCount++;
        if (regionId >= _regionKeys.Length)
        {
            int newCap = Math.Max(16, _regionKeys.Length * 2);
            Array.Resize(ref _regionKeys, newCap);
            Array.Resize(ref _regionLiveCounts, newCap);
            Array.Resize(ref _regionMinX, newCap);
            Array.Resize(ref _regionMinY, newCap);
            Array.Resize(ref _regionMinZ, newCap);
            Array.Resize(ref _regionMaxX, newCap);
            Array.Resize(ref _regionMaxY, newCap);
            Array.Resize(ref _regionMaxZ, newCap);
            Array.Resize(ref _regionBoundsDirty, newCap);
            Array.Resize(ref _regionVersions, newCap);
            if (_regionOffsets.Length > 0)
            {
                int prevLen = _regionOffsets.Length;
                int tailOffset = _regionOffsets[prevLen - 1];
                Array.Resize(ref _regionOffsets, newCap + 1);
                for (int i = prevLen; i < _regionOffsets.Length; i++)
                {
                    _regionOffsets[i] = tailOffset;
                }
            }
        }
        else if (_regionOffsets.Length > 0 && regionId + 1 >= _regionOffsets.Length)
        {
            int prevLen = _regionOffsets.Length;
            int tailOffset = _regionOffsets[prevLen - 1];
            Array.Resize(ref _regionOffsets, _regionKeys.Length + 1);
            for (int i = prevLen; i < _regionOffsets.Length; i++)
            {
                _regionOffsets[i] = tailOffset;
            }
        }

        _regionKeys[regionId] = key;
        _regionLiveCounts[regionId] = 0;
        _regionBoundsDirty[regionId] = false;
        _regionVersions[regionId] = 0L;
        _regionTableKeys[idx] = key;
        _regionTableValues[idx] = regionId;
        return regionId;
    }

    private void GrowRegionHashTable()
    {
        int newCap = _regionTableValues.Length == 0 ? 32 : _regionTableValues.Length * 2;
        var newKeys = new Scene3DRegionKey[newCap];
        var newVals = new int[newCap];
        Array.Fill(newVals, -1);
        int newMask = newCap - 1;

        for (int i = 0; i < _regionTableValues.Length; i++)
        {
            int val = _regionTableValues[i];
            if (val < 0) continue;
            var key = _regionTableKeys[i];
            int idx = HashRegionKey(key) & newMask;
            while (newVals[idx] >= 0)
            {
                idx = (idx + 1) & newMask;
            }
            newKeys[idx] = key;
            newVals[idx] = val;
        }

        _regionTableKeys = newKeys;
        _regionTableValues = newVals;
        _regionTableMask = newMask;
    }

    private void RemoveFromRegion(int regionId, int slot, int regionSlot)
    {
        if (regionSlot >= 0)
        {
            _regionItems[regionSlot] = -1;
        }
        else if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow) && _itemOverflowIndex != null)
        {
            int idx = _itemOverflowIndex[slot];
            int lastIdx = overflow.Count - 1;
            if ((uint)idx <= (uint)lastIdx)
            {
                if (idx != lastIdx)
                {
                    int swapped = overflow[lastIdx];
                    overflow[idx] = swapped;
                    _itemOverflowIndex[swapped] = idx;
                }
                overflow.RemoveAt(lastIdx);
            }
            _itemOverflowIndex[slot] = -1;
        }

        _regionLiveCounts[regionId]--;
        if (_regionLiveCounts[regionId] == 0)
        {
            _activeRegionCount--;
            _regionBoundsDirty[regionId] = false;
        }
        else
        {
            _regionBoundsDirty[regionId] = true;
        }

        InvalidateRegionLbvh(regionId);
    }

    private void AddToRegionOverflow(int regionId, int slot, Vector3 min, Vector3 max)
    {
        _regionOverflow ??= new Dictionary<int, List<int>>(16);
        if (_itemOverflowIndex == null)
        {
            _itemOverflowIndex = new int[_itemCount];
            Array.Fill(_itemOverflowIndex, -1);
        }

        if (!_regionOverflow.TryGetValue(regionId, out var overflow))
        {
            overflow = new List<int>(4);
            _regionOverflow[regionId] = overflow;
        }

        _itemOverflowIndex[slot] = overflow.Count;
        _itemRegionSlot[slot] = LocationOverflow;
        overflow.Add(slot);

        bool wasEmpty = _regionLiveCounts[regionId] == 0;
        _regionLiveCounts[regionId]++;
        if (wasEmpty)
        {
            _activeRegionCount++;
            _regionMinX[regionId] = min.X;
            _regionMinY[regionId] = min.Y;
            _regionMinZ[regionId] = min.Z;
            _regionMaxX[regionId] = max.X;
            _regionMaxY[regionId] = max.Y;
            _regionMaxZ[regionId] = max.Z;
            _regionBoundsDirty[regionId] = false;
        }
        else if (!_regionBoundsDirty[regionId])
        {
            if (min.X < _regionMinX[regionId]) _regionMinX[regionId] = min.X;
            if (min.Y < _regionMinY[regionId]) _regionMinY[regionId] = min.Y;
            if (min.Z < _regionMinZ[regionId]) _regionMinZ[regionId] = min.Z;
            if (max.X > _regionMaxX[regionId]) _regionMaxX[regionId] = max.X;
            if (max.Y > _regionMaxY[regionId]) _regionMaxY[regionId] = max.Y;
            if (max.Z > _regionMaxZ[regionId]) _regionMaxZ[regionId] = max.Z;
        }
    }

    private void ExpandOrDirtyRegionBounds(
        int regionId,
        float oldMinX, float oldMinY, float oldMinZ,
        float oldMaxX, float oldMaxY, float oldMaxZ,
        Vector3 newMin, Vector3 newMax)
    {
        if (_regionBoundsDirty[regionId])
        {
            return;
        }

        if (oldMinX <= _regionMinX[regionId] && newMin.X > oldMinX
            || oldMinY <= _regionMinY[regionId] && newMin.Y > oldMinY
            || oldMinZ <= _regionMinZ[regionId] && newMin.Z > oldMinZ
            || oldMaxX >= _regionMaxX[regionId] && newMax.X < oldMaxX
            || oldMaxY >= _regionMaxY[regionId] && newMax.Y < oldMaxY
            || oldMaxZ >= _regionMaxZ[regionId] && newMax.Z < oldMaxZ)
        {
            _regionBoundsDirty[regionId] = true;
            return;
        }

        if (newMin.X < _regionMinX[regionId]) _regionMinX[regionId] = newMin.X;
        if (newMin.Y < _regionMinY[regionId]) _regionMinY[regionId] = newMin.Y;
        if (newMin.Z < _regionMinZ[regionId]) _regionMinZ[regionId] = newMin.Z;
        if (newMax.X > _regionMaxX[regionId]) _regionMaxX[regionId] = newMax.X;
        if (newMax.Y > _regionMaxY[regionId]) _regionMaxY[regionId] = newMax.Y;
        if (newMax.Z > _regionMaxZ[regionId]) _regionMaxZ[regionId] = newMax.Z;
    }

    private void EnsureRegionBoundsValid(int regionId)
    {
        if (!_regionBoundsDirty[regionId])
        {
            return;
        }

        float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
        float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
        int start = _regionOffsets[regionId];
        int end = _regionOffsets[regionId + 1];
        for (int i = start; i < end; i++)
        {
            int slot = _regionItems[i];
            if (slot < 0) continue;
            if (_itemMinX[slot] < mnX) mnX = _itemMinX[slot];
            if (_itemMinY[slot] < mnY) mnY = _itemMinY[slot];
            if (_itemMinZ[slot] < mnZ) mnZ = _itemMinZ[slot];
            if (_itemMaxX[slot] > mxX) mxX = _itemMaxX[slot];
            if (_itemMaxY[slot] > mxY) mxY = _itemMaxY[slot];
            if (_itemMaxZ[slot] > mxZ) mxZ = _itemMaxZ[slot];
        }

        if (_regionOverflow != null && _regionOverflow.TryGetValue(regionId, out var overflow))
        {
            for (int i = 0; i < overflow.Count; i++)
            {
                int slot = overflow[i];
                if (_itemMinX[slot] < mnX) mnX = _itemMinX[slot];
                if (_itemMinY[slot] < mnY) mnY = _itemMinY[slot];
                if (_itemMinZ[slot] < mnZ) mnZ = _itemMinZ[slot];
                if (_itemMaxX[slot] > mxX) mxX = _itemMaxX[slot];
                if (_itemMaxY[slot] > mxY) mxY = _itemMaxY[slot];
                if (_itemMaxZ[slot] > mxZ) mxZ = _itemMaxZ[slot];
            }
        }

        _regionMinX[regionId] = mnX;
        _regionMinY[regionId] = mnY;
        _regionMinZ[regionId] = mnZ;
        _regionMaxX[regionId] = mxX;
        _regionMaxY[regionId] = mxY;
        _regionMaxZ[regionId] = mxZ;
        _regionBoundsDirty[regionId] = false;
    }

    private void InvalidateRegionLbvh(int regionId)
    {
        if ((uint)regionId < (uint)_regionVersions.Length)
        {
            _regionVersions[regionId]++;
        }

        if (_regionLbvhs != null && (uint)regionId < (uint)_regionLbvhs.Length)
        {
            _regionLbvhs[regionId] = null;
        }
    }

    private void RemoveFromOutlierBase(int slot)
    {
        for (int i = 0; i < _outlierItems.Length; i++)
        {
            if (_outlierItems[i] == slot)
            {
                _outlierItems[i] = -1;
                return;
            }
        }
    }

    private void AddToOutlierOverflow(int slot, Vector3 min, Vector3 max)
    {
        _outlierOverflow ??= new List<int>(8);
        if (_itemOutlierOverflowIndex == null)
        {
            _itemOutlierOverflowIndex = new int[_itemCount];
            Array.Fill(_itemOutlierOverflowIndex, -1);
        }

        _itemOutlierOverflowIndex[slot] = _outlierOverflow.Count;
        _itemRegionSlot[slot] = LocationOutlier;
        _outlierOverflow.Add(slot);

        if (_outlierOverflow.Count == 1)
        {
            _outlierOverflowMinX = min.X;
            _outlierOverflowMinY = min.Y;
            _outlierOverflowMinZ = min.Z;
            _outlierOverflowMaxX = max.X;
            _outlierOverflowMaxY = max.Y;
            _outlierOverflowMaxZ = max.Z;
            _outlierOverflowBoundsDirty = false;
        }
        else if (!_outlierOverflowBoundsDirty)
        {
            if (min.X < _outlierOverflowMinX) _outlierOverflowMinX = min.X;
            if (min.Y < _outlierOverflowMinY) _outlierOverflowMinY = min.Y;
            if (min.Z < _outlierOverflowMinZ) _outlierOverflowMinZ = min.Z;
            if (max.X > _outlierOverflowMaxX) _outlierOverflowMaxX = max.X;
            if (max.Y > _outlierOverflowMaxY) _outlierOverflowMaxY = max.Y;
            if (max.Z > _outlierOverflowMaxZ) _outlierOverflowMaxZ = max.Z;
        }
    }

    private void RemoveFromOutlierOverflow(int slot)
    {
        if (_outlierOverflow == null || _itemOutlierOverflowIndex == null)
        {
            return;
        }

        int idx = _itemOutlierOverflowIndex[slot];
        int lastIdx = _outlierOverflow.Count - 1;
        if ((uint)idx <= (uint)lastIdx)
        {
            if (idx != lastIdx)
            {
                int swapped = _outlierOverflow[lastIdx];
                _outlierOverflow[idx] = swapped;
                _itemOutlierOverflowIndex[swapped] = idx;
            }
            _outlierOverflow.RemoveAt(lastIdx);
        }
        _itemOutlierOverflowIndex[slot] = -1;
        _outlierOverflowBoundsDirty = _outlierOverflow.Count > 0;
    }

    private void ExpandOrDirtyOutlierOverflowBounds(
        float oldMinX, float oldMinY, float oldMinZ,
        float oldMaxX, float oldMaxY, float oldMaxZ,
        Vector3 newMin, Vector3 newMax)
    {
        if (_outlierOverflowBoundsDirty)
        {
            return;
        }

        if (oldMinX <= _outlierOverflowMinX && newMin.X > oldMinX
            || oldMinY <= _outlierOverflowMinY && newMin.Y > oldMinY
            || oldMinZ <= _outlierOverflowMinZ && newMin.Z > oldMinZ
            || oldMaxX >= _outlierOverflowMaxX && newMax.X < oldMaxX
            || oldMaxY >= _outlierOverflowMaxY && newMax.Y < oldMaxY
            || oldMaxZ >= _outlierOverflowMaxZ && newMax.Z < oldMaxZ)
        {
            _outlierOverflowBoundsDirty = true;
            return;
        }

        if (newMin.X < _outlierOverflowMinX) _outlierOverflowMinX = newMin.X;
        if (newMin.Y < _outlierOverflowMinY) _outlierOverflowMinY = newMin.Y;
        if (newMin.Z < _outlierOverflowMinZ) _outlierOverflowMinZ = newMin.Z;
        if (newMax.X > _outlierOverflowMaxX) _outlierOverflowMaxX = newMax.X;
        if (newMax.Y > _outlierOverflowMaxY) _outlierOverflowMaxY = newMax.Y;
        if (newMax.Z > _outlierOverflowMaxZ) _outlierOverflowMaxZ = newMax.Z;
    }

    private void EnsureOutlierOverflowBoundsValid()
    {
        if (!_outlierOverflowBoundsDirty || _outlierOverflow == null)
        {
            return;
        }

        float mnX = float.PositiveInfinity, mnY = float.PositiveInfinity, mnZ = float.PositiveInfinity;
        float mxX = float.NegativeInfinity, mxY = float.NegativeInfinity, mxZ = float.NegativeInfinity;
        for (int i = 0; i < _outlierOverflow.Count; i++)
        {
            int slot = _outlierOverflow[i];
            if (_itemMinX[slot] < mnX) mnX = _itemMinX[slot];
            if (_itemMinY[slot] < mnY) mnY = _itemMinY[slot];
            if (_itemMinZ[slot] < mnZ) mnZ = _itemMinZ[slot];
            if (_itemMaxX[slot] > mxX) mxX = _itemMaxX[slot];
            if (_itemMaxY[slot] > mxY) mxY = _itemMaxY[slot];
            if (_itemMaxZ[slot] > mxZ) mxZ = _itemMaxZ[slot];
        }

        _outlierOverflowMinX = mnX;
        _outlierOverflowMinY = mnY;
        _outlierOverflowMinZ = mnZ;
        _outlierOverflowMaxX = mxX;
        _outlierOverflowMaxY = mxY;
        _outlierOverflowMaxZ = mxZ;
        _outlierOverflowBoundsDirty = false;
    }

    private void RemoveFromNonStandard(int slot)
    {
        for (int i = 0; i < _nonStandardItems.Length; i++)
        {
            if (_nonStandardItems[i] == slot)
            {
                _nonStandardItems[i] = -1;
                return;
            }
        }

        if (_nonStandardOverflow != null)
        {
            for (int i = 0; i < _nonStandardOverflow.Count; i++)
            {
                if (_nonStandardOverflow[i] == slot)
                {
                    int lastIdx = _nonStandardOverflow.Count - 1;
                    _nonStandardOverflow[i] = _nonStandardOverflow[lastIdx];
                    _nonStandardOverflow.RemoveAt(lastIdx);
                    return;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsOutlierExtent(float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
    {
        float extX = maxX - minX;
        float extY = maxY - minY;
        float extZ = maxZ - minZ;
        return !float.IsFinite(extX)
            || !float.IsFinite(extY)
            || !float.IsFinite(extZ)
            || extX > _outlierExtentThreshold
            || extY > _outlierExtentThreshold
            || extZ > _outlierExtentThreshold;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStandardFiniteBounds(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        out float cx, out float cy, out float cz)
    {
        if (!Scene3DFlatLbvh.IsStandardFiniteAabb(minX, minY, minZ, maxX, maxY, maxZ))
        {
            cx = cy = cz = 0f;
            return false;
        }

        cx = (minX + maxX) * 0.5f;
        cy = (minY + maxY) * 0.5f;
        cz = (minZ + maxZ) * 0.5f;
        return float.IsFinite(cx) && float.IsFinite(cy) && float.IsFinite(cz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FloorToRegionCoord(double value, double invRegionSize)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        double scaled = Math.Floor(value * invRegionSize);
        if (scaled <= int.MinValue)
        {
            return int.MinValue;
        }
        if (scaled >= int.MaxValue)
        {
            return int.MaxValue;
        }
        return (int)scaled;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashRegionKey(Scene3DRegionKey key)
    {
        unchecked
        {
            uint h = (uint)key.X * 0x9E3779B1u ^ (uint)key.Z * 0x85EBCA77u;
            h ^= h >> 15;
            h *= 0x2C1B3C6Du;
            h ^= h >> 12;
            return (int)h;
        }
    }

    private static int NextPowerOfTwo(int value)
    {
        int v = Math.Max(16, value);
        v--;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectsSphereSq(
        float bMinX, float bMinY, float bMinZ,
        float bMaxX, float bMaxY, float bMaxZ,
        float cx, float cy, float cz,
        float radiusSq)
    {
        if (float.IsNaN(bMinX) || float.IsNaN(bMinY) || float.IsNaN(bMinZ)
            || float.IsNaN(bMaxX) || float.IsNaN(bMaxY) || float.IsNaN(bMaxZ)
            || bMinX > bMaxX || bMinY > bMaxY || bMinZ > bMaxZ)
        {
            return false;
        }

        float dx = cx < bMinX ? bMinX - cx : (cx > bMaxX ? cx - bMaxX : 0f);
        float dy = cy < bMinY ? bMinY - cy : (cy > bMaxY ? cy - bMaxY : 0f);
        float dz = cz < bMinZ ? bMinZ - cz : (cz > bMaxZ ? cz - bMaxZ : 0f);
        return dx * dx + dy * dy + dz * dz <= radiusSq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectsBox(
        float aMinX, float aMinY, float aMinZ,
        float aMaxX, float aMaxY, float aMaxZ,
        float bMinX, float bMinY, float bMinZ,
        float bMaxX, float bMaxY, float bMaxZ)
    {
        return aMaxX >= bMinX && aMinX <= bMaxX
            && aMaxY >= bMinY && aMinY <= bMaxY
            && aMaxZ >= bMinZ && aMinZ <= bMaxZ;
    }

    private static bool Segment2DIntersectsRect2DExpanded(
        float ax, float az,
        float bx, float bz,
        float rMinX, float rMinZ,
        float rMaxX, float rMaxZ,
        float radiusSq)
    {
        if (float.IsNaN(rMinX) || float.IsNaN(rMinZ) || float.IsNaN(rMaxX) || float.IsNaN(rMaxZ)
            || rMinX > rMaxX || rMinZ > rMaxZ)
        {
            return false;
        }

        if (Segment2DIntersectsRect2D(ax, az, bx, bz, rMinX, rMinZ, rMaxX, rMaxZ))
        {
            return true;
        }

        double rSqD = radiusSq;
        if (PointToRect2DDistanceSq(ax, az, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD
            || PointToRect2DDistanceSq(bx, bz, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD)
        {
            return true;
        }

        double dx = (double)bx - ax;
        double dz = (double)bz - az;
        double lenSq = dx * dx + dz * dz;
        if (lenSq <= 1e-18 || !double.IsFinite(lenSq))
        {
            return false;
        }

        return PointToSegment2DDistanceSq(rMinX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMaxX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMinX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD
            || PointToSegment2DDistanceSq(rMaxX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD;
    }

    private static bool Segment2DIntersectsRect2D(
        float ax, float az,
        float bx, float bz,
        float rMinX, float rMinZ,
        float rMaxX, float rMaxZ)
    {
        if (float.IsNaN(rMinX) || float.IsNaN(rMinZ) || float.IsNaN(rMaxX) || float.IsNaN(rMaxZ)
            || rMinX > rMaxX || rMinZ > rMaxZ)
        {
            return false;
        }

        double tMin = 0.0;
        double tMax = 1.0;
        double dx = (double)bx - ax;
        if (Math.Abs(dx) <= 1e-12)
        {
            if (ax < rMinX || ax > rMaxX) return false;
        }
        else
        {
            double invDx = 1.0 / dx;
            double t1 = ((double)rMinX - ax) * invDx;
            double t2 = ((double)rMaxX - ax) * invDx;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            if (tMin > tMax) return false;
        }

        double dz = (double)bz - az;
        if (Math.Abs(dz) <= 1e-12)
        {
            return az >= rMinZ && az <= rMaxZ;
        }

        double invDz = 1.0 / dz;
        double tz1 = ((double)rMinZ - az) * invDz;
        double tz2 = ((double)rMaxZ - az) * invDz;
        if (tz1 > tz2) (tz1, tz2) = (tz2, tz1);
        if (tz1 > tMin) tMin = tz1;
        if (tz2 < tMax) tMax = tz2;
        return tMin <= tMax;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PointToRect2DDistanceSq(double px, double pz, double rMinX, double rMinZ, double rMaxX, double rMaxZ)
    {
        double dx = px < rMinX ? rMinX - px : (px > rMaxX ? px - rMaxX : 0.0);
        double dz = pz < rMinZ ? rMinZ - pz : (pz > rMaxZ ? pz - rMaxZ : 0.0);
        return dx * dx + dz * dz;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PointToSegment2DDistanceSq(double px, double pz, double ax, double az, double dx, double dz, double lenSq)
    {
        double t = Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lenSq, 0.0, 1.0);
        double cx = ax + dx * t;
        double cz = az + dz * t;
        double ex = px - cx;
        double ez = pz - cz;
        return ex * ex + ez * ez;
    }
}
