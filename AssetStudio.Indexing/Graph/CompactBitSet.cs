#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;

namespace AssetStudio.Indexing.Graph;

internal static class CompactBitSetMath
{
    internal const int BitsPerWord = 64;
    internal const int WordShift = 6;
    internal const int BitMask = BitsPerWord - 1;

    internal static int WordCountForCapacity(int capacity)
    {
        if (capacity <= 0)
        {
            return 0;
        }

        return (int)((((long)capacity) + BitMask) >> WordShift);
    }

    internal static int CapacityForWordCount(int wordCount)
    {
        long bits = (long)wordCount * BitsPerWord;
        return bits > int.MaxValue ? int.MaxValue : (int)bits;
    }

    internal static int GrowWordCount(int currentWordCount, int requiredWordCount)
    {
        long doubled = (long)currentWordCount * 2;
        if (doubled < 4)
        {
            doubled = 4;
        }

        long target = doubled > requiredWordCount ? doubled : requiredWordCount;
        int maxWords = WordCountForCapacity(int.MaxValue);
        if (target > maxWords)
        {
            target = maxWords;
        }

        return (int)target;
    }
}

public ref struct PooledBitSet
{
    private ulong[]? _words;
    private int _wordCount;
    private int _capacity;

    public PooledBitSet(int initialCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);

        int requiredWords = CompactBitSetMath.WordCountForCapacity(initialCapacity);
        if (requiredWords == 0)
        {
            _words = null;
            _wordCount = 0;
            _capacity = 0;
            return;
        }

        ulong[] words = ArrayPool<ulong>.Shared.Rent(requiredWords);
        Array.Clear(words, 0, requiredWords);
        _words = words;
        _wordCount = requiredWords;
        _capacity = CompactBitSetMath.CapacityForWordCount(requiredWords);
    }

    public readonly int Capacity => _capacity;

    public readonly bool IsEmpty
    {
        get
        {
            ulong[]? words = _words;
            if (words is null)
            {
                return true;
            }

            int wordCount = _wordCount;
            for (int i = 0; i < wordCount; i++)
            {
                if (words[i] != 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public void EnsureCapacity(int requiredCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCapacity);

        int requiredWords = CompactBitSetMath.WordCountForCapacity(requiredCapacity);
        if (requiredWords <= _wordCount)
        {
            if (requiredCapacity > _capacity)
            {
                _capacity = CompactBitSetMath.CapacityForWordCount(_wordCount);
            }

            return;
        }

        int newWordCount = CompactBitSetMath.GrowWordCount(_wordCount, requiredWords);
        ulong[]? oldWords = _words;
        if (oldWords is not null && newWordCount <= oldWords.Length)
        {
            Array.Clear(oldWords, _wordCount, newWordCount - _wordCount);
            _wordCount = newWordCount;
            _capacity = CompactBitSetMath.CapacityForWordCount(newWordCount);
            return;
        }

        ulong[] newWords = ArrayPool<ulong>.Shared.Rent(newWordCount);
        if (oldWords is not null && _wordCount > 0)
        {
            Array.Copy(oldWords, 0, newWords, 0, _wordCount);
        }

        Array.Clear(newWords, _wordCount, newWordCount - _wordCount);

        if (oldWords is not null)
        {
            ArrayPool<ulong>.Shared.Return(oldWords, clearArray: false);
        }

        _words = newWords;
        _wordCount = newWordCount;
        _capacity = CompactBitSetMath.CapacityForWordCount(newWordCount);
    }

    public bool TryAdd(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _wordCount)
        {
            EnsureCapacity(index == int.MaxValue ? int.MaxValue : index + 1);
        }

        ulong mask = 1UL << (index & CompactBitSetMath.BitMask);
        ref ulong word = ref _words![wordIndex];
        if ((word & mask) != 0)
        {
            return false;
        }

        word |= mask;
        return true;
    }

    public readonly bool Contains(int index)
    {
        if (index < 0 || _words is null)
        {
            return false;
        }

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _wordCount)
        {
            return false;
        }

        return (_words[wordIndex] & (1UL << (index & CompactBitSetMath.BitMask))) != 0;
    }

    public bool Remove(int index)
    {
        if (index < 0 || _words is null)
        {
            return false;
        }

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _wordCount)
        {
            return false;
        }

        ulong mask = 1UL << (index & CompactBitSetMath.BitMask);
        ref ulong word = ref _words[wordIndex];
        if ((word & mask) == 0)
        {
            return false;
        }

        word &= ~mask;
        return true;
    }

    public void Clear()
    {
        if (_words is not null && _wordCount > 0)
        {
            Array.Clear(_words, 0, _wordCount);
        }
    }

    public readonly int Count()
    {
        ulong[]? words = _words;
        if (words is null)
        {
            return 0;
        }

        int total = 0;
        int wordCount = _wordCount;
        for (int i = 0; i < wordCount; i++)
        {
            total += BitOperations.PopCount(words[i]);
        }

        return total;
    }

    public readonly void CopySetBitsTo(List<int> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        ulong[]? words = _words;
        if (words is null)
        {
            return;
        }

        int wordCount = _wordCount;
        for (int wordIndex = 0; wordIndex < wordCount; wordIndex++)
        {
            ulong word = words[wordIndex];
            int baseIndex = wordIndex << CompactBitSetMath.WordShift;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                destination.Add(baseIndex + bit);
                word &= word - 1;
            }
        }
    }

    public readonly void CopyPageTo(int offset, int limit, List<int> destination, out int totalCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentNullException.ThrowIfNull(destination);

        ulong[]? words = _words;
        if (words is null)
        {
            totalCount = 0;
            return;
        }

        long endOffset = (long)offset + limit;
        long seen = 0;
        int wordCount = _wordCount;
        for (int wordIndex = 0; wordIndex < wordCount; wordIndex++)
        {
            ulong word = words[wordIndex];
            if (word == 0)
            {
                continue;
            }

            int pop = BitOperations.PopCount(word);
            if (limit == 0 || seen + pop <= offset || seen >= endOffset)
            {
                seen += pop;
                continue;
            }

            int baseIndex = wordIndex << CompactBitSetMath.WordShift;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                if (seen >= offset && seen < endOffset)
                {
                    destination.Add(baseIndex + bit);
                }

                seen++;
                word &= word - 1;
            }
        }

        totalCount = checked((int)seen);
    }

    public void Dispose()
    {
        ulong[]? words = _words;
        if (words is not null)
        {
            _words = null;
            _wordCount = 0;
            _capacity = 0;
            ArrayPool<ulong>.Shared.Return(words, clearArray: false);
        }
    }
}

public sealed class CompactBitSet
{
    private ulong[] _words;
    private int _capacity;
    private int _count;

    public CompactBitSet(int initialCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);

        int requiredWords = CompactBitSetMath.WordCountForCapacity(initialCapacity);
        if (requiredWords == 0)
        {
            _words = Array.Empty<ulong>();
            _capacity = 0;
        }
        else
        {
            _words = new ulong[requiredWords];
            _capacity = CompactBitSetMath.CapacityForWordCount(requiredWords);
        }
    }

    public int Capacity => _capacity;

    public int Count => _count;

    public bool IsEmpty => _count == 0;

    public void EnsureCapacity(int requiredCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCapacity);

        int requiredWords = CompactBitSetMath.WordCountForCapacity(requiredCapacity);
        if (requiredWords <= _words.Length)
        {
            return;
        }

        int newWordCount = CompactBitSetMath.GrowWordCount(_words.Length, requiredWords);
        Array.Resize(ref _words, newWordCount);
        _capacity = CompactBitSetMath.CapacityForWordCount(newWordCount);
    }

    public bool TryAdd(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _words.Length)
        {
            EnsureCapacity(index == int.MaxValue ? int.MaxValue : index + 1);
        }

        ulong mask = 1UL << (index & CompactBitSetMath.BitMask);
        ref ulong word = ref _words[wordIndex];
        if ((word & mask) != 0)
        {
            return false;
        }

        word |= mask;
        _count++;
        return true;
    }

    public bool Contains(int index)
    {
        if (index < 0)
        {
            return false;
        }

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _words.Length)
        {
            return false;
        }

        return (_words[wordIndex] & (1UL << (index & CompactBitSetMath.BitMask))) != 0;
    }

    public bool Remove(int index)
    {
        if (index < 0)
        {
            return false;
        }

        int wordIndex = index >> CompactBitSetMath.WordShift;
        if (wordIndex >= _words.Length)
        {
            return false;
        }

        ulong mask = 1UL << (index & CompactBitSetMath.BitMask);
        ref ulong word = ref _words[wordIndex];
        if ((word & mask) == 0)
        {
            return false;
        }

        word &= ~mask;
        _count--;
        return true;
    }

    public void Clear()
    {
        if (_words.Length > 0 && _count > 0)
        {
            Array.Clear(_words, 0, _words.Length);
        }

        _count = 0;
    }

    public void UnionWith(CompactBitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other) || other._count == 0)
        {
            return;
        }

        if (other._words.Length > _words.Length)
        {
            Array.Resize(ref _words, other._words.Length);
            _capacity = CompactBitSetMath.CapacityForWordCount(_words.Length);
        }

        ulong[] otherWords = other._words;
        int total = 0;
        int i = 0;
        for (; i < otherWords.Length; i++)
        {
            ulong merged = _words[i] | otherWords[i];
            _words[i] = merged;
            total += BitOperations.PopCount(merged);
        }

        for (; i < _words.Length; i++)
        {
            total += BitOperations.PopCount(_words[i]);
        }

        _count = total;
    }

    public void IntersectWith(CompactBitSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other) || _count == 0)
        {
            return;
        }

        ulong[] otherWords = other._words;
        int overlap = Math.Min(_words.Length, otherWords.Length);
        int total = 0;
        for (int i = 0; i < overlap; i++)
        {
            ulong masked = _words[i] & otherWords[i];
            _words[i] = masked;
            total += BitOperations.PopCount(masked);
        }

        if (_words.Length > overlap)
        {
            Array.Clear(_words, overlap, _words.Length - overlap);
        }

        _count = total;
    }

    public void CopySetBitsTo(List<int> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (_count == 0)
        {
            return;
        }

        ulong[] words = _words;
        for (int wordIndex = 0; wordIndex < words.Length; wordIndex++)
        {
            ulong word = words[wordIndex];
            int baseIndex = wordIndex << CompactBitSetMath.WordShift;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                destination.Add(baseIndex + bit);
                word &= word - 1;
            }
        }
    }

    public int[] ToSortedArray()
    {
        if (_count == 0)
        {
            return Array.Empty<int>();
        }

        int[] result = new int[_count];
        int writeIndex = 0;
        ulong[] words = _words;
        for (int wordIndex = 0; wordIndex < words.Length; wordIndex++)
        {
            ulong word = words[wordIndex];
            int baseIndex = wordIndex << CompactBitSetMath.WordShift;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                result[writeIndex++] = baseIndex + bit;
                word &= word - 1;
            }
        }

        return result;
    }

    public Enumerator GetEnumerator() => new(_words);

    public struct Enumerator
    {
        private readonly ulong[] _words;
        private int _wordIndex;
        private ulong _currentWord;
        private int _current;

        internal Enumerator(ulong[] words)
        {
            _words = words;
            _wordIndex = 0;
            _currentWord = 0;
            _current = -1;
        }

        public readonly int Current => _current;

        public bool MoveNext()
        {
            while (_currentWord == 0)
            {
                if (_wordIndex >= _words.Length)
                {
                    return false;
                }

                _currentWord = _words[_wordIndex++];
            }

            int bit = BitOperations.TrailingZeroCount(_currentWord);
            _current = ((_wordIndex - 1) << CompactBitSetMath.WordShift) + bit;
            _currentWord &= _currentWord - 1;
            return true;
        }
    }
}

public sealed class CompactEpochSet
{
    private int[] _epochs;
    private int _currentEpoch;
    private int _count;

    public CompactEpochSet(int initialCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        _epochs = initialCapacity == 0 ? Array.Empty<int>() : new int[initialCapacity];
        _currentEpoch = 1;
    }

    public int Capacity => _epochs.Length;

    public int Count => _count;

    public void Reset()
    {
        if (_currentEpoch == int.MaxValue)
        {
            if (_epochs.Length > 0)
            {
                Array.Clear(_epochs, 0, _epochs.Length);
            }

            _currentEpoch = 1;
        }
        else
        {
            _currentEpoch++;
        }

        _count = 0;
    }

    public void EnsureCapacity(int requiredCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredCapacity);
        if (requiredCapacity > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requiredCapacity),
                requiredCapacity,
                $"Epoch set capacity cannot exceed {Array.MaxLength}.");
        }

        if (requiredCapacity <= _epochs.Length)
        {
            return;
        }

        long doubled = (long)_epochs.Length * 2;
        if (doubled < 16)
        {
            doubled = 16;
        }

        long target = doubled > requiredCapacity ? doubled : requiredCapacity;
        if (target > Array.MaxLength)
        {
            target = Array.MaxLength;
        }

        Array.Resize(ref _epochs, (int)target);
    }

    public bool TryAdd(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (index >= _epochs.Length)
        {
            int required = index == int.MaxValue ? int.MaxValue : index + 1;
            EnsureCapacity(required);
        }

        if (_epochs[index] == _currentEpoch)
        {
            return false;
        }

        _epochs[index] = _currentEpoch;
        _count++;
        return true;
    }

    public bool Contains(int index) =>
        (uint)index < (uint)_epochs.Length && _epochs[index] == _currentEpoch;

    public bool Remove(int index)
    {
        if ((uint)index >= (uint)_epochs.Length || _epochs[index] != _currentEpoch)
        {
            return false;
        }

        _epochs[index] = 0;
        _count--;
        return true;
    }
}
