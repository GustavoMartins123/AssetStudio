#nullable enable
using System;
using System.Numerics;
using System.Threading;

namespace AssetStudio
{
    [Flags]
    internal enum BundleBlockAccessFlags : byte
    {
        None = 0,
        Uncompressed = 1,
        IndependentRandomAccess = 2,
        SequentialCodec = 4,
        Encrypted = 8
    }

    internal enum BundleBlockResidencyState : byte
    {
        NotLoaded = 0,
        Loading = 1,
        Resident = 2,
        Evicted = 3
    }

    internal readonly struct BundleBlockEntry
    {
        public long CompressedOffset { get; }
        public long UncompressedOffset { get; }
        public uint CompressedSize { get; }
        public uint UncompressedSize { get; }
        public ushort Flags { get; }
        public byte CodecId => (byte)(Flags & 0x3F);
        public BundleBlockAccessFlags AccessFlags { get; }

        public bool IsUncompressed => (AccessFlags & BundleBlockAccessFlags.Uncompressed) != 0;
        public bool IsIndependentRandomAccess => (AccessFlags & BundleBlockAccessFlags.IndependentRandomAccess) != 0;
        public bool IsSequentialCodec => (AccessFlags & BundleBlockAccessFlags.SequentialCodec) != 0;
        public bool IsEncrypted => (AccessFlags & BundleBlockAccessFlags.Encrypted) != 0;

        public BundleBlockEntry(
            long compressedOffset,
            long uncompressedOffset,
            uint compressedSize,
            uint uncompressedSize,
            ushort flags,
            BundleBlockAccessFlags accessFlags)
        {
            CompressedOffset = compressedOffset;
            UncompressedOffset = uncompressedOffset;
            CompressedSize = compressedSize;
            UncompressedSize = uncompressedSize;
            Flags = flags;
            AccessFlags = accessFlags;
        }
    }

    internal sealed class BundleBlockIndex
    {
        private readonly BundleBlockEntry[] _entries;
        private readonly byte[] _residencyStates;
        private readonly uint _uniformBlockSize;
        private readonly int _uniformBlockShift;
        private readonly bool _isUniformBlockSize;
        private readonly long _totalUncompressedSize;
        private int _lastBlockIndex = -1;

        public bool IsUniformBlockSize => _isUniformBlockSize;
        public uint UniformBlockSize => _uniformBlockSize;
        public int Count => _entries.Length;
        public long TotalUncompressedSize => _totalUncompressedSize;
        public ref readonly BundleBlockEntry this[int index] => ref _entries[index];

        public BundleBlockIndex(
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            bool encryptUncompressedBlocks = false,
            bool hasBlockTransform = false)
        {
            if (blocksInfo == null) throw new ArgumentNullException(nameof(blocksInfo));
            if (compressedOffsets == null) throw new ArgumentNullException(nameof(compressedOffsets));
            if (uncompressedOffsets == null) throw new ArgumentNullException(nameof(uncompressedOffsets));
            if (compressedOffsets.Length != blocksInfo.Length)
            {
                throw new ArgumentException("Compressed offsets length must match blocks info length.", nameof(compressedOffsets));
            }
            if (uncompressedOffsets.Length != blocksInfo.Length)
            {
                throw new ArgumentException("Uncompressed offsets length must match blocks info length.", nameof(uncompressedOffsets));
            }
            if (totalUncompressedSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalUncompressedSize));
            }

            int count = blocksInfo.Length;
            var entries = new BundleBlockEntry[count];
            for (int i = 0; i < count; i++)
            {
                var block = blocksInfo[i];
                ushort rawFlags = (ushort)block.flags;
                var compressionType = (CompressionType)(rawFlags & (ushort)StorageBlockFlags.CompressionTypeMask);

                BundleBlockAccessFlags accessFlags;
                if (compressionType == CompressionType.None)
                {
                    accessFlags = BundleBlockAccessFlags.Uncompressed | BundleBlockAccessFlags.IndependentRandomAccess;
                    if (encryptUncompressedBlocks && hasBlockTransform)
                    {
                        accessFlags |= BundleBlockAccessFlags.Encrypted;
                    }
                }
                else if (compressionType == CompressionType.Lzma)
                {
                    accessFlags = BundleBlockAccessFlags.SequentialCodec;
                    if (hasBlockTransform)
                    {
                        accessFlags |= BundleBlockAccessFlags.Encrypted;
                    }
                }
                else
                {
                    accessFlags = BundleBlockAccessFlags.IndependentRandomAccess;
                    if (hasBlockTransform)
                    {
                        accessFlags |= BundleBlockAccessFlags.Encrypted;
                    }
                }

                entries[i] = new BundleBlockEntry(
                    compressedOffsets[i],
                    uncompressedOffsets[i],
                    block.compressedSize,
                    block.uncompressedSize,
                    rawFlags,
                    accessFlags);
            }

            _entries = entries;
            _residencyStates = new byte[count];
            _totalUncompressedSize = totalUncompressedSize;

            if (TryDetectUniformLayout(entries, out uint uniformSize, out int uniformShift))
            {
                _isUniformBlockSize = true;
                _uniformBlockSize = uniformSize;
                _uniformBlockShift = uniformShift;
            }
            else
            {
                _isUniformBlockSize = false;
                _uniformBlockSize = 0;
                _uniformBlockShift = -1;
            }
        }

        private static bool TryDetectUniformLayout(BundleBlockEntry[] entries, out uint uniformSize, out int uniformShift)
        {
            uniformSize = 0;
            uniformShift = -1;

            int count = entries.Length;
            if (count < 2)
            {
                return false;
            }

            uint candidate = entries[0].UncompressedSize;
            if (candidate == 0 || entries[0].UncompressedOffset != 0)
            {
                return false;
            }

            long expectedOffset = candidate;
            for (int i = 1; i < count - 1; i++)
            {
                if (entries[i].UncompressedSize != candidate || entries[i].UncompressedOffset != expectedOffset)
                {
                    return false;
                }
                expectedOffset = checked(expectedOffset + candidate);
            }

            ref readonly var last = ref entries[count - 1];
            if (last.UncompressedSize > candidate || last.UncompressedOffset != expectedOffset)
            {
                return false;
            }

            uniformSize = candidate;
            uniformShift = BitOperations.IsPow2(candidate) ? BitOperations.TrailingZeroCount(candidate) : -1;
            return true;
        }

        public int FindBlockIndex(long targetOffset)
        {
            int count = _entries.Length;
            if (count == 0 || targetOffset < 0 || targetOffset >= _totalUncompressedSize)
            {
                return -1;
            }

            if (_isUniformBlockSize)
            {
                long indexLong = _uniformBlockShift >= 0
                    ? (targetOffset >> _uniformBlockShift)
                    : (targetOffset / _uniformBlockSize);
                int idx = indexLong >= count ? count - 1 : (int)indexLong;
                while (idx < count && _entries[idx].UncompressedSize == 0)
                {
                    idx++;
                }
                return idx < count ? idx : -1;
            }

            int last = Volatile.Read(ref _lastBlockIndex);
            if ((uint)last < (uint)count)
            {
                ref readonly var lastEntry = ref _entries[last];
                if (lastEntry.UncompressedSize > 0
                    && targetOffset >= lastEntry.UncompressedOffset
                    && targetOffset < lastEntry.UncompressedOffset + lastEntry.UncompressedSize)
                {
                    return last;
                }

                int next = last + 1;
                while (next < count && _entries[next].UncompressedSize == 0)
                {
                    next++;
                }
                if (next < count)
                {
                    ref readonly var nextEntry = ref _entries[next];
                    if (targetOffset >= nextEntry.UncompressedOffset
                        && targetOffset < nextEntry.UncompressedOffset + nextEntry.UncompressedSize)
                    {
                        Volatile.Write(ref _lastBlockIndex, next);
                        return next;
                    }
                }
            }

            int lo = 0;
            int hi = count - 1;
            int best = 0;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_entries[mid].UncompressedOffset <= targetOffset)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            while (best + 1 < count
                && _entries[best].UncompressedSize == 0
                && _entries[best + 1].UncompressedOffset <= targetOffset)
            {
                best++;
            }

            while (best < count && _entries[best].UncompressedSize == 0)
            {
                best++;
            }

            if (best >= count)
            {
                return -1;
            }

            Volatile.Write(ref _lastBlockIndex, best);
            return best;
        }

        public BundleBlockResidencyState GetResidencyState(int blockIndex)
        {
            if ((uint)blockIndex >= (uint)_residencyStates.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(blockIndex));
            }
            return (BundleBlockResidencyState)Volatile.Read(ref _residencyStates[blockIndex]);
        }

        public void SetResidencyState(int blockIndex, BundleBlockResidencyState state)
        {
            if ((uint)blockIndex >= (uint)_residencyStates.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(blockIndex));
            }
            Volatile.Write(ref _residencyStates[blockIndex], (byte)state);
        }
    }
}
