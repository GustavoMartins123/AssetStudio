#nullable enable
using System;
using System.Buffers;

namespace SevenZip.Compression.LZ
{
    internal sealed class BinTree : InWindow, IMatchFinder
    {
        private const uint kHash2Size = 1u << 10;
        private const uint kHash3Size = 1u << 16;
        private const uint kFix3HashSize = kHash2Size;
        private const uint kFix4HashSize = kHash2Size + kHash3Size;
        private const uint kEmptyHashValue = 0;
        private const uint kMaxValForNormalize = (1u << 30) - 1u;
        private const uint kMinMatchCheck = 4;
        private const uint kStartMaxLen = 1;

        private readonly ArrayPool<uint> _sonPool;
        private uint _cyclicBufferPos;
        private uint _cyclicBufferSize;
        private uint _matchMaxLen;

        private uint[] _son = Array.Empty<uint>();
        private uint[] _hash = Array.Empty<uint>();
        private bool _rentedSon;
        private bool _rentedHash;

        private uint _cutValue = 32;
        private uint _hashMask;
        private uint _hashSizeSum;

        public BinTree(ArrayPool<uint>? sonPool = null)
        {
            _sonPool = sonPool ?? ArrayPool<uint>.Shared;
        }

        public void SetCutValue(uint cutValue)
        {
            _cutValue = cutValue;
        }

        public override void Init()
        {
            base.Init();
            Array.Clear(_hash, 0, (int)_hashSizeSum);
            _cyclicBufferPos = 0;
            ReduceOffsets(-1);
        }

        public override void MovePos()
        {
            if (++_cyclicBufferPos >= _cyclicBufferSize)
            {
                _cyclicBufferPos = 0;
            }
            base.MovePos();
            if (_pos == kMaxValForNormalize)
            {
                Normalize();
            }
        }

        public void Create(uint historySize, uint keepAddBufferBefore, uint matchMaxLen, uint keepAddBufferAfter)
        {
            if (historySize > kMaxValForNormalize - 256u)
            {
                throw new ArgumentOutOfRangeException(nameof(historySize));
            }

            _cutValue = 16u + (matchMaxLen >> 1);

            uint keepSizeBefore = checked(historySize + keepAddBufferBefore);
            uint keepSizeAfter = checked(matchMaxLen + keepAddBufferAfter);
            uint windowReservSize = Math.Min((keepSizeBefore + keepSizeAfter) / 2u + 256u, 1u << 20);
            base.Create(keepSizeBefore, keepSizeAfter, windowReservSize);

            _matchMaxLen = matchMaxLen;
            uint cyclicBufferSize = checked(historySize + 1u);
            if (_cyclicBufferSize != cyclicBufferSize)
            {
                ReleaseMatchBuffers();
                _cyclicBufferSize = cyclicBufferSize;
                int sonLength = checked((int)(_cyclicBufferSize * 2u));
                _son = _sonPool.Rent(sonLength);
                _rentedSon = true;

                uint hs = historySize - 1u;
                hs |= hs >> 1;
                hs |= hs >> 2;
                hs |= hs >> 4;
                hs |= hs >> 8;
                hs >>= 1;
                hs |= 0xFFFFu;
                if (hs > (1u << 20))
                {
                    hs >>= 1;
                }
                _hashMask = hs;
                hs++;
                _hashSizeSum = checked(hs + kFix4HashSize);
                _hash = _sonPool.Rent(checked((int)_hashSizeSum));
                _rentedHash = true;
            }
        }

        public uint GetMatches(uint[] distances)
        {
            unchecked
            {
                uint lenLimit;
                if (_pos + _matchMaxLen <= _streamPos)
                {
                    lenLimit = _matchMaxLen;
                }
                else
                {
                    lenLimit = _streamPos - _pos;
                    if (lenLimit < kMinMatchCheck)
                    {
                        MovePos();
                        return 0;
                    }
                }

                uint offset = 0;
                uint matchMinPos = _pos > _cyclicBufferSize ? _pos - _cyclicBufferSize : 0u;
                uint cur = _bufferOffset + _pos;
                uint maxLen = kStartMaxLen;

                uint temp = CRC.Table[_bufferBase[cur]] ^ _bufferBase[cur + 1];
                uint hash2Value = temp & (kHash2Size - 1u);
                temp ^= (uint)_bufferBase[cur + 2] << 8;
                uint hash3Value = temp & (kHash3Size - 1u);
                uint hashValue = (temp ^ (CRC.Table[_bufferBase[cur + 3]] << 5)) & _hashMask;

                uint curMatch = _hash[kFix4HashSize + hashValue];
                uint curMatch2 = _hash[hash2Value];
                uint curMatch3 = _hash[kFix3HashSize + hash3Value];

                _hash[hash2Value] = _pos;
                _hash[kFix3HashSize + hash3Value] = _pos;
                _hash[kFix4HashSize + hashValue] = _pos;

                if (curMatch2 > matchMinPos)
                {
                    uint p2 = _bufferOffset + curMatch2;
                    if (_bufferBase[p2] == _bufferBase[cur] && _bufferBase[p2 + 1] == _bufferBase[cur + 1])
                    {
                        distances[offset++] = maxLen = 2;
                        distances[offset++] = _pos - curMatch2 - 1u;
                    }
                }
                if (curMatch3 > matchMinPos)
                {
                    uint p3 = _bufferOffset + curMatch3;
                    if (_bufferBase[p3] == _bufferBase[cur]
                        && _bufferBase[p3 + 1] == _bufferBase[cur + 1]
                        && _bufferBase[p3 + 2] == _bufferBase[cur + 2])
                    {
                        if (curMatch3 == curMatch2 && offset >= 2)
                        {
                            offset -= 2;
                        }
                        distances[offset++] = maxLen = 3;
                        distances[offset++] = _pos - curMatch3 - 1u;
                        curMatch2 = curMatch3;
                    }
                }
                if (offset != 0 && curMatch2 == curMatch)
                {
                    offset -= 2;
                    maxLen = kStartMaxLen;
                }

                uint ptr0 = (_cyclicBufferPos << 1) + 1u;
                uint ptr1 = _cyclicBufferPos << 1;
                uint len0 = 0;
                uint len1 = 0;

                uint count = _cutValue;
                while (true)
                {
                    if (curMatch <= matchMinPos || count-- == 0)
                    {
                        _son[ptr0] = _son[ptr1] = kEmptyHashValue;
                        break;
                    }

                    uint delta = _pos - curMatch;
                    uint cyclicPos = (delta <= _cyclicBufferPos
                        ? _cyclicBufferPos - delta
                        : _cyclicBufferPos - delta + _cyclicBufferSize) << 1;

                    uint pby1 = _bufferOffset + curMatch;
                    uint len = len0 < len1 ? len0 : len1;
                    if (_bufferBase[pby1 + len] == _bufferBase[cur + len])
                    {
                        while (++len != lenLimit)
                        {
                            if (_bufferBase[pby1 + len] != _bufferBase[cur + len])
                            {
                                break;
                            }
                        }
                        if (maxLen < len)
                        {
                            distances[offset++] = maxLen = len;
                            distances[offset++] = delta - 1u;
                            if (len == lenLimit)
                            {
                                _son[ptr1] = _son[cyclicPos];
                                _son[ptr0] = _son[cyclicPos + 1];
                                break;
                            }
                        }
                    }
                    if (_bufferBase[pby1 + len] < _bufferBase[cur + len])
                    {
                        _son[ptr1] = curMatch;
                        ptr1 = cyclicPos + 1u;
                        curMatch = _son[ptr1];
                        len1 = len;
                    }
                    else
                    {
                        _son[ptr0] = curMatch;
                        ptr0 = cyclicPos;
                        curMatch = _son[ptr0];
                        len0 = len;
                    }
                }

                MovePos();
                return offset;
            }
        }

        public void Skip(uint num)
        {
            unchecked
            {
                do
                {
                    uint lenLimit;
                    if (_pos + _matchMaxLen <= _streamPos)
                    {
                        lenLimit = _matchMaxLen;
                    }
                    else
                    {
                        lenLimit = _streamPos - _pos;
                        if (lenLimit < kMinMatchCheck)
                        {
                            MovePos();
                            continue;
                        }
                    }

                    uint matchMinPos = _pos > _cyclicBufferSize ? _pos - _cyclicBufferSize : 0u;
                    uint cur = _bufferOffset + _pos;

                    uint temp = CRC.Table[_bufferBase[cur]] ^ _bufferBase[cur + 1];
                    uint hash2Value = temp & (kHash2Size - 1u);
                    _hash[hash2Value] = _pos;
                    temp ^= (uint)_bufferBase[cur + 2] << 8;
                    uint hash3Value = temp & (kHash3Size - 1u);
                    _hash[kFix3HashSize + hash3Value] = _pos;
                    uint hashValue = (temp ^ (CRC.Table[_bufferBase[cur + 3]] << 5)) & _hashMask;

                    uint curMatch = _hash[kFix4HashSize + hashValue];
                    _hash[kFix4HashSize + hashValue] = _pos;

                    uint ptr0 = (_cyclicBufferPos << 1) + 1u;
                    uint ptr1 = _cyclicBufferPos << 1;
                    uint len0 = 0;
                    uint len1 = 0;

                    uint count = _cutValue;
                    while (true)
                    {
                        if (curMatch <= matchMinPos || count-- == 0)
                        {
                            _son[ptr0] = _son[ptr1] = kEmptyHashValue;
                            break;
                        }

                        uint delta = _pos - curMatch;
                        uint cyclicPos = (delta <= _cyclicBufferPos
                            ? _cyclicBufferPos - delta
                            : _cyclicBufferPos - delta + _cyclicBufferSize) << 1;

                        uint pby1 = _bufferOffset + curMatch;
                        uint len = len0 < len1 ? len0 : len1;
                        if (_bufferBase[pby1 + len] == _bufferBase[cur + len])
                        {
                            while (++len != lenLimit)
                            {
                                if (_bufferBase[pby1 + len] != _bufferBase[cur + len])
                                {
                                    break;
                                }
                            }
                            if (len == lenLimit)
                            {
                                _son[ptr1] = _son[cyclicPos];
                                _son[ptr0] = _son[cyclicPos + 1];
                                break;
                            }
                        }
                        if (_bufferBase[pby1 + len] < _bufferBase[cur + len])
                        {
                            _son[ptr1] = curMatch;
                            ptr1 = cyclicPos + 1u;
                            curMatch = _son[ptr1];
                            len1 = len;
                        }
                        else
                        {
                            _son[ptr0] = curMatch;
                            ptr0 = cyclicPos;
                            curMatch = _son[ptr0];
                            len0 = len;
                        }
                    }

                    MovePos();
                }
                while (--num != 0);
            }
        }

        private void Normalize()
        {
            uint subValue = _pos - _cyclicBufferSize;
            NormalizeLinks(_son, _cyclicBufferSize * 2u, subValue);
            NormalizeLinks(_hash, _hashSizeSum, subValue);
            ReduceOffsets((int)subValue);
        }

        private static void NormalizeLinks(uint[] items, uint numItems, uint subValue)
        {
            for (uint i = 0; i < numItems; i++)
            {
                uint value = items[i];
                if (value <= subValue)
                {
                    value = kEmptyHashValue;
                }
                else
                {
                    value -= subValue;
                }
                items[i] = value;
            }
        }

        private void ReleaseMatchBuffers()
        {
            if (_rentedSon && _son.Length > 0)
            {
                var arr = _son;
                _son = Array.Empty<uint>();
                _rentedSon = false;
                _sonPool.Return(arr);
            }
            if (_rentedHash && _hash.Length > 0)
            {
                var arr = _hash;
                _hash = Array.Empty<uint>();
                _rentedHash = false;
                _sonPool.Return(arr);
            }
            _cyclicBufferSize = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseMatchBuffers();
            }
            base.Dispose(disposing);
        }
    }
}
