#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;

namespace AssetStudio.Avalonia.Services;

internal sealed class BitsetReadOnlySet : IReadOnlySet<int>
{
    private const int MaxDirectBitIndex = 1 << 20; // 1,048,576 items (128 KB max)
    private ulong[] _words = Array.Empty<ulong>();
    private int _usedWordCount;
    private int _bitCount;
    private HashSet<int>? _overflow;

    public int Count => _bitCount + (_overflow?.Count ?? 0);

    public void Reset()
    {
        if (_usedWordCount > 0)
        {
            Array.Clear(_words, 0, _usedWordCount);
            _usedWordCount = 0;
        }
        _bitCount = 0;
        _overflow?.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(int value)
    {
        if ((uint)value < MaxDirectBitIndex)
        {
            int wordIdx = value >> 6;
            if (wordIdx >= _words.Length)
            {
                GrowWords(wordIdx + 1);
            }
            ulong bit = 1UL << (value & 63);
            ulong old = _words[wordIdx];
            if ((old & bit) != 0UL)
            {
                return false;
            }
            _words[wordIdx] = old | bit;
            if (wordIdx + 1 > _usedWordCount)
            {
                _usedWordCount = wordIdx + 1;
            }
            _bitCount++;
            return true;
        }

        _overflow ??= new HashSet<int>();
        return _overflow.Add(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowWords(int minWords)
    {
        int newLen = Math.Min(MaxDirectBitIndex >> 6, Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)minWords)));
        if (newLen < minWords)
        {
            newLen = minWords;
        }
        Array.Resize(ref _words, newLen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int item)
    {
        if ((uint)item < MaxDirectBitIndex)
        {
            int wordIdx = item >> 6;
            return wordIdx < _usedWordCount && (_words[wordIdx] & (1UL << (item & 63))) != 0UL;
        }
        return _overflow != null && _overflow.Contains(item);
    }

    public IEnumerator<int> GetEnumerator()
    {
        int used = _usedWordCount;
        var words = _words;
        for (int w = 0; w < used; w++)
        {
            ulong bits = words[w];
            if (bits == 0UL)
            {
                continue;
            }
            int baseIdx = w << 6;
            while (bits != 0UL)
            {
                int tz = BitOperations.TrailingZeroCount(bits);
                yield return baseIdx + tz;
                bits &= bits - 1UL;
            }
        }
        if (_overflow is { Count: > 0 } overflow)
        {
            foreach (int item in overflow)
            {
                yield return item;
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Overlaps(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Count == 0)
        {
            return false;
        }
        foreach (int item in other)
        {
            if (Contains(item))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsSupersetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        foreach (int item in other)
        {
            if (!Contains(item))
            {
                return false;
            }
        }
        return true;
    }

    public bool IsProperSupersetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        if (selfCount == 0)
        {
            return false;
        }
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return !anyUnmatched && matched < selfCount;
    }

    public bool IsSubsetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        if (selfCount == 0)
        {
            return true;
        }
        int matched = CountUniqueMatches(other, out _);
        return matched == selfCount;
    }

    public bool IsProperSubsetOf(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return matched == selfCount && anyUnmatched;
    }

    public bool SetEquals(IEnumerable<int> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int selfCount = Count;
        int matched = CountUniqueMatches(other, out bool anyUnmatched);
        return !anyUnmatched && matched == selfCount;
    }

    private int CountUniqueMatches(IEnumerable<int> other, out bool anyUnmatched)
    {
        anyUnmatched = false;
        int selfCount = Count;
        if (selfCount == 0)
        {
            foreach (int _ in other)
            {
                anyUnmatched = true;
                break;
            }
            return 0;
        }

        if (other is IReadOnlySet<int> otherRoSet)
        {
            int matched = 0;
            foreach (int item in otherRoSet)
            {
                if (Contains(item))
                {
                    matched++;
                }
                else
                {
                    anyUnmatched = true;
                }
            }
            return matched;
        }

        var seen = new HashSet<int>();
        int uniqueMatched = 0;
        foreach (int item in other)
        {
            if (Contains(item))
            {
                if (seen.Add(item))
                {
                    uniqueMatched++;
                }
            }
            else
            {
                anyUnmatched = true;
            }
        }
        return uniqueMatched;
    }
}
