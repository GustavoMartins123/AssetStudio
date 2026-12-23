using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

internal sealed class AnimationTrackSet
{
    private List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[]? _densePosTracks;
    private int[]? _posCursors;
    private List<(float time, global::OpenTK.Mathematics.Quaternion value)>?[]? _denseRotTracks;
    private int[]? _rotCursors;
    private List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[]? _denseScaleTracks;
    private int[]? _scaleCursors;
    private int _denseBoneCount;
    private bool _denseCacheValid;

    public Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> PosTracks { get; } = new();
    public Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> RotTracks { get; } = new();
    public Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> ScaleTracks { get; } = new();
    public float MaxTime { get; private set; }

    public int TotalTrackCount => PosTracks.Count + RotTracks.Count + ScaleTracks.Count;

    public bool HasAnyTrack(int boneIdx)
    {
        if (_denseCacheValid && (uint)boneIdx < (uint)_denseBoneCount)
        {
            return (_densePosTracks != null && _densePosTracks[boneIdx] != null)
                || (_denseRotTracks != null && _denseRotTracks[boneIdx] != null)
                || (_denseScaleTracks != null && _denseScaleTracks[boneIdx] != null);
        }

        return PosTracks.ContainsKey(boneIdx) || RotTracks.ContainsKey(boneIdx) || ScaleTracks.ContainsKey(boneIdx);
    }

    public void EnsureDenseCache()
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }
    }

    public global::OpenTK.Mathematics.Vector3 SamplePosition(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 fallback)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var posArr = _densePosTracks;
            if (posArr != null && posArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleVec3Track(track, time, ref _posCursors![boneIdx]);
            }
            return fallback;
        }

        return PosTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleVec3Track(dictTrack, time)
            : fallback;
    }

    public global::OpenTK.Mathematics.Vector3 SamplePosition(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 fallback, ref int cursorHint)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var posArr = _densePosTracks;
            if (posArr != null && posArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleVec3Track(track, time, ref cursorHint);
            }
            return fallback;
        }

        return PosTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleVec3Track(dictTrack, time, ref cursorHint)
            : fallback;
    }

    public global::OpenTK.Mathematics.Quaternion SampleRotation(int boneIdx, float time, global::OpenTK.Mathematics.Quaternion fallback)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var rotArr = _denseRotTracks;
            if (rotArr != null && rotArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleQuatTrack(track, time, ref _rotCursors![boneIdx]);
            }
            return fallback;
        }

        return RotTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleQuatTrack(dictTrack, time)
            : fallback;
    }

    public global::OpenTK.Mathematics.Quaternion SampleRotation(int boneIdx, float time, global::OpenTK.Mathematics.Quaternion fallback, ref int cursorHint)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var rotArr = _denseRotTracks;
            if (rotArr != null && rotArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleQuatTrack(track, time, ref cursorHint);
            }
            return fallback;
        }

        return RotTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleQuatTrack(dictTrack, time, ref cursorHint)
            : fallback;
    }

    public global::OpenTK.Mathematics.Vector3 SampleScale(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 fallback)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var scaleArr = _denseScaleTracks;
            if (scaleArr != null && scaleArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleVec3Track(track, time, ref _scaleCursors![boneIdx]);
            }
            return fallback;
        }

        return ScaleTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleVec3Track(dictTrack, time)
            : fallback;
    }

    public global::OpenTK.Mathematics.Vector3 SampleScale(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 fallback, ref int cursorHint)
    {
        if (!_denseCacheValid)
        {
            BuildDenseCache();
        }

        if ((uint)boneIdx < (uint)_denseBoneCount)
        {
            var scaleArr = _denseScaleTracks;
            if (scaleArr != null && scaleArr[boneIdx] is { Count: > 0 } track)
            {
                return SampleVec3Track(track, time, ref cursorHint);
            }
            return fallback;
        }

        return ScaleTracks.TryGetValue(boneIdx, out var dictTrack) && dictTrack.Count > 0
            ? SampleVec3Track(dictTrack, time, ref cursorHint)
            : fallback;
    }

    private void BuildDenseCache()
    {
        int totalEntries = PosTracks.Count + RotTracks.Count + ScaleTracks.Count;
        if (totalEntries == 0)
        {
            _densePosTracks = null;
            _posCursors = null;
            _denseRotTracks = null;
            _rotCursors = null;
            _denseScaleTracks = null;
            _scaleCursors = null;
            _denseBoneCount = 0;
            _denseCacheValid = true;
            return;
        }

        int maxBoneIdx = -1;
        bool allNonNegative = true;
        foreach (var k in PosTracks.Keys)
        {
            if (k < 0) { allNonNegative = false; break; }
            if (k > maxBoneIdx) maxBoneIdx = k;
        }
        if (allNonNegative)
        {
            foreach (var k in RotTracks.Keys)
            {
                if (k < 0) { allNonNegative = false; break; }
                if (k > maxBoneIdx) maxBoneIdx = k;
            }
        }
        if (allNonNegative)
        {
            foreach (var k in ScaleTracks.Keys)
            {
                if (k < 0) { allNonNegative = false; break; }
                if (k > maxBoneIdx) maxBoneIdx = k;
            }
        }

        int denseThreshold = Math.Max(4096, totalEntries * 8);
        if (!allNonNegative || maxBoneIdx < 0 || maxBoneIdx >= denseThreshold)
        {
            _densePosTracks = null;
            _posCursors = null;
            _denseRotTracks = null;
            _rotCursors = null;
            _denseScaleTracks = null;
            _scaleCursors = null;
            _denseBoneCount = 0;
            _denseCacheValid = true;
            return;
        }

        int count = maxBoneIdx + 1;
        _denseBoneCount = count;

        if (PosTracks.Count > 0)
        {
            var arr = new List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[count];
            foreach (var (k, v) in PosTracks) arr[k] = v;
            _densePosTracks = arr;
            _posCursors = new int[count];
        }
        else
        {
            _densePosTracks = null;
            _posCursors = null;
        }

        if (RotTracks.Count > 0)
        {
            var arr = new List<(float time, global::OpenTK.Mathematics.Quaternion value)>?[count];
            foreach (var (k, v) in RotTracks) arr[k] = v;
            _denseRotTracks = arr;
            _rotCursors = new int[count];
        }
        else
        {
            _denseRotTracks = null;
            _rotCursors = null;
        }

        if (ScaleTracks.Count > 0)
        {
            var arr = new List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[count];
            foreach (var (k, v) in ScaleTracks) arr[k] = v;
            _denseScaleTracks = arr;
            _scaleCursors = new int[count];
        }
        else
        {
            _denseScaleTracks = null;
            _scaleCursors = null;
        }

        _denseCacheValid = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int FindSegmentWithHint<T>(ReadOnlySpan<(float time, T value)> span, float t, ref int cursorHint)
    {
        int maxSeg = span.Length - 2;
        int h = Math.Clamp(cursorHint, 0, maxSeg);
        if (span[h].time <= t)
        {
            if (t < span[h + 1].time)
            {
                cursorHint = h;
                return h;
            }

            if (h < maxSeg && span[h + 1].time <= t && t < span[h + 2].time)
            {
                cursorHint = h + 1;
                return h + 1;
            }
        }
        else if (h > 0 && span[h - 1].time <= t && t < span[h].time)
        {
            cursorHint = h - 1;
            return h - 1;
        }

        int lo = 0;
        int hi = maxSeg;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (span[mid].time <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        cursorHint = lo;
        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BinarySearchSegment<T>(ReadOnlySpan<(float time, T value)> span, float t, int maxSeg)
    {
        int lo = 0;
        int hi = maxSeg;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (span[mid].time <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static global::OpenTK.Mathematics.Vector3 SampleVec3Track(
        List<(float time, global::OpenTK.Mathematics.Vector3 value)> track,
        float t)
    {
        int hint = 0;
        return SampleVec3Track(track, t, ref hint);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static global::OpenTK.Mathematics.Vector3 SampleVec3Track(
        List<(float time, global::OpenTK.Mathematics.Vector3 value)> track,
        float t,
        ref int cursorHint)
    {
        var span = CollectionsMarshal.AsSpan(track);
        int len = span.Length;
        if (len == 0)
        {
            cursorHint = 0;
            return global::OpenTK.Mathematics.Vector3.Zero;
        }

        int lo;
        float spanDt;
        float t0;
        if (len >= 2)
        {
            int maxSeg = len - 2;
            int h = cursorHint;
            if ((uint)h <= (uint)maxSeg)
            {
                t0 = span[h].time;
                if (t0 < t)
                {
                    float t1 = span[h + 1].time;
                    if (t < t1)
                    {
                        spanDt = t1 - t0;
                        float factorHit = spanDt > 1e-6f ? (t - t0) / spanDt : 0f;
                        var aHit = span[h].value;
                        var bHit = span[h + 1].value;
                        return new global::OpenTK.Mathematics.Vector3(
                            aHit.X + (bHit.X - aHit.X) * factorHit,
                            aHit.Y + (bHit.Y - aHit.Y) * factorHit,
                            aHit.Z + (bHit.Z - aHit.Z) * factorHit);
                    }

                    if (h < maxSeg && t1 < t)
                    {
                        float t2 = span[h + 2].time;
                        if (t < t2)
                        {
                            cursorHint = h + 1;
                            spanDt = t2 - t1;
                            float factorNext = spanDt > 1e-6f ? (t - t1) / spanDt : 0f;
                            var aNext = span[h + 1].value;
                            var bNext = span[h + 2].value;
                            return new global::OpenTK.Mathematics.Vector3(
                                aNext.X + (bNext.X - aNext.X) * factorNext,
                                aNext.Y + (bNext.Y - aNext.Y) * factorNext,
                                aNext.Z + (bNext.Z - aNext.Z) * factorNext);
                        }
                    }
                }
                else if (h > 0 && t < t0)
                {
                    float tm1 = span[h - 1].time;
                    if (tm1 < t)
                    {
                        cursorHint = h - 1;
                        spanDt = t0 - tm1;
                        float factorPrev = spanDt > 1e-6f ? (t - tm1) / spanDt : 0f;
                        var aPrev = span[h - 1].value;
                        var bPrev = span[h].value;
                        return new global::OpenTK.Mathematics.Vector3(
                            aPrev.X + (bPrev.X - aPrev.X) * factorPrev,
                            aPrev.Y + (bPrev.Y - aPrev.Y) * factorPrev,
                            aPrev.Z + (bPrev.Z - aPrev.Z) * factorPrev);
                    }
                }
            }

            if (t <= span[0].time)
            {
                cursorHint = 0;
                return span[0].value;
            }

            if (t >= span[len - 1].time)
            {
                cursorHint = maxSeg;
                return span[len - 1].value;
            }

            lo = BinarySearchSegment(span, t, maxSeg);
            cursorHint = lo;
            t0 = span[lo].time;
            spanDt = span[lo + 1].time - t0;
            float factor = spanDt > 1e-6f ? (t - t0) / spanDt : 0f;
            var a = span[lo].value;
            var b = span[lo + 1].value;
            return new global::OpenTK.Mathematics.Vector3(
                a.X + (b.X - a.X) * factor,
                a.Y + (b.Y - a.Y) * factor,
                a.Z + (b.Z - a.Z) * factor);
        }

        cursorHint = 0;
        return span[0].value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static global::OpenTK.Mathematics.Quaternion SampleQuatTrack(
        List<(float time, global::OpenTK.Mathematics.Quaternion value)> track,
        float t)
    {
        int hint = 0;
        return SampleQuatTrack(track, t, ref hint);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static global::OpenTK.Mathematics.Quaternion SampleQuatTrack(
        List<(float time, global::OpenTK.Mathematics.Quaternion value)> track,
        float t,
        ref int cursorHint)
    {
        var span = CollectionsMarshal.AsSpan(track);
        int len = span.Length;
        if (len == 0)
        {
            cursorHint = 0;
            return global::OpenTK.Mathematics.Quaternion.Identity;
        }

        int lo;
        float spanDt;
        float t0;
        if (len >= 2)
        {
            int maxSeg = len - 2;
            int h = cursorHint;
            if ((uint)h <= (uint)maxSeg)
            {
                t0 = span[h].time;
                if (t0 < t)
                {
                    float t1 = span[h + 1].time;
                    if (t < t1)
                    {
                        spanDt = t1 - t0;
                        float factorHit = spanDt > 1e-6f ? (t - t0) / spanDt : 0f;
                        var aHit = span[h].value;
                        var bHit = span[h + 1].value;
                        var qHit = System.Numerics.Quaternion.Slerp(
                            new System.Numerics.Quaternion(aHit.X, aHit.Y, aHit.Z, aHit.W),
                            new System.Numerics.Quaternion(bHit.X, bHit.Y, bHit.Z, bHit.W),
                            factorHit);
                        return new global::OpenTK.Mathematics.Quaternion(qHit.X, qHit.Y, qHit.Z, qHit.W);
                    }

                    if (h < maxSeg && t1 < t)
                    {
                        float t2 = span[h + 2].time;
                        if (t < t2)
                        {
                            cursorHint = h + 1;
                            spanDt = t2 - t1;
                            float factorNext = spanDt > 1e-6f ? (t - t1) / spanDt : 0f;
                            var aNext = span[h + 1].value;
                            var bNext = span[h + 2].value;
                            var qNext = System.Numerics.Quaternion.Slerp(
                                new System.Numerics.Quaternion(aNext.X, aNext.Y, aNext.Z, aNext.W),
                                new System.Numerics.Quaternion(bNext.X, bNext.Y, bNext.Z, bNext.W),
                                factorNext);
                            return new global::OpenTK.Mathematics.Quaternion(qNext.X, qNext.Y, qNext.Z, qNext.W);
                        }
                    }
                }
                else if (h > 0 && t < t0)
                {
                    float tm1 = span[h - 1].time;
                    if (tm1 < t)
                    {
                        cursorHint = h - 1;
                        spanDt = t0 - tm1;
                        float factorPrev = spanDt > 1e-6f ? (t - tm1) / spanDt : 0f;
                        var aPrev = span[h - 1].value;
                        var bPrev = span[h].value;
                        var qPrev = System.Numerics.Quaternion.Slerp(
                            new System.Numerics.Quaternion(aPrev.X, aPrev.Y, aPrev.Z, aPrev.W),
                            new System.Numerics.Quaternion(bPrev.X, bPrev.Y, bPrev.Z, bPrev.W),
                            factorPrev);
                        return new global::OpenTK.Mathematics.Quaternion(qPrev.X, qPrev.Y, qPrev.Z, qPrev.W);
                    }
                }
            }

            if (t <= span[0].time)
            {
                cursorHint = 0;
                return span[0].value;
            }

            if (t >= span[len - 1].time)
            {
                cursorHint = maxSeg;
                return span[len - 1].value;
            }

            lo = BinarySearchSegment(span, t, maxSeg);
            cursorHint = lo;
            t0 = span[lo].time;
            spanDt = span[lo + 1].time - t0;
            float factor = spanDt > 1e-6f ? (t - t0) / spanDt : 0f;
            var a = span[lo].value;
            var b = span[lo + 1].value;
            var q = System.Numerics.Quaternion.Slerp(
                new System.Numerics.Quaternion(a.X, a.Y, a.Z, a.W),
                new System.Numerics.Quaternion(b.X, b.Y, b.Z, b.W),
                factor);
            return new global::OpenTK.Mathematics.Quaternion(q.X, q.Y, q.Z, q.W);
        }

        cursorHint = 0;
        return span[0].value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float SampleFloatTrack(
        List<(float time, float value)> track,
        float t,
        ref int cursorHint)
    {
        var span = CollectionsMarshal.AsSpan(track);
        int len = span.Length;
        if (len == 0)
        {
            cursorHint = 0;
            return 0f;
        }

        if (len >= 2)
        {
            int maxSeg = len - 2;
            int h = cursorHint;
            if ((uint)h <= (uint)maxSeg)
            {
                float t0 = span[h].time;
                if (t0 < t)
                {
                    float t1 = span[h + 1].time;
                    if (t < t1)
                    {
                        float spanDtHit = t1 - t0;
                        float factorHit = spanDtHit > 1e-6f ? (t - t0) / spanDtHit : 0f;
                        float aHit = span[h].value;
                        return aHit + (span[h + 1].value - aHit) * factorHit;
                    }

                    if (h < maxSeg && t1 < t)
                    {
                        float t2 = span[h + 2].time;
                        if (t < t2)
                        {
                            cursorHint = h + 1;
                            float spanDtNext = t2 - t1;
                            float factorNext = spanDtNext > 1e-6f ? (t - t1) / spanDtNext : 0f;
                            float aNext = span[h + 1].value;
                            return aNext + (span[h + 2].value - aNext) * factorNext;
                        }
                    }
                }
                else if (h > 0 && t < t0)
                {
                    float tm1 = span[h - 1].time;
                    if (tm1 < t)
                    {
                        cursorHint = h - 1;
                        float spanDtPrev = t0 - tm1;
                        float factorPrev = spanDtPrev > 1e-6f ? (t - tm1) / spanDtPrev : 0f;
                        float aPrev = span[h - 1].value;
                        return aPrev + (span[h].value - aPrev) * factorPrev;
                    }
                }
            }

            if (t <= span[0].time)
            {
                cursorHint = 0;
                return span[0].value;
            }

            if (t >= span[len - 1].time)
            {
                cursorHint = maxSeg;
                return span[len - 1].value;
            }

            int lo = BinarySearchSegment(span, t, maxSeg);
            cursorHint = lo;
            float baseT = span[lo].time;
            float spanDt = span[lo + 1].time - baseT;
            float factor = spanDt > 1e-6f ? (t - baseT) / spanDt : 0f;
            float a = span[lo].value;
            return a + (span[lo + 1].value - a) * factor;
        }

        cursorHint = 0;
        return span[0].value;
    }

    internal static T SampleTrack<T>(List<(float time, T value)> track, float t, Func<T, T, float, T> blend)
    {
        var span = CollectionsMarshal.AsSpan(track);
        if (span.Length == 1 || t <= span[0].time)
        {
            return span[0].value;
        }

        if (t >= span[^1].time)
        {
            return span[^1].value;
        }

        int hint = 0;
        int lo = FindSegmentWithHint(span, t, ref hint);
        var spanDt = span[lo + 1].time - span[lo].time;
        var factor = spanDt > 1e-6f ? (t - span[lo].time) / spanDt : 0f;
        return blend(span[lo].value, span[lo + 1].value, factor);
    }

    public void AddPosition(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 value)
    {
        _denseCacheValid = false;
        if (time > MaxTime)
        {
            MaxTime = time;
        }

        if (!PosTracks.TryGetValue(boneIdx, out var list))
        {
            PosTracks[boneIdx] = list = new();
        }

        list.Add((time, value));
    }

    public void AddRotation(int boneIdx, float time, global::OpenTK.Mathematics.Quaternion value)
    {
        _denseCacheValid = false;
        if (value.LengthSquared > 0)
        {
            value.Normalize();
        }

        if (time > MaxTime)
        {
            MaxTime = time;
        }

        if (!RotTracks.TryGetValue(boneIdx, out var list))
        {
            RotTracks[boneIdx] = list = new();
        }

        list.Add((time, value));
    }

    public void AddScale(int boneIdx, float time, global::OpenTK.Mathematics.Vector3 value)
    {
        _denseCacheValid = false;
        if (time > MaxTime)
        {
            MaxTime = time;
        }

        if (!ScaleTracks.TryGetValue(boneIdx, out var list))
        {
            ScaleTracks[boneIdx] = list = new();
        }

        list.Add((time, value));
    }

    public void AddGenericKeyframe(
        int meshBoneIdx,
        uint attribute,
        float time,
        float[] data,
        int offset,
        bool updateMaxTimeBeforeBoundsCheck = false)
    {
        if (updateMaxTimeBeforeBoundsCheck && time > MaxTime)
        {
            MaxTime = time;
        }

        if (offset < 0 || offset >= data.Length)
        {
            return;
        }

        switch (attribute)
        {
            case 1 when offset + 2 < data.Length:
                AddPosition(meshBoneIdx, time, new global::OpenTK.Mathematics.Vector3(data[offset], data[offset + 1], data[offset + 2]));
                break;
            case 2 when offset + 3 < data.Length:
                AddRotation(meshBoneIdx, time, new global::OpenTK.Mathematics.Quaternion(data[offset], data[offset + 1], data[offset + 2], data[offset + 3]));
                break;
            case 3 when offset + 2 < data.Length:
                AddScale(meshBoneIdx, time, new global::OpenTK.Mathematics.Vector3(data[offset], data[offset + 1], data[offset + 2]));
                break;
            case 4 when offset + 2 < data.Length:
                var unityQuat = HumanoidMuscleDecoder.UnityEulerDegreesToQuaternion(data[offset], data[offset + 1], data[offset + 2], rotationOrder: 4);
                AddRotation(meshBoneIdx, time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(unityQuat));
                break;
        }
    }

    public void SortAll()
    {
        foreach (var track in PosTracks.Values)
        {
            track.Sort((a, b) => a.time.CompareTo(b.time));
        }

        foreach (var track in RotTracks.Values)
        {
            track.Sort((a, b) => a.time.CompareTo(b.time));
        }

        foreach (var track in ScaleTracks.Values)
        {
            track.Sort((a, b) => a.time.CompareTo(b.time));
        }

        BuildDenseCache();
    }
}

internal sealed class AnimationScalarTrack
{
    private readonly List<(float time, float value)> _samples = new();
    private Func<float, float>? _evaluateCurve;
    private long _estimatedCurveBytes;
    private int _lastSegmentHint;

    public bool HasSamples => _evaluateCurve != null || _samples.Count > 0;
    public float EndTime { get; private set; }

    public void AddSample(float time, float value)
    {
        if (float.IsFinite(time) && float.IsFinite(value))
        {
            _samples.Add((time, value));
            EndTime = Math.Max(EndTime, time);
        }
    }

    public void SetCurve(float endTime, Func<float, float> evaluateCurve) =>
        SetCurve(endTime, evaluateCurve, 0L);

    public void SetCurve(float endTime, Func<float, float> evaluateCurve, long estimatedCurveBytes)
    {
        _evaluateCurve = evaluateCurve;
        _lastSegmentHint = 0;
        EndTime = endTime;
        if (estimatedCurveBytes > 0)
        {
            _estimatedCurveBytes = estimatedCurveBytes;
        }
        else if (evaluateCurve?.Target is HumanoidMuscleDecoder.StreamedCurveEvaluator.SingleCurveEvaluator single)
        {
            _estimatedCurveBytes = single.EstimatedBytes;
        }
        else
        {
            _estimatedCurveBytes = 64L;
        }
    }

    public long EstimateMemoryBytes() =>
        48L + (long)_samples.Capacity * 8L + _estimatedCurveBytes;

    public void SetKeyframes(Keyframe<float>[] keyframes)
    {
        var keys = keyframes.Where(static key => float.IsFinite(key.time) && float.IsFinite(key.value))
            .OrderBy(static key => key.time)
            .ToArray();
        if (keys.Length == 0)
        {
            return;
        }

        _lastSegmentHint = 0;
        var times = Array.ConvertAll(keys, static key => key.time);
        SetCurve(times[^1], time =>
        {
            int index = FindKeyframeIndexWithHint(times, time, ref _lastSegmentHint);
            var left = keys[index];
            if (index >= keys.Length - 1 || time <= left.time)
            {
                return left.value;
            }

            var right = keys[index + 1];
            if (float.IsInfinity(left.outSlope) || float.IsInfinity(right.inSlope))
            {
                return left.value;
            }

            float span = right.time - left.time;
            float t = (time - left.time) / span;
            bool weightedOut = (left.weightedMode & 2) != 0;
            bool weightedIn = (right.weightedMode & 1) != 0;
            if (weightedOut || weightedIn)
            {
                const float unweightedTangent = 1f / 3f;
                float outWeight = weightedOut ? left.outWeight : unweightedTangent;
                float inWeight = weightedIn ? right.inWeight : unweightedTangent;
                float p1 = outWeight;
                float p2 = 1f - inWeight;
                // The weights change both axes of the tangent handles. Solve x(u) = t with Newton-Raphson
                // and fall back to bisection when the derivative is tiny or a step exits the bracket.
                float lower = 0f;
                float upper = 1f;
                float u = Math.Clamp(t, 0f, 1f);
                bool canUseNewton = float.IsFinite(p1) && float.IsFinite(p2) && p1 >= 0f && p1 <= 1f && p2 >= 0f && p2 <= 1f;
                bool converged = false;
                if (canUseNewton)
                {
                    for (int i = 0; i < 6; i++)
                    {
                        float s = 1f - u;
                        float x = 3f * s * s * u * p1 + 3f * s * u * u * p2 + u * u * u;
                        float err = x - t;
                        if (err < 0f)
                        {
                            lower = u;
                        }
                        else
                        {
                            upper = u;
                        }

                        float dx = 3f * s * s * p1 + 6f * s * u * (p2 - p1) + 3f * u * u * (1f - p2);
                        float absDx = MathF.Abs(dx);
                        if (absDx <= 1e-6f)
                        {
                            break;
                        }

                        float step = err / dx;
                        if (MathF.Abs(step) <= 5e-7f)
                        {
                            u = Math.Clamp(u - step, lower, upper);
                            converged = true;
                            break;
                        }

                        float next = u - step;
                        if (next == u)
                        {
                            converged = true;
                            break;
                        }

                        if (next <= lower || next >= upper)
                        {
                            break;
                        }
                        u = next;
                    }
                }

                if (!converged)
                {
                    for (int i = 0; i < 24 && upper - lower > 5e-7f; i++)
                    {
                        float point = (lower + upper) * 0.5f;
                        float ps = 1f - point;
                        float px = 3f * ps * ps * point * p1 + 3f * ps * point * point * p2 + point * point * point;
                        if (px < t)
                        {
                            lower = point;
                        }
                        else
                        {
                            upper = point;
                        }
                    }
                    u = (lower + upper) * 0.5f;
                }

                return CubicBezier(left.value, left.value + left.outSlope * span * outWeight,
                    right.value - right.inSlope * span * inWeight, right.value, u);
            }

            float delta = right.value - left.value;
            float leftTangent = left.outSlope * span;
            float rightTangent = right.inSlope * span;
            return left.value + t * (leftTangent + t * (3f * delta - 2f * leftTangent - rightTangent
                + t * (leftTangent + rightTangent - 2f * delta)));
        }, estimatedCurveBytes: 64L + (long)keys.Length * 60L);
    }

    public float Sample(float time) => _evaluateCurve != null
        ? _evaluateCurve(time)
        : AnimationTrackSet.SampleFloatTrack(_samples, time, ref _lastSegmentHint);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindKeyframeIndexWithHint(float[] times, float time, ref int hint)
    {
        int n = times.Length;
        if (n <= 1)
        {
            hint = 0;
            return 0;
        }

        const double frameEpsilon = 1e-9;
        double safeTime = double.IsFinite(time) && time > 0.0 ? time : 0.0;
        double query = safeTime + frameEpsilon;
        int maxSeg = n - 2;
        int h = hint;
        if ((uint)h <= (uint)maxSeg)
        {
            if (times[h] <= query)
            {
                if (query < times[h + 1])
                {
                    return h;
                }

                if (h < maxSeg && times[h + 1] <= query && query < times[h + 2])
                {
                    hint = h + 1;
                    return h + 1;
                }
            }
            else if (h > 0 && times[h - 1] <= query && query < times[h])
            {
                hint = h - 1;
                return h - 1;
            }
        }

        if (safeTime < times[0])
        {
            hint = 0;
            return 0;
        }

        if (times[n - 1] <= query)
        {
            hint = n - 1;
            return n - 1;
        }

        int resolved = FrameTimelineClock.FindKeyframeIndex(times, time);
        hint = Math.Clamp(resolved, 0, maxSeg);
        return resolved;
    }

    private static float CubicBezier(float start, float fromControl, float toControl, float end, float t)
    {
        float s = 1f - t;
        return s * s * (s * start + 3f * t * fromControl) + t * t * (3f * s * toControl + t * end);
    }
}

internal delegate bool TryResolveAnimationBoneDelegate(GenericBinding binding, out int meshBoneIdx);
internal delegate bool TryResolveCurvePathDelegate(string? path, out int meshBoneIdx);

/// <summary>
/// Pure stateless animation curve extraction and forward-kinematics frame evaluation
/// service for 3D Avatar and SkinnedMeshRenderer animation previews.
/// </summary>
internal static class MeshPreviewAnimationEvaluator
{
    public static void ExtractLegacyCurves(
        AnimationClip clip,
        TryResolveCurvePathDelegate tryResolveCurvePath,
        Func<int, bool> shouldUseBone,
        AnimationTrackSet tracks)
    {
        foreach (var curve in clip.m_PositionCurves ?? Array.Empty<Vector3Curve>())
        {
            if (!tryResolveCurvePath(curve.path, out var boneIdx) || !shouldUseBone(boneIdx) || curve.curve?.m_Curve == null)
            {
                continue;
            }

            foreach (var key in curve.curve.m_Curve)
            {
                tracks.AddPosition(boneIdx, key.time, MeshPreviewSkeletonBuilder.ToOtkVector3(key.value));
            }
        }

        foreach (var curve in clip.m_RotationCurves ?? Array.Empty<QuaternionCurve>())
        {
            if (!tryResolveCurvePath(curve.path, out var boneIdx) || !shouldUseBone(boneIdx) || curve.curve?.m_Curve == null)
            {
                continue;
            }

            foreach (var key in curve.curve.m_Curve)
            {
                tracks.AddRotation(boneIdx, key.time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(key.value));
            }
        }

        foreach (var curve in clip.m_CompressedRotationCurves ?? Array.Empty<CompressedAnimationCurve>())
        {
            if (curve == null
                || !tryResolveCurvePath(curve.m_Path, out var boneIdx)
                || !shouldUseBone(boneIdx)
                || curve.m_Times == null
                || curve.m_Values == null)
            {
                continue;
            }

            int[] timeDeltas;
            AssetStudio.Quaternion[] quats;
            try
            {
                timeDeltas = curve.m_Times.UnpackInts();
                quats = curve.m_Values.UnpackQuats();
            }
            catch
            {
                continue;
            }

            var numKeys = Math.Min(timeDeltas.Length, quats.Length);
            var cumulativeTime = 0;
            for (var i = 0; i < numKeys; i++)
            {
                cumulativeTime += timeDeltas[i];
                var time = cumulativeTime * 0.01f;
                tracks.AddRotation(boneIdx, time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(quats[i]));
            }
        }

        foreach (var curve in clip.m_EulerCurves ?? Array.Empty<Vector3Curve>())
        {
            if (!tryResolveCurvePath(curve.path, out var boneIdx) || !shouldUseBone(boneIdx) || curve.curve?.m_Curve == null)
            {
                continue;
            }

            var rotOrder = curve.curve.m_RotationOrder;
            foreach (var key in curve.curve.m_Curve)
            {
                var unityQuat = HumanoidMuscleDecoder.UnityEulerDegreesToQuaternion(key.value.X, key.value.Y, key.value.Z, rotOrder);
                tracks.AddRotation(boneIdx, key.time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(unityQuat));
            }
        }

        foreach (var curve in clip.m_ScaleCurves ?? Array.Empty<Vector3Curve>())
        {
            if (!tryResolveCurvePath(curve.path, out var boneIdx) || !shouldUseBone(boneIdx) || curve.curve?.m_Curve == null)
            {
                continue;
            }

            foreach (var key in curve.curve.m_Curve)
            {
                tracks.AddScale(boneIdx, key.time, MeshPreviewSkeletonBuilder.ToOtkVector3(key.value));
            }
        }
    }

    public static void ExtractMuscleClipTracks(
        Clip innerClip,
        AnimationClipBindingConstant bindings,
        float? constantStopTime,
        TryResolveAnimationBoneDelegate tryResolveBone,
        Func<int, bool> shouldUseBone,
        AnimationTrackSet tracks,
        bool updateMaxTimeBeforeBoundsCheck = false,
        Func<GenericBinding, AnimationScalarTrack?>? resolveScalarTrack = null)
    {
        if (bindings.genericBindings == null || bindings.genericBindings.Length == 0)
        {
            return;
        }

        static int GetBindingCurveWidth(GenericBinding binding)
        {
            if (binding.typeID != ClassIDType.Transform)
            {
                return 1;
            }

            return binding.attribute switch
            {
                1 => 3,
                2 => 4,
                3 => 3,
                4 => 3,
                _ => 1
            };
        }

        // Pre-resolve every GenericBinding ONCE per clip instead of scanning genericBindings and avatar.m_TOS on every frame.
        var bindingCount = bindings.genericBindings.Length;
        var bindingStartIndices = new int[bindingCount];
        var bindingWidths = new int[bindingCount];
        var bindingMeshBones = new int[bindingCount];
        var bindingAttributes = new uint[bindingCount];
        var bindingIsValidTransform = new bool[bindingCount];
        var bindingIsTransform = new bool[bindingCount];
        var scalarTracks = resolveScalarTrack != null ? new AnimationScalarTrack?[bindingCount] : null;

        var totalCurveSlots = 0;
        var hasAnySupportedBinding = false;
        for (var i = 0; i < bindingCount; i++)
        {
            var candidate = bindings.genericBindings[i];
            var width = GetBindingCurveWidth(candidate);
            bindingStartIndices[i] = totalCurveSlots;
            bindingWidths[i] = width;
            bindingAttributes[i] = candidate.attribute;
            bindingIsTransform[i] = candidate.typeID == ClassIDType.Transform;

            if (candidate.typeID == ClassIDType.Transform
                && tryResolveBone(candidate, out var meshBoneIdx)
                && shouldUseBone(meshBoneIdx))
            {
                bindingMeshBones[i] = meshBoneIdx;
                bindingIsValidTransform[i] = candidate.attribute is 1 or 2 or 3 or 4;
                if (bindingIsValidTransform[i])
                {
                    hasAnySupportedBinding = true;
                }
            }
            else
            {
                bindingMeshBones[i] = -1;
                bindingIsValidTransform[i] = false;
            }

            if (scalarTracks != null && !bindingIsTransform[i] && resolveScalarTrack!(candidate) is { } scalarTrack)
            {
                scalarTracks[i] = scalarTrack;
                hasAnySupportedBinding = true;
            }

            totalCurveSlots += width;
        }

        if (!hasAnySupportedBinding || totalCurveSlots <= 0)
        {
            return;
        }

        int[]? curveToBindingIndex = null;
        if (totalCurveSlots <= 131_072)
        {
            curveToBindingIndex = new int[totalCurveSlots];
            for (var b = 0; b < bindingCount; b++)
            {
                var start = bindingStartIndices[b];
                var width = bindingWidths[b];
                for (var c = 0; c < width; c++)
                {
                    curveToBindingIndex[start + c] = b;
                }
            }
        }

        bool TryFindBindingIndex(int curveIndex, out int bindingIdx)
        {
            if ((uint)curveIndex >= (uint)totalCurveSlots)
            {
                bindingIdx = -1;
                return false;
            }

            if (curveToBindingIndex != null)
            {
                bindingIdx = curveToBindingIndex[curveIndex];
                return true;
            }

            int lo = 0;
            int hi = bindingCount - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                int start = bindingStartIndices[mid];
                int width = bindingWidths[mid];
                if (curveIndex < start)
                {
                    hi = mid - 1;
                }
                else if (curveIndex >= start + width)
                {
                    lo = mid + 1;
                }
                else
                {
                    bindingIdx = mid;
                    return true;
                }
            }

            bindingIdx = -1;
            return false;
        }

        void ProcessCurveData(int curveIndexInStream, float time, float[] data, int dataOffset, ref int currentIdxOut)
        {
            if (!TryFindBindingIndex(curveIndexInStream, out var bIdx)
                || curveIndexInStream != bindingStartIndices[bIdx])
            {
                currentIdxOut++;
                return;
            }

            if (bindingIsTransform[bIdx])
            {
                var width = bindingWidths[bIdx];
                if (bindingIsValidTransform[bIdx])
                {
                    tracks.AddGenericKeyframe(
                        bindingMeshBones[bIdx],
                        bindingAttributes[bIdx],
                        time,
                        data,
                        currentIdxOut + dataOffset,
                        updateMaxTimeBeforeBoundsCheck);
                    currentIdxOut += width;
                }
                else if (bindingMeshBones[bIdx] >= 0)
                {
                    currentIdxOut++;
                }
                else
                {
                    currentIdxOut += width;
                }
            }
            else
            {
                int sampleIndex = currentIdxOut + dataOffset;
                if (scalarTracks?[bIdx] is { } scalarTrack && (uint)sampleIndex < (uint)data.Length)
                {
                    scalarTrack.AddSample(time, data[sampleIndex]);
                }

                currentIdxOut++;
            }
        }

        if (innerClip.m_StreamedClip != null
            && innerClip.m_StreamedClip.curveCount > 0
            && innerClip.m_StreamedClip.data != null
            && innerClip.m_StreamedClip.data.Length > 0)
        {
            var streamLimit = (int)Math.Min(innerClip.m_StreamedClip.curveCount, (uint)totalCurveSlots);
            if (streamLimit > 0)
            {
                var neededStreamCurves = new bool[streamLimit];
                var anyNeeded = false;
                for (var bIdx = 0; bIdx < bindingCount; bIdx++)
                {
                    var start = bindingStartIndices[bIdx];
                    if (start >= streamLimit)
                    {
                        break;
                    }

                    if (scalarTracks?[bIdx] != null)
                    {
                        neededStreamCurves[start] = true;
                        anyNeeded = true;
                        continue;
                    }

                    if (!bindingIsValidTransform[bIdx])
                    {
                        continue;
                    }

                    var end = Math.Min(start + bindingWidths[bIdx], streamLimit);
                    for (var c = start; c < end; c++)
                    {
                        neededStreamCurves[c] = true;
                        anyNeeded = true;
                    }
                }

                if (anyNeeded)
                {
                    var streamedEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(
                        innerClip.m_StreamedClip,
                        idx => (uint)idx < (uint)neededStreamCurves.Length && neededStreamCurves[idx]);
                    if (streamedEval.HasAnyKeys)
                    {
                        var tempValues = new float[4];
                        var bindingTimes = new List<float>();
                        const float dtStep = 1f / 30f;

                        for (var bIdx = 0; bIdx < bindingCount; bIdx++)
                        {
                            var start = bindingStartIndices[bIdx];
                            if (start >= streamLimit)
                            {
                                break;
                            }

                            if (scalarTracks?[bIdx] is { } scalarTrack
                                && streamedEval.TryGetCurveKeys(start, out var scalarKeys) && scalarKeys.Count > 0)
                            {
                                var singleCurveEval = streamedEval.CreateSingleCurveEvaluator(start);
                                if (singleCurveEval != null)
                                {
                                    scalarTrack.SetCurve(scalarKeys[^1].Time, singleCurveEval);
                                }
                                continue;
                            }

                            if (!bindingIsValidTransform[bIdx])
                            {
                                continue;
                            }

                            var width = bindingWidths[bIdx];
                            var attr = bindingAttributes[bIdx];
                            var boneIdx = bindingMeshBones[bIdx];
                            bindingTimes.Clear();
                            for (var c = 0; c < width && start + c < streamLimit; c++)
                            {
                                if (streamedEval.TryGetCurveKeys(start + c, out var keys) && keys.Count > 0)
                                {
                                    for (var k = 0; k < keys.Count; k++)
                                    {
                                        bindingTimes.Add(keys[k].Time);
                                    }
                                }
                            }

                            if (bindingTimes.Count == 0)
                            {
                                continue;
                            }

                            bindingTimes.Sort();
                            var uniqueCount = 0;
                            for (var i = 0; i < bindingTimes.Count; i++)
                            {
                                if (uniqueCount == 0 || bindingTimes[i] - bindingTimes[uniqueCount - 1] > 1e-6f)
                                {
                                    bindingTimes[uniqueCount++] = bindingTimes[i];
                                }
                            }

                            var curvatureTol = attr == 4 ? 0.05f : 1e-3f;
                            void EmitStreamedSample(float sampleTime)
                            {
                                for (var c = 0; c < width; c++)
                                {
                                    var fallback = attr == 3
                                        ? 1f
                                        : (attr == 2 && c == 3 ? 1f : 0f);
                                    tempValues[c] = start + c < streamLimit
                                        ? streamedEval.EvaluateOrDefault(start + c, sampleTime, fallback)
                                        : fallback;
                                }

                                tracks.AddGenericKeyframe(
                                    boneIdx,
                                    attr,
                                    sampleTime,
                                    tempValues,
                                    0,
                                    updateMaxTimeBeforeBoundsCheck);
                            }

                            for (var i = 0; i < uniqueCount; i++)
                            {
                                var t0 = bindingTimes[i];
                                var segStepped = true;
                                for (var c = 0; c < width && start + c < streamLimit; c++)
                                {
                                    if (streamedEval.TryEvaluate(start + c, t0, out _, out var compStepped) && !compStepped)
                                    {
                                        segStepped = false;
                                        break;
                                    }
                                }

                                EmitStreamedSample(t0);

                                if (!segStepped && i + 1 < uniqueCount)
                                {
                                    var t1 = bindingTimes[i + 1];
                                    var span = t1 - t0;
                                    if (span > dtStep * 1.25f)
                                    {
                                        var tMid = 0.5f * (t0 + t1);
                                        var needsSubdivision = false;
                                        for (var c = 0; c < width && start + c < streamLimit; c++)
                                        {
                                            var v0 = streamedEval.EvaluateOrDefault(start + c, t0, 0f);
                                            var v1 = streamedEval.EvaluateOrDefault(start + c, t1, 0f);
                                            var vMid = streamedEval.EvaluateOrDefault(start + c, tMid, 0f);
                                            if (MathF.Abs(vMid - 0.5f * (v0 + v1)) > curvatureTol)
                                            {
                                                needsSubdivision = true;
                                                break;
                                            }
                                        }

                                        if (needsSubdivision)
                                        {
                                            var subSteps = Math.Clamp((int)MathF.Ceiling(span / dtStep), 2, 120);
                                            for (var s = 1; s < subSteps; s++)
                                            {
                                                EmitStreamedSample(t0 + span * s / subSteps);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        if (innerClip.m_DenseClip != null && innerClip.m_DenseClip.m_FrameCount > 0 && innerClip.m_DenseClip.m_CurveCount > 0)
        {
            var dense = innerClip.m_DenseClip;
            var streamCount = innerClip.m_StreamedClip?.curveCount ?? 0;
            var denseSampleRate = dense.m_SampleRate > 0f && float.IsFinite(dense.m_SampleRate) ? dense.m_SampleRate : 30f;
            for (var frameIndex = 0; frameIndex < dense.m_FrameCount; frameIndex++)
            {
                var time = dense.m_BeginTime + frameIndex / denseSampleRate;
                var frameOffset = frameIndex * dense.m_CurveCount;
                for (var cIdx = 0; cIdx < dense.m_CurveCount;)
                {
                    ProcessCurveData((int)(streamCount + cIdx), time, dense.m_SampleArray, (int)frameOffset, ref cIdx);
                }
            }
        }

        if (innerClip.m_ConstantClip?.data != null && innerClip.m_ConstantClip.data.Length > 0)
        {
            var constant = innerClip.m_ConstantClip;
            var denseCount = innerClip.m_DenseClip?.m_CurveCount ?? 0;
            var streamCount = innerClip.m_StreamedClip?.curveCount ?? 0;
            var stopTime = constantStopTime is float s && float.IsFinite(s) && s > 1e-6f ? s : 0.0f;
            var passes = stopTime > 1e-6f ? 2 : 1;
            for (var i = 0; i < passes; i++)
            {
                var time = i == 0 ? 0.0f : stopTime;
                for (var cIdx = 0; cIdx < constant.data.Length;)
                {
                    ProcessCurveData((int)(streamCount + denseCount + cIdx), time, constant.data, 0, ref cIdx);
                }
            }
        }
    }

    public static int ExtractHumanoidMuscleTracks(
        AnimationClip clip,
        Avatar avatar,
        AvatarMeshSkeletonData skeleton,
        Dictionary<string, int> meshBonePathToIdx,
        Func<int, bool> shouldUseBone,
        AnimationTrackSet tracks,
        bool targetAvatarNodeIndices = false)
    {
        if (clip == null || avatar?.m_Avatar?.m_AvatarSkeleton?.m_ID == null || skeleton == null)
        {
            return 0;
        }

        var decodedTracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);
        if (decodedTracks.Count == 0)
        {
            return 0;
        }

        var skelIds = avatar.m_Avatar.m_AvatarSkeleton.m_ID;
        Dictionary<int, int>? skelNodeToMeshBone = null;
        if (!targetAvatarNodeIndices)
        {
            skelNodeToMeshBone = new Dictionary<int, int>(skeleton.MeshBoneToSkelNode.Length);
            for (var mb = 0; mb < skeleton.MeshBoneToSkelNode.Length; mb++)
            {
                var sn = skeleton.MeshBoneToSkelNode[mb];
                if (sn >= 0)
                {
                    skelNodeToMeshBone[sn] = mb;
                }
            }
        }

        var addedTracks = 0;
        for (var i = 0; i < decodedTracks.Count; i++)
        {
            var decoded = decodedTracks[i];
            int targetIdx = -1;
            if (targetAvatarNodeIndices)
            {
                if (decoded.AvatarNodeIndex >= 0 && decoded.AvatarNodeIndex < skeleton.AvatarNodeCount)
                {
                    targetIdx = decoded.AvatarNodeIndex;
                }
                else if (decoded.AvatarNodeIndex >= 0 && decoded.AvatarNodeIndex < skelIds.Length
                    && skeleton.AvatarNodeHashToIdx.TryGetValue(skelIds[decoded.AvatarNodeIndex], out var byHash))
                {
                    targetIdx = byHash;
                }
                else if (!string.IsNullOrEmpty(decoded.BonePath)
                    && MeshPreviewSkeletonBuilder.TryResolvePathAlias(meshBonePathToIdx, decoded.BonePath, out var byPath))
                {
                    targetIdx = byPath;
                }
            }
            else if (!skelNodeToMeshBone!.TryGetValue(decoded.AvatarNodeIndex, out targetIdx))
            {
                if (decoded.AvatarNodeIndex >= 0 && decoded.AvatarNodeIndex < skelIds.Length
                    && skeleton.MeshBoneHashToIdx.TryGetValue(skelIds[decoded.AvatarNodeIndex], out var byHash))
                {
                    targetIdx = byHash;
                }
                else if (!string.IsNullOrEmpty(decoded.BonePath)
                    && MeshPreviewSkeletonBuilder.TryResolvePathAlias(meshBonePathToIdx, decoded.BonePath, out var byPath))
                {
                    targetIdx = byPath;
                }
            }

            if (targetIdx < 0 || !shouldUseBone(targetIdx))
            {
                continue;
            }

            bool addedAny = false;
            if (!tracks.PosTracks.ContainsKey(targetIdx) && decoded.Translations.Count > 0)
            {
                for (var k = 0; k < decoded.Translations.Count; k++)
                {
                    var kf = decoded.Translations[k];
                    tracks.AddPosition(targetIdx, kf.time, MeshPreviewSkeletonBuilder.ToOtkVector3(kf.value));
                }
                addedAny = true;
            }

            if (!tracks.RotTracks.ContainsKey(targetIdx) && decoded.Rotations.Count > 0)
            {
                for (var k = 0; k < decoded.Rotations.Count; k++)
                {
                    var kf = decoded.Rotations[k];
                    tracks.AddRotation(targetIdx, kf.time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(kf.value));
                }
                addedAny = true;
            }

            if (addedAny)
            {
                addedTracks++;
            }
        }

        return addedTracks;
    }

    public static bool EvaluateFramesFromTracks(
        Mesh mesh,
        global::OpenTK.Mathematics.Vector3[] restBonePositions,
        int[] meshParentIndices,
        string[] meshBoneNames,
        global::OpenTK.Mathematics.Matrix4[] bindPoseInverses,
        bool[] deformChainMask,
        bool[] weightedBoneMask,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> posTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> rotTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> scaleTracks,
        float sampleRate,
        float maxTime,
        XForm[]? avatarDefaultPose,
        int[]? meshBoneToSkelNode,
        bool useCeilingFrameCount,
        bool failIfAllTracksFiltered,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out float resolvedSampleRate,
        out string reason)
    {
        allFrames = Array.Empty<global::OpenTK.Mathematics.Vector3[]>();
        allBoneMatrices = Array.Empty<global::OpenTK.Mathematics.Matrix4[]>();
        renderParentIndices = Array.Empty<int>();
        resolvedSampleRate = sampleRate;
        reason = string.Empty;

        var meshBoneCount = Math.Min(mesh.m_BindPose?.Length ?? 0, Math.Min(restBonePositions.Length, meshParentIndices.Length));
        if (meshBoneCount == 0)
        {
            reason = "No bones available for frame generation.";
            return false;
        }

        var bindPoses = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
        for (var i = 0; i < meshBoneCount; i++)
        {
            try { bindPoses[i] = bindPoseInverses[i].Inverted(); }
            catch { bindPoses[i] = global::OpenTK.Mathematics.Matrix4.Identity; }
        }

        var restLocals = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
        var restLocalPos = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
        var restLocalRot = new global::OpenTK.Mathematics.Quaternion[meshBoneCount];
        var restLocalScale = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
        for (var i = 0; i < meshBoneCount; i++)
        {
            var skelIdx = meshBoneToSkelNode != null && i < meshBoneToSkelNode.Length
                ? meshBoneToSkelNode[i]
                : -1;
            if (avatarDefaultPose != null && skelIdx >= 0 && skelIdx < avatarDefaultPose.Length)
            {
                var xform = avatarDefaultPose[skelIdx];
                restLocalPos[i] = MeshPreviewSkeletonBuilder.ToOtkVector3(xform.t);
                restLocalRot[i] = MeshPreviewSkeletonBuilder.ToOtkQuaternion(xform.q);
                restLocalScale[i] = MeshPreviewSkeletonBuilder.ToOtkVector3(xform.s);
                restLocals[i] = MeshPreviewSkeletonBuilder.CreateLocalMatrix(
                    restLocalPos[i],
                    restLocalRot[i],
                    restLocalScale[i]);
            }
            else
            {
                var pIdx = meshParentIndices[i];
                var localMat = pIdx >= 0 && pIdx < meshBoneCount
                    ? bindPoseInverses[i] * bindPoses[pIdx]
                    : bindPoseInverses[i];
                restLocals[i] = localMat;
                restLocalPos[i] = localMat.ExtractTranslation();
                restLocalRot[i] = localMat.ExtractRotation();
                restLocalScale[i] = localMat.ExtractScale();
            }
        }

        var restMin = new global::OpenTK.Mathematics.Vector3(float.MaxValue);
        var restMax = new global::OpenTK.Mathematics.Vector3(float.MinValue);
        for (var i = 0; i < meshBoneCount; i++)
        {
            var restPosition = restBonePositions[i];
            if (!MeshPreviewSkeletonBuilder.IsFiniteVector(restPosition))
            {
                continue;
            }

            restMin = global::OpenTK.Mathematics.Vector3.ComponentMin(restMin, restPosition);
            restMax = global::OpenTK.Mathematics.Vector3.ComponentMax(restMax, restPosition);
        }

        var restExtent = (restMax - restMin).Length;
        if (!float.IsFinite(restExtent) || restExtent <= 0)
        {
            restExtent = 1f;
        }

        var localPositionLimit = Math.Max(1f, restExtent * 2f);
        foreach (var item in posTracks.ToArray())
        {
            var boneIdx = item.Key;
            if (boneIdx < 0 || boneIdx >= meshBoneCount || meshParentIndices[boneIdx] < 0)
            {
                continue;
            }

            var restLocalPosition = restLocalPos[boneIdx];
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value) || (x.value - restLocalPosition).Length > localPositionLimit))
            {
                posTracks.Remove(boneIdx);
            }
        }

        foreach (var item in scaleTracks.ToArray())
        {
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value)
                || x.value.X <= 0f || x.value.Y <= 0f || x.value.Z <= 0f
                || Math.Abs(x.value.X) > 10f || Math.Abs(x.value.Y) > 10f || Math.Abs(x.value.Z) > 10f))
            {
                scaleTracks.Remove(item.Key);
            }
        }

        if (failIfAllTracksFiltered && posTracks.Count == 0 && rotTracks.Count == 0 && scaleTracks.Count == 0)
        {
            reason = "All extracted tracks were rejected by safety filters.";
            return false;
        }

        if (sampleRate <= 0f || !float.IsFinite(sampleRate))
        {
            sampleRate = 30f;
        }

        resolvedSampleRate = sampleRate;
        if (maxTime <= 0f || !float.IsFinite(maxTime))
        {
            maxTime = 1f;
        }

        var frameCount = useCeilingFrameCount
            ? Math.Max(1, (int)Math.Ceiling(maxTime * sampleRate))
            : Math.Max(1, (int)(maxTime * sampleRate));

        var densePosTracks = BuildDenseTrackArray(posTracks, meshBoneCount);
        var denseRotTracks = BuildDenseTrackArray(rotTracks, meshBoneCount);
        var denseScaleTracks = BuildDenseTrackArray(scaleTracks, meshBoneCount);
        var posCursors = new int[meshBoneCount];
        var rotCursors = new int[meshBoneCount];
        var scaleCursors = new int[meshBoneCount];
        var modelMatrices = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
        var modelResolved = new bool[meshBoneCount];
        var modelVisiting = new bool[meshBoneCount];
        var restWorldMatrices = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
        var restWorldPositions = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
        var restResolved = new bool[meshBoneCount];
        var boneAnimated = ComputeSubtreeAnimatedMask(meshBoneCount, meshParentIndices, densePosTracks, denseRotTracks, denseScaleTracks);

        global::OpenTK.Mathematics.Matrix4 GetRestWorldMatrix(int bIdx)
        {
            if (restResolved[bIdx])
            {
                return restWorldMatrices[bIdx];
            }

            restResolved[bIdx] = true;
            var pIdx = meshParentIndices[bIdx];
            var world = pIdx >= 0 && pIdx != bIdx && pIdx < meshBoneCount
                ? restLocals[bIdx] * GetRestWorldMatrix(pIdx)
                : restLocals[bIdx];
            restWorldMatrices[bIdx] = world;
            restWorldPositions[bIdx] = world.ExtractTranslation();
            return world;
        }

        for (var i = 0; i < meshBoneCount; i++)
        {
            GetRestWorldMatrix(i);
        }

        allFrames = new global::OpenTK.Mathematics.Vector3[frameCount][];
        allBoneMatrices = new global::OpenTK.Mathematics.Matrix4[frameCount][];
        for (var f = 0; f < frameCount; f++)
        {
            var t = f / sampleRate;
            var framePositions = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
            var frameMatrices = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
            Array.Clear(modelResolved, 0, meshBoneCount);
            Array.Clear(modelVisiting, 0, meshBoneCount);

            global::OpenTK.Mathematics.Matrix4 GetModelMatrix(int bIdx)
            {
                if (modelResolved[bIdx])
                {
                    return modelMatrices[bIdx];
                }

                if (!boneAnimated[bIdx])
                {
                    modelMatrices[bIdx] = restWorldMatrices[bIdx];
                    modelResolved[bIdx] = true;
                    return modelMatrices[bIdx];
                }

                if (modelVisiting[bIdx])
                {
                    return restLocals[bIdx];
                }

                modelVisiting[bIdx] = true;
                var localMat = restLocals[bIdx];
                var pTrack = densePosTracks[bIdx];
                var rTrack = denseRotTracks[bIdx];
                var sTrack = denseScaleTracks[bIdx];
                if (pTrack != null || rTrack != null || sTrack != null)
                {
                    var pos = pTrack != null ? AnimationTrackSet.SampleVec3Track(pTrack, t, ref posCursors[bIdx]) : restLocalPos[bIdx];
                    var rot = rTrack != null ? AnimationTrackSet.SampleQuatTrack(rTrack, t, ref rotCursors[bIdx]) : restLocalRot[bIdx];
                    var scale = sTrack != null ? AnimationTrackSet.SampleVec3Track(sTrack, t, ref scaleCursors[bIdx]) : restLocalScale[bIdx];
                    localMat = MeshPreviewSkeletonBuilder.CreateLocalMatrix(pos, rot, scale);
                }

                var pIdx = meshParentIndices[bIdx];
                var worldMat = pIdx >= 0 && pIdx != bIdx && pIdx < meshBoneCount
                    ? localMat * GetModelMatrix(pIdx)
                    : localMat;

                modelVisiting[bIdx] = false;
                modelMatrices[bIdx] = worldMat;
                modelResolved[bIdx] = true;
                return worldMat;
            }

            for (var meshBoneIdx = 0; meshBoneIdx < meshBoneCount; meshBoneIdx++)
            {
                if (!boneAnimated[meshBoneIdx])
                {
                    frameMatrices[meshBoneIdx] = restWorldMatrices[meshBoneIdx];
                    framePositions[meshBoneIdx] = restWorldPositions[meshBoneIdx];
                }
                else
                {
                    var mat = GetModelMatrix(meshBoneIdx);
                    framePositions[meshBoneIdx] = mat.ExtractTranslation();
                    frameMatrices[meshBoneIdx] = mat;
                }
            }

            allFrames[f] = framePositions;
            allBoneMatrices[f] = frameMatrices;
        }

        renderParentIndices = meshParentIndices.Take(meshBoneCount).ToArray();
        var hiddenRenderBones = new bool[meshBoneCount];
        for (var i = 0; i < meshBoneCount; i++)
        {
            var boneName = i < meshBoneNames.Length ? meshBoneNames[i] : string.Empty;
            if (!deformChainMask[i] || (!weightedBoneMask[i] && MeshPreviewSkeletonBuilder.IsAuxiliaryAnimationBone(boneName)))
            {
                hiddenRenderBones[i] = true;
                renderParentIndices[i] = -1;
            }
        }

        var maxRestEdge = 0f;
        for (var i = 0; i < meshBoneCount; i++)
        {
            var parentIdx = meshParentIndices[i];
            if (parentIdx >= 0 && parentIdx < meshBoneCount
                && MeshPreviewSkeletonBuilder.IsFiniteVector(restBonePositions[i])
                && MeshPreviewSkeletonBuilder.IsFiniteVector(restBonePositions[parentIdx]))
            {
                maxRestEdge = Math.Max(maxRestEdge, (restBonePositions[i] - restBonePositions[parentIdx]).Length);
            }
        }

        var edgeLimit = Math.Max(Math.Max(maxRestEdge * 8f, restExtent * 1.5f), 0.5f);
        for (var i = 0; i < meshBoneCount; i++)
        {
            var parentIdx = meshParentIndices[i];
            if (parentIdx < 0 || parentIdx >= meshBoneCount)
            {
                continue;
            }

            foreach (var frame in allFrames)
            {
                if (!MeshPreviewSkeletonBuilder.IsFiniteVector(frame[i])
                    || !MeshPreviewSkeletonBuilder.IsFiniteVector(frame[parentIdx])
                    || (frame[i] - frame[parentIdx]).Length > edgeLimit)
                {
                    hiddenRenderBones[i] = true;
                    renderParentIndices[i] = -1;
                    break;
                }
            }
        }

        for (var f = 0; f < allFrames.Length; f++)
        {
            for (var i = 0; i < meshBoneCount; i++)
            {
                if (!hiddenRenderBones[i])
                {
                    continue;
                }

                var parentIdx = meshParentIndices[i];
                allFrames[f][i] = parentIdx >= 0 && parentIdx < meshBoneCount
                    ? allFrames[f][parentIdx]
                    : restBonePositions[i];
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates forward kinematics across the FULL Avatar skeleton hierarchy (including intermediate
    /// non-mesh parent nodes such as root rotation/scale containers and un-weighted parent bones)
    /// and projects the resulting world transforms onto each mesh bone for accurate skinning.
    /// </summary>
    public static bool EvaluateFramesFromAvatarSkeletonTracks(
        Mesh mesh,
        AvatarMeshSkeletonData skeleton,
        XForm[] avatarDefaultPose,
        bool[] deformChainMask,
        bool[] weightedBoneMask,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> posTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> rotTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> scaleTracks,
        float sampleRate,
        float maxTime,
        bool useCeilingFrameCount,
        bool failIfAllTracksFiltered,
        out global::OpenTK.Mathematics.Vector3[][] allFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allBoneMatrices,
        out int[] renderParentIndices,
        out float resolvedSampleRate,
        out string reason)
    {
        allFrames = Array.Empty<global::OpenTK.Mathematics.Vector3[]>();
        allBoneMatrices = Array.Empty<global::OpenTK.Mathematics.Matrix4[]>();
        renderParentIndices = Array.Empty<int>();
        resolvedSampleRate = sampleRate;
        reason = string.Empty;

        var meshBoneCount = Math.Min(mesh.m_BindPose?.Length ?? 0, Math.Min(skeleton.MeshBoneCount, skeleton.MeshParentIndices.Length));
        var skelCount = skeleton.AvatarNodeCount;
        if (meshBoneCount == 0 || skelCount == 0 || avatarDefaultPose.Length == 0)
        {
            reason = "No Avatar skeleton nodes available for frame generation.";
            return false;
        }

        var avatarParents = skeleton.AvatarParentIndices;
        var skelRestPos = new global::OpenTK.Mathematics.Vector3[skelCount];
        var skelRestRot = new global::OpenTK.Mathematics.Quaternion[skelCount];
        var skelRestScale = new global::OpenTK.Mathematics.Vector3[skelCount];
        var skelRestLocals = new global::OpenTK.Mathematics.Matrix4[skelCount];
        for (var s = 0; s < skelCount; s++)
        {
            if (s < avatarDefaultPose.Length && avatarDefaultPose[s] != null)
            {
                var xf = avatarDefaultPose[s];
                skelRestPos[s] = MeshPreviewSkeletonBuilder.ToOtkVector3(xf.t);
                skelRestRot[s] = MeshPreviewSkeletonBuilder.ToOtkQuaternion(xf.q);
                skelRestScale[s] = MeshPreviewSkeletonBuilder.ToOtkVector3(xf.s);
                skelRestLocals[s] = MeshPreviewSkeletonBuilder.CreateLocalMatrix(skelRestPos[s], skelRestRot[s], skelRestScale[s]);
            }
            else
            {
                skelRestPos[s] = global::OpenTK.Mathematics.Vector3.Zero;
                skelRestRot[s] = global::OpenTK.Mathematics.Quaternion.Identity;
                skelRestScale[s] = global::OpenTK.Mathematics.Vector3.One;
                skelRestLocals[s] = global::OpenTK.Mathematics.Matrix4.Identity;
            }
        }

        // Compute rest world transforms in Avatar space for accurate scale-matched safety & render edge thresholds.
        var skelRestWorlds = new global::OpenTK.Mathematics.Matrix4?[skelCount];
        var restVisiting = new bool[skelCount];
        global::OpenTK.Mathematics.Matrix4 GetSkelRestWorld(int s)
        {
            if (skelRestWorlds[s] is global::OpenTK.Mathematics.Matrix4 cached)
            {
                return cached;
            }

            if (restVisiting[s])
            {
                return skelRestLocals[s];
            }

            restVisiting[s] = true;
            var p = s < avatarParents.Length ? avatarParents[s] : -1;
            var world = p >= 0 && p < skelCount && p != s
                ? skelRestLocals[s] * GetSkelRestWorld(p)
                : skelRestLocals[s];
            restVisiting[s] = false;
            skelRestWorlds[s] = world;
            return world;
        }

        var avatarRestBonePositions = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
        var restMin = new global::OpenTK.Mathematics.Vector3(float.MaxValue);
        var restMax = new global::OpenTK.Mathematics.Vector3(float.MinValue);
        var hasUnmappedMeshBone = false;
        for (var mb = 0; mb < meshBoneCount; mb++)
        {
            var skelIdx = mb < skeleton.MeshBoneToSkelNode.Length ? skeleton.MeshBoneToSkelNode[mb] : -1;
            global::OpenTK.Mathematics.Vector3 pos;
            if (skelIdx >= 0 && skelIdx < skelCount)
            {
                pos = GetSkelRestWorld(skelIdx).ExtractTranslation();
            }
            else
            {
                hasUnmappedMeshBone = true;
                pos = mb < skeleton.RestBonePositions.Length ? skeleton.RestBonePositions[mb] : global::OpenTK.Mathematics.Vector3.Zero;
            }

            avatarRestBonePositions[mb] = pos;
            if (MeshPreviewSkeletonBuilder.IsFiniteVector(pos))
            {
                restMin = global::OpenTK.Mathematics.Vector3.ComponentMin(restMin, pos);
                restMax = global::OpenTK.Mathematics.Vector3.ComponentMax(restMax, pos);
            }
        }

        var restExtent = float.IsFinite(restMin.X) && float.IsFinite(restMax.X)
            ? (restMax - restMin).Length
            : 1f;
        if (!float.IsFinite(restExtent) || restExtent <= 0f)
        {
            restExtent = 1f;
        }

        foreach (var item in posTracks.ToArray())
        {
            var nodeIdx = item.Key;
            if (nodeIdx < 0 || nodeIdx >= skelCount)
            {
                posTracks.Remove(nodeIdx);
                continue;
            }

            var p = nodeIdx < avatarParents.Length ? avatarParents[nodeIdx] : -1;
            if (p < 0 || p >= skelCount)
            {
                continue;
            }

            var parentWorld = GetSkelRestWorld(p);
            var sx = parentWorld.Row0.Xyz.Length;
            var sy = parentWorld.Row1.Xyz.Length;
            var sz = parentWorld.Row2.Xyz.Length;
            var minParentScale = Math.Min(sx, Math.Min(sy, sz));
            var safeParentScale = float.IsFinite(minParentScale) && minParentScale > 1e-4f ? minParentScale : 1f;
            var localPositionLimit = Math.Max(1f, (restExtent * 2f) / safeParentScale);

            var restLocalPosition = skelRestPos[nodeIdx];
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value) || (x.value - restLocalPosition).Length > localPositionLimit))
            {
                posTracks.Remove(nodeIdx);
            }
        }

        foreach (var item in scaleTracks.ToArray())
        {
            var nodeIdx = item.Key;
            if (nodeIdx < 0 || nodeIdx >= skelCount)
            {
                scaleTracks.Remove(nodeIdx);
                continue;
            }

            var restScale = skelRestScale[nodeIdx];
            var restScaleMag = Math.Max(Math.Abs(restScale.X), Math.Max(Math.Abs(restScale.Y), Math.Abs(restScale.Z)));
            var maxScaleLimit = Math.Max(10f, float.IsFinite(restScaleMag) ? restScaleMag * 10f : 10f);
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value)
                || x.value.X <= 0f || x.value.Y <= 0f || x.value.Z <= 0f
                || Math.Abs(x.value.X) > maxScaleLimit || Math.Abs(x.value.Y) > maxScaleLimit || Math.Abs(x.value.Z) > maxScaleLimit))
            {
                scaleTracks.Remove(nodeIdx);
            }
        }

        if (failIfAllTracksFiltered && posTracks.Count == 0 && rotTracks.Count == 0 && scaleTracks.Count == 0)
        {
            reason = "All extracted tracks were rejected by safety filters.";
            return false;
        }

        global::OpenTK.Mathematics.Matrix4[]? unmappedMeshRestLocals = null;
        if (hasUnmappedMeshBone)
        {
            var bindPoses = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
            for (var i = 0; i < meshBoneCount; i++)
            {
                try { bindPoses[i] = skeleton.BindPoseInverses[i].Inverted(); }
                catch { bindPoses[i] = global::OpenTK.Mathematics.Matrix4.Identity; }
            }

            unmappedMeshRestLocals = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
            for (var i = 0; i < meshBoneCount; i++)
            {
                var pIdx = skeleton.MeshParentIndices[i];
                unmappedMeshRestLocals[i] = pIdx >= 0 && pIdx < meshBoneCount
                    ? skeleton.BindPoseInverses[i] * bindPoses[pIdx]
                    : skeleton.BindPoseInverses[i];
            }
        }

        if (sampleRate <= 0f || !float.IsFinite(sampleRate))
        {
            sampleRate = 30f;
        }

        resolvedSampleRate = sampleRate;
        if (maxTime <= 0f || !float.IsFinite(maxTime))
        {
            maxTime = 1f;
        }

        var frameCount = useCeilingFrameCount
            ? Math.Max(1, (int)Math.Ceiling(maxTime * sampleRate))
            : Math.Max(1, (int)(maxTime * sampleRate));

        allFrames = new global::OpenTK.Mathematics.Vector3[frameCount][];
        allBoneMatrices = new global::OpenTK.Mathematics.Matrix4[frameCount][];

        var densePosTracks = BuildDenseTrackArray(posTracks, skelCount);
        var denseRotTracks = BuildDenseTrackArray(rotTracks, skelCount);
        var denseScaleTracks = BuildDenseTrackArray(scaleTracks, skelCount);
        var posCursors = new int[skelCount];
        var rotCursors = new int[skelCount];
        var scaleCursors = new int[skelCount];
        var skelAnimated = ComputeSubtreeAnimatedMask(skelCount, avatarParents, densePosTracks, denseRotTracks, denseScaleTracks);

        var skelRestWorldVals = new global::OpenTK.Mathematics.Matrix4[skelCount];
        for (var s = 0; s < skelCount; s++)
        {
            skelRestWorldVals[s] = GetSkelRestWorld(s);
        }

        var skelWorldMatrices = new global::OpenTK.Mathematics.Matrix4[skelCount];
        var skelResolved = new bool[skelCount];
        var visiting = new bool[skelCount];
        var meshResolved = new bool[meshBoneCount];

        var meshBoneAnimated = new bool[meshBoneCount];
        var meshRestWorldVals = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];
        var meshRestWorldPos = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
        var meshRestResolved = new bool[meshBoneCount];
        global::OpenTK.Mathematics.Matrix4 GetMeshRestWorld(int mb)
        {
            if (meshRestResolved[mb])
            {
                return meshRestWorldVals[mb];
            }

            meshRestResolved[mb] = true;
            var skelIdx = mb < skeleton.MeshBoneToSkelNode.Length ? skeleton.MeshBoneToSkelNode[mb] : -1;
            global::OpenTK.Mathematics.Matrix4 mat;
            if (skelIdx >= 0 && skelIdx < skelCount)
            {
                mat = skelRestWorldVals[skelIdx];
                meshBoneAnimated[mb] = skelAnimated[skelIdx];
            }
            else
            {
                var localMat = unmappedMeshRestLocals != null ? unmappedMeshRestLocals[mb] : skeleton.BindPoseInverses[mb];
                var pIdx = skeleton.MeshParentIndices[mb];
                if (pIdx >= 0 && pIdx != mb && pIdx < meshBoneCount)
                {
                    mat = localMat * GetMeshRestWorld(pIdx);
                    meshBoneAnimated[mb] = meshBoneAnimated[pIdx];
                }
                else
                {
                    mat = localMat;
                }
            }

            meshRestWorldVals[mb] = mat;
            meshRestWorldPos[mb] = mat.ExtractTranslation();
            return mat;
        }

        for (var mb = 0; mb < meshBoneCount; mb++)
        {
            GetMeshRestWorld(mb);
        }

        for (var f = 0; f < frameCount; f++)
        {
            var t = f / sampleRate;
            Array.Clear(skelResolved, 0, skelCount);
            Array.Clear(visiting, 0, skelCount);
            Array.Clear(meshResolved, 0, meshBoneCount);

            global::OpenTK.Mathematics.Matrix4 GetSkelModelMatrix(int sIdx)
            {
                if (skelResolved[sIdx])
                {
                    return skelWorldMatrices[sIdx];
                }

                if (!skelAnimated[sIdx])
                {
                    skelWorldMatrices[sIdx] = skelRestWorldVals[sIdx];
                    skelResolved[sIdx] = true;
                    return skelWorldMatrices[sIdx];
                }

                if (visiting[sIdx])
                {
                    return skelRestLocals[sIdx];
                }

                visiting[sIdx] = true;
                var localMat = skelRestLocals[sIdx];
                var pTrack = densePosTracks[sIdx];
                var rTrack = denseRotTracks[sIdx];
                var sTrack = denseScaleTracks[sIdx];
                if (pTrack != null || rTrack != null || sTrack != null)
                {
                    var pos = pTrack != null ? AnimationTrackSet.SampleVec3Track(pTrack, t, ref posCursors[sIdx]) : skelRestPos[sIdx];
                    var rot = rTrack != null ? AnimationTrackSet.SampleQuatTrack(rTrack, t, ref rotCursors[sIdx]) : skelRestRot[sIdx];
                    var scale = sTrack != null ? AnimationTrackSet.SampleVec3Track(sTrack, t, ref scaleCursors[sIdx]) : skelRestScale[sIdx];
                    localMat = MeshPreviewSkeletonBuilder.CreateLocalMatrix(pos, rot, scale);
                }

                var p = sIdx < avatarParents.Length ? avatarParents[sIdx] : -1;
                var worldMat = p >= 0 && p < skelCount && p != sIdx
                    ? localMat * GetSkelModelMatrix(p)
                    : localMat;

                visiting[sIdx] = false;
                skelWorldMatrices[sIdx] = worldMat;
                skelResolved[sIdx] = true;
                return worldMat;
            }

            var framePositions = new global::OpenTK.Mathematics.Vector3[meshBoneCount];
            var frameMatrices = new global::OpenTK.Mathematics.Matrix4[meshBoneCount];

            global::OpenTK.Mathematics.Matrix4 GetMeshBoneMatrix(int mb)
            {
                if (meshResolved[mb])
                {
                    return frameMatrices[mb];
                }

                if (!meshBoneAnimated[mb])
                {
                    frameMatrices[mb] = meshRestWorldVals[mb];
                    framePositions[mb] = meshRestWorldPos[mb];
                    meshResolved[mb] = true;
                    return frameMatrices[mb];
                }

                var skelIdx = mb < skeleton.MeshBoneToSkelNode.Length ? skeleton.MeshBoneToSkelNode[mb] : -1;
                global::OpenTK.Mathematics.Matrix4 mat;
                if (skelIdx >= 0 && skelIdx < skelCount)
                {
                    mat = GetSkelModelMatrix(skelIdx);
                }
                else
                {
                    var localMat = unmappedMeshRestLocals != null ? unmappedMeshRestLocals[mb] : skeleton.BindPoseInverses[mb];
                    var pIdx = skeleton.MeshParentIndices[mb];
                    meshResolved[mb] = true;
                    mat = pIdx >= 0 && pIdx != mb && pIdx < meshBoneCount
                        ? localMat * GetMeshBoneMatrix(pIdx)
                        : localMat;
                }

                frameMatrices[mb] = mat;
                framePositions[mb] = mat.ExtractTranslation();
                meshResolved[mb] = true;
                return mat;
            }

            for (var mb = 0; mb < meshBoneCount; mb++)
            {
                GetMeshBoneMatrix(mb);
            }

            allFrames[f] = framePositions;
            allBoneMatrices[f] = frameMatrices;
        }

        var meshParentIndices = skeleton.MeshParentIndices;
        var meshBoneNames = skeleton.MeshBoneNames;
        renderParentIndices = meshParentIndices.Take(meshBoneCount).ToArray();
        var hiddenRenderBones = new bool[meshBoneCount];
        for (var i = 0; i < meshBoneCount; i++)
        {
            var boneName = i < meshBoneNames.Length ? meshBoneNames[i] : string.Empty;
            if (!deformChainMask[i] || (!weightedBoneMask[i] && MeshPreviewSkeletonBuilder.IsAuxiliaryAnimationBone(boneName)))
            {
                hiddenRenderBones[i] = true;
                renderParentIndices[i] = -1;
            }
        }

        var maxRestEdge = 0f;
        for (var i = 0; i < meshBoneCount; i++)
        {
            var parentIdx = meshParentIndices[i];
            if (parentIdx >= 0 && parentIdx < meshBoneCount
                && MeshPreviewSkeletonBuilder.IsFiniteVector(avatarRestBonePositions[i])
                && MeshPreviewSkeletonBuilder.IsFiniteVector(avatarRestBonePositions[parentIdx]))
            {
                maxRestEdge = Math.Max(maxRestEdge, (avatarRestBonePositions[i] - avatarRestBonePositions[parentIdx]).Length);
            }
        }

        var edgeLimit = Math.Max(Math.Max(maxRestEdge * 8f, restExtent * 1.5f), 0.5f);
        for (var i = 0; i < meshBoneCount; i++)
        {
            var parentIdx = meshParentIndices[i];
            if (parentIdx < 0 || parentIdx >= meshBoneCount)
            {
                continue;
            }

            foreach (var frame in allFrames)
            {
                if (!MeshPreviewSkeletonBuilder.IsFiniteVector(frame[i])
                    || !MeshPreviewSkeletonBuilder.IsFiniteVector(frame[parentIdx])
                    || (frame[i] - frame[parentIdx]).Length > edgeLimit)
                {
                    hiddenRenderBones[i] = true;
                    renderParentIndices[i] = -1;
                    break;
                }
            }
        }

        for (var f = 0; f < allFrames.Length; f++)
        {
            for (var i = 0; i < meshBoneCount; i++)
            {
                if (!hiddenRenderBones[i])
                {
                    continue;
                }

                var parentIdx = meshParentIndices[i];
                allFrames[f][i] = parentIdx >= 0 && parentIdx < meshBoneCount
                    ? allFrames[f][parentIdx]
                    : avatarRestBonePositions[i];
            }
        }

        return true;
    }

    public static int ExtractHumanoidMuscleTracksForAvatarSkeleton(
        AnimationClip clip,
        Avatar avatar,
        AvatarDefaultSkeletonData skeleton,
        Func<int, bool> shouldUseNode,
        AnimationTrackSet tracks)
    {
        if (clip == null || avatar?.m_Avatar?.m_AvatarSkeleton?.m_ID == null || skeleton == null)
        {
            return 0;
        }

        var decodedTracks = HumanoidMuscleDecoder.DecodeHumanoidClip(clip, avatar);
        if (decodedTracks.Count == 0)
        {
            return 0;
        }

        var skelIds = avatar.m_Avatar.m_AvatarSkeleton.m_ID;
        var addedTracks = 0;
        for (var i = 0; i < decodedTracks.Count; i++)
        {
            var decoded = decodedTracks[i];
            int targetIdx = -1;
            if (decoded.AvatarNodeIndex >= 0 && decoded.AvatarNodeIndex < skeleton.NodeCount)
            {
                targetIdx = decoded.AvatarNodeIndex;
            }
            else if (decoded.AvatarNodeIndex >= 0 && decoded.AvatarNodeIndex < skelIds.Length
                && skeleton.NodeHashToIdx.TryGetValue(skelIds[decoded.AvatarNodeIndex], out var byHash))
            {
                targetIdx = byHash;
            }
            else if (!string.IsNullOrEmpty(decoded.BonePath)
                && MeshPreviewSkeletonBuilder.TryResolvePathAlias(skeleton.NodePathToIdx, decoded.BonePath, out var byPath))
            {
                targetIdx = byPath;
            }

            if (targetIdx < 0 || !shouldUseNode(targetIdx))
            {
                continue;
            }

            var addedAny = false;
            if (!tracks.PosTracks.ContainsKey(targetIdx) && decoded.Translations.Count > 0)
            {
                for (var k = 0; k < decoded.Translations.Count; k++)
                {
                    var kf = decoded.Translations[k];
                    tracks.AddPosition(targetIdx, kf.time, MeshPreviewSkeletonBuilder.ToOtkVector3(kf.value));
                }
                addedAny = true;
            }

            if (!tracks.RotTracks.ContainsKey(targetIdx) && decoded.Rotations.Count > 0)
            {
                for (var k = 0; k < decoded.Rotations.Count; k++)
                {
                    var kf = decoded.Rotations[k];
                    tracks.AddRotation(targetIdx, kf.time, MeshPreviewSkeletonBuilder.ToOtkQuaternion(kf.value));
                }
                addedAny = true;
            }

            if (addedAny)
            {
                addedTracks++;
            }
        }

        return addedTracks;
    }

    /// <summary>
    /// Evaluates forward kinematics directly across the FULL Avatar skeleton hierarchy
    /// (without requiring any SkinnedMeshRenderer or m_BindPose), producing world positions
    /// and world matrices for every Avatar node per frame. Used for composite multi-part
    /// skinned+rigid characters as well as rigid-only chain/prop Avatars.
    /// </summary>
    public static bool EvaluateAvatarSkeletonFrames(
        AvatarDefaultSkeletonData skeleton,
        bool[]? activeNodeMask,
        bool[]? deformChainMask,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> posTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Quaternion value)>> rotTracks,
        Dictionary<int, List<(float time, global::OpenTK.Mathematics.Vector3 value)>> scaleTracks,
        float sampleRate,
        float maxTime,
        bool useCeilingFrameCount,
        bool failIfAllTracksFiltered,
        out global::OpenTK.Mathematics.Vector3[][] allNodeFrames,
        out global::OpenTK.Mathematics.Matrix4[][] allNodeWorldMatrices,
        out int[] renderParentIndices,
        out float resolvedSampleRate,
        out string reason)
    {
        allNodeFrames = Array.Empty<global::OpenTK.Mathematics.Vector3[]>();
        allNodeWorldMatrices = Array.Empty<global::OpenTK.Mathematics.Matrix4[]>();
        renderParentIndices = Array.Empty<int>();
        resolvedSampleRate = sampleRate;
        reason = string.Empty;

        var skelCount = skeleton?.NodeCount ?? 0;
        if (skeleton == null || skelCount == 0)
        {
            reason = "No Avatar skeleton nodes available for frame generation.";
            return false;
        }

        var avatarParents = skeleton.ParentIndices;
        var skelRestPos = skeleton.RestLocalPositions;
        var skelRestRot = skeleton.RestLocalRotations;
        var skelRestScale = skeleton.RestLocalScales;
        var skelRestLocals = skeleton.RestLocalMatrices;
        var skelRestWorlds = skeleton.RestWorldMatrices;
        var skelRestWorldPositions = skeleton.RestWorldPositions;

        var restMin = new global::OpenTK.Mathematics.Vector3(float.MaxValue);
        var restMax = new global::OpenTK.Mathematics.Vector3(float.MinValue);
        for (var i = 0; i < skelCount; i++)
        {
            var pos = skelRestWorldPositions[i];
            if (MeshPreviewSkeletonBuilder.IsFiniteVector(pos))
            {
                restMin = global::OpenTK.Mathematics.Vector3.ComponentMin(restMin, pos);
                restMax = global::OpenTK.Mathematics.Vector3.ComponentMax(restMax, pos);
            }
        }

        var restExtent = float.IsFinite(restMin.X) && float.IsFinite(restMax.X)
            ? (restMax - restMin).Length
            : 1f;
        if (!float.IsFinite(restExtent) || restExtent <= 0f)
        {
            restExtent = 1f;
        }

        foreach (var item in posTracks.ToArray())
        {
            var nodeIdx = item.Key;
            if (nodeIdx < 0 || nodeIdx >= skelCount)
            {
                posTracks.Remove(nodeIdx);
                continue;
            }

            var p = nodeIdx < avatarParents.Length ? avatarParents[nodeIdx] : -1;
            if (p < 0 || p >= skelCount)
            {
                continue;
            }

            var parentWorld = skelRestWorlds[p];
            var sx = parentWorld.Row0.Xyz.Length;
            var sy = parentWorld.Row1.Xyz.Length;
            var sz = parentWorld.Row2.Xyz.Length;
            var minParentScale = Math.Min(sx, Math.Min(sy, sz));
            var safeParentScale = float.IsFinite(minParentScale) && minParentScale > 1e-4f ? minParentScale : 1f;
            var localPositionLimit = Math.Max(1f, (restExtent * 2f) / safeParentScale);

            var restLocalPosition = skelRestPos[nodeIdx];
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value) || (x.value - restLocalPosition).Length > localPositionLimit))
            {
                posTracks.Remove(nodeIdx);
            }
        }

        foreach (var item in scaleTracks.ToArray())
        {
            var nodeIdx = item.Key;
            if (nodeIdx < 0 || nodeIdx >= skelCount)
            {
                scaleTracks.Remove(nodeIdx);
                continue;
            }

            var restScale = skelRestScale[nodeIdx];
            var restScaleMag = Math.Max(Math.Abs(restScale.X), Math.Max(Math.Abs(restScale.Y), Math.Abs(restScale.Z)));
            var maxScaleLimit = Math.Max(10f, float.IsFinite(restScaleMag) ? restScaleMag * 10f : 10f);
            if (item.Value.Any(x => !MeshPreviewSkeletonBuilder.IsFiniteVector(x.value)
                || x.value.X <= 0f || x.value.Y <= 0f || x.value.Z <= 0f
                || Math.Abs(x.value.X) > maxScaleLimit || Math.Abs(x.value.Y) > maxScaleLimit || Math.Abs(x.value.Z) > maxScaleLimit))
            {
                scaleTracks.Remove(nodeIdx);
            }
        }

        if (failIfAllTracksFiltered && posTracks.Count == 0 && rotTracks.Count == 0 && scaleTracks.Count == 0)
        {
            reason = "All extracted tracks were rejected by safety filters.";
            return false;
        }

        if (sampleRate <= 0f || !float.IsFinite(sampleRate))
        {
            sampleRate = 30f;
        }

        resolvedSampleRate = sampleRate;
        if (maxTime <= 0f || !float.IsFinite(maxTime))
        {
            maxTime = 1f;
        }

        var frameCount = useCeilingFrameCount
            ? Math.Max(1, (int)Math.Ceiling(maxTime * sampleRate))
            : Math.Max(1, (int)(maxTime * sampleRate));

        allNodeFrames = new global::OpenTK.Mathematics.Vector3[frameCount][];
        allNodeWorldMatrices = new global::OpenTK.Mathematics.Matrix4[frameCount][];

        var densePosTracks = BuildDenseTrackArray(posTracks, skelCount);
        var denseRotTracks = BuildDenseTrackArray(rotTracks, skelCount);
        var denseScaleTracks = BuildDenseTrackArray(scaleTracks, skelCount);
        var posCursors = new int[skelCount];
        var rotCursors = new int[skelCount];
        var scaleCursors = new int[skelCount];
        var skelAnimated = ComputeSubtreeAnimatedMask(skelCount, avatarParents, densePosTracks, denseRotTracks, denseScaleTracks);

        var skelWorldCache = new global::OpenTK.Mathematics.Matrix4[skelCount];
        var skelResolved = new bool[skelCount];
        var visiting = new bool[skelCount];

        for (var f = 0; f < frameCount; f++)
        {
            var t = f / sampleRate;
            Array.Clear(skelResolved, 0, skelCount);
            Array.Clear(visiting, 0, skelCount);

            global::OpenTK.Mathematics.Matrix4 GetSkelModelMatrix(int sIdx)
            {
                if (skelResolved[sIdx])
                {
                    return skelWorldCache[sIdx];
                }

                if (!skelAnimated[sIdx])
                {
                    skelWorldCache[sIdx] = skelRestWorlds[sIdx];
                    skelResolved[sIdx] = true;
                    return skelWorldCache[sIdx];
                }

                if (visiting[sIdx])
                {
                    return skelRestLocals[sIdx];
                }

                visiting[sIdx] = true;
                var localMat = skelRestLocals[sIdx];
                var pTrack = densePosTracks[sIdx];
                var rTrack = denseRotTracks[sIdx];
                var sTrack = denseScaleTracks[sIdx];
                if (pTrack != null || rTrack != null || sTrack != null)
                {
                    var pos = pTrack != null ? AnimationTrackSet.SampleVec3Track(pTrack, t, ref posCursors[sIdx]) : skelRestPos[sIdx];
                    var rot = rTrack != null ? AnimationTrackSet.SampleQuatTrack(rTrack, t, ref rotCursors[sIdx]) : skelRestRot[sIdx];
                    var scale = sTrack != null ? AnimationTrackSet.SampleVec3Track(sTrack, t, ref scaleCursors[sIdx]) : skelRestScale[sIdx];
                    localMat = MeshPreviewSkeletonBuilder.CreateLocalMatrix(pos, rot, scale);
                }

                var p = sIdx < avatarParents.Length ? avatarParents[sIdx] : -1;
                var worldMat = p >= 0 && p < skelCount && p != sIdx
                    ? localMat * GetSkelModelMatrix(p)
                    : localMat;

                visiting[sIdx] = false;
                skelWorldCache[sIdx] = worldMat;
                skelResolved[sIdx] = true;
                return worldMat;
            }

            var framePositions = new global::OpenTK.Mathematics.Vector3[skelCount];
            var frameMatrices = new global::OpenTK.Mathematics.Matrix4[skelCount];
            for (var s = 0; s < skelCount; s++)
            {
                if (!skelAnimated[s])
                {
                    frameMatrices[s] = skelRestWorlds[s];
                    framePositions[s] = skelRestWorldPositions[s];
                }
                else
                {
                    var mat = GetSkelModelMatrix(s);
                    frameMatrices[s] = mat;
                    framePositions[s] = mat.ExtractTranslation();
                }
            }

            allNodeFrames[f] = framePositions;
            allNodeWorldMatrices[f] = frameMatrices;
        }

        renderParentIndices = avatarParents.Take(skelCount).ToArray();
        var hiddenRenderBones = new bool[skelCount];
        var hasDeformMask = deformChainMask != null && deformChainMask.Length == skelCount;
        var hasActiveMask = activeNodeMask != null && activeNodeMask.Length == skelCount;
        for (var i = 0; i < skelCount; i++)
        {
            var boneName = i < skeleton.NodeNames.Length ? skeleton.NodeNames[i] : string.Empty;
            var inDeformChain = !hasDeformMask || deformChainMask![i];
            var isActive = hasActiveMask && activeNodeMask![i];
            if (!inDeformChain || (!isActive && MeshPreviewSkeletonBuilder.IsAuxiliaryAnimationBone(boneName)))
            {
                hiddenRenderBones[i] = true;
                renderParentIndices[i] = -1;
            }
        }

        var maxRestEdge = 0f;
        for (var i = 0; i < skelCount; i++)
        {
            var parentIdx = avatarParents[i];
            if (parentIdx >= 0 && parentIdx < skelCount
                && MeshPreviewSkeletonBuilder.IsFiniteVector(skelRestWorldPositions[i])
                && MeshPreviewSkeletonBuilder.IsFiniteVector(skelRestWorldPositions[parentIdx]))
            {
                maxRestEdge = Math.Max(maxRestEdge, (skelRestWorldPositions[i] - skelRestWorldPositions[parentIdx]).Length);
            }
        }

        var edgeLimit = Math.Max(Math.Max(maxRestEdge * 8f, restExtent * 1.5f), 0.5f);
        for (var i = 0; i < skelCount; i++)
        {
            var parentIdx = avatarParents[i];
            if (parentIdx < 0 || parentIdx >= skelCount)
            {
                continue;
            }

            foreach (var frame in allNodeFrames)
            {
                if (!MeshPreviewSkeletonBuilder.IsFiniteVector(frame[i])
                    || !MeshPreviewSkeletonBuilder.IsFiniteVector(frame[parentIdx])
                    || (frame[i] - frame[parentIdx]).Length > edgeLimit)
                {
                    hiddenRenderBones[i] = true;
                    renderParentIndices[i] = -1;
                    break;
                }
            }
        }

        for (var f = 0; f < allNodeFrames.Length; f++)
        {
            for (var i = 0; i < skelCount; i++)
            {
                if (!hiddenRenderBones[i])
                {
                    continue;
                }

                var parentIdx = avatarParents[i];
                allNodeFrames[f][i] = parentIdx >= 0 && parentIdx < skelCount
                    ? allNodeFrames[f][parentIdx]
                    : skelRestWorldPositions[i];
            }
        }

        return true;
    }

    private static List<(float time, T value)>?[] BuildDenseTrackArray<T>(
        Dictionary<int, List<(float time, T value)>> tracks,
        int nodeCount)
    {
        var arr = new List<(float time, T value)>?[nodeCount];
        foreach (var (k, v) in tracks)
        {
            if ((uint)k < (uint)nodeCount && v.Count > 0)
            {
                arr[k] = v;
            }
        }
        return arr;
    }

    private static bool[] ComputeSubtreeAnimatedMask(
        int nodeCount,
        int[] parents,
        List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[] posTracks,
        List<(float time, global::OpenTK.Mathematics.Quaternion value)>?[] rotTracks,
        List<(float time, global::OpenTK.Mathematics.Vector3 value)>?[] scaleTracks)
    {
        var animated = new bool[nodeCount];
        var resolved = new bool[nodeCount];
        var visiting = new bool[nodeCount];

        bool IsAnimated(int idx)
        {
            if (resolved[idx])
            {
                return animated[idx];
            }

            if (visiting[idx])
            {
                return false;
            }

            visiting[idx] = true;
            bool result = posTracks[idx] != null || rotTracks[idx] != null || scaleTracks[idx] != null;
            if (!result)
            {
                int p = idx < parents.Length ? parents[idx] : -1;
                if (p >= 0 && p != idx && p < nodeCount)
                {
                    result = IsAnimated(p);
                }
            }

            visiting[idx] = false;
            animated[idx] = result;
            resolved[idx] = true;
            return result;
        }

        for (int i = 0; i < nodeCount; i++)
        {
            IsAnimated(i);
        }

        return animated;
    }
}
