#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace SevenZip.Compression.LZMA
{
    using RangeCoder;

    public sealed class Encoder : ICoder, IDisposable
    {
        private const uint kIfinityPrice = 0x0FFFFFFFu;
        private const int kDefaultDictionaryLogSize = 21;
        private const uint kNumFastBytesDefault = 32;
        private const uint kNumOpts = 1u << 12;

        private static readonly byte[] g_FastPos = BuildFastPos();

        private static byte[] BuildFastPos()
        {
            var fastPos = new byte[1 << 11];
            const byte kFastSlots = 22;
            int c = 2;
            fastPos[0] = 0;
            fastPos[1] = 1;
            for (byte slotFast = 2; slotFast < kFastSlots; slotFast++)
            {
                uint k = 1u << ((slotFast >> 1) - 1);
                for (uint j = 0; j < k; j++, c++)
                {
                    fastPos[c] = slotFast;
                }
            }
            return fastPos;
        }

        private static uint GetPosSlot(uint pos)
        {
            if (pos < (1u << 11))
            {
                return g_FastPos[pos];
            }
            if (pos < (1u << 21))
            {
                return (uint)(g_FastPos[pos >> 10] + 20);
            }
            if (pos < (1u << 31))
            {
                return (uint)(g_FastPos[pos >> 20] + 40);
            }
            return (uint)(g_FastPos[pos >> 30] + 60);
        }

        private static uint GetPosSlot2(uint pos)
        {
            if (pos < (1u << 17))
            {
                return (uint)(g_FastPos[pos >> 6] + 12);
            }
            if (pos < (1u << 27))
            {
                return (uint)(g_FastPos[pos >> 16] + 32);
            }
            return (uint)(g_FastPos[pos >> 26] + 52);
        }

        private sealed class LiteralEncoder
        {
            internal struct Encoder2
            {
                private BitEncoder[] _encoders;

                public void Create()
                {
                    _encoders = new BitEncoder[0x300];
                }

                public void Init()
                {
                    for (int i = 0; i < 0x300; i++)
                    {
                        _encoders[i].Init();
                    }
                }

                public void Encode(RangeCoder.Encoder rangeEncoder, byte symbol)
                {
                    uint context = 1;
                    for (int i = 7; i >= 0; i--)
                    {
                        uint bit = (uint)((symbol >> i) & 1);
                        _encoders[context].Encode(rangeEncoder, bit);
                        context = (context << 1) | bit;
                    }
                }

                public void EncodeMatched(RangeCoder.Encoder rangeEncoder, byte matchByte, byte symbol)
                {
                    uint context = 1;
                    bool same = true;
                    for (int i = 7; i >= 0; i--)
                    {
                        uint bit = (uint)((symbol >> i) & 1);
                        uint state = context;
                        if (same)
                        {
                            uint matchBit = (uint)((matchByte >> i) & 1);
                            state += (1u + matchBit) << 8;
                            same = matchBit == bit;
                        }
                        _encoders[state].Encode(rangeEncoder, bit);
                        context = (context << 1) | bit;
                    }
                }

                public readonly uint GetPrice(bool matchMode, byte matchByte, byte symbol)
                {
                    uint price = 0;
                    uint context = 1;
                    int i = 7;
                    if (matchMode)
                    {
                        for (; i >= 0; i--)
                        {
                            uint matchBit = (uint)((matchByte >> i) & 1);
                            uint bit = (uint)((symbol >> i) & 1);
                            price += _encoders[((1u + matchBit) << 8) + context].GetPrice(bit);
                            context = (context << 1) | bit;
                            if (matchBit != bit)
                            {
                                i--;
                                break;
                            }
                        }
                    }
                    for (; i >= 0; i--)
                    {
                        uint bit = (uint)((symbol >> i) & 1);
                        price += _encoders[context].GetPrice(bit);
                        context = (context << 1) | bit;
                    }
                    return price;
                }
            }

            private Encoder2[] _coders = Array.Empty<Encoder2>();
            private int _numPrevBits;
            private int _numPosBits;
            private uint _posMask;

            public void Create(int numPosBits, int numPrevBits)
            {
                if (_coders.Length > 0 && _numPrevBits == numPrevBits && _numPosBits == numPosBits)
                {
                    return;
                }
                _numPosBits = numPosBits;
                _posMask = (1u << numPosBits) - 1u;
                _numPrevBits = numPrevBits;
                uint numStates = 1u << (_numPrevBits + _numPosBits);
                _coders = new Encoder2[numStates];
                for (uint i = 0; i < numStates; i++)
                {
                    _coders[i].Create();
                }
            }

            public void Init()
            {
                uint numStates = 1u << (_numPrevBits + _numPosBits);
                for (uint i = 0; i < numStates; i++)
                {
                    _coders[i].Init();
                }
            }

            public ref Encoder2 GetSubCoder(uint pos, byte prevByte)
            {
                return ref _coders[((pos & _posMask) << _numPrevBits) + (uint)(prevByte >> (8 - _numPrevBits))];
            }
        }

        private class LenEncoder
        {
            private BitEncoder _choice;
            private BitEncoder _choice2;
            private readonly BitTreeEncoder[] _lowCoder = new BitTreeEncoder[Base.kNumPosStatesEncodingMax];
            private readonly BitTreeEncoder[] _midCoder = new BitTreeEncoder[Base.kNumPosStatesEncodingMax];
            private BitTreeEncoder _highCoder = new BitTreeEncoder(Base.kNumHighLenBits);

            public LenEncoder()
            {
                for (uint posState = 0; posState < Base.kNumPosStatesEncodingMax; posState++)
                {
                    _lowCoder[posState] = new BitTreeEncoder(Base.kNumLowLenBits);
                    _midCoder[posState] = new BitTreeEncoder(Base.kNumMidLenBits);
                }
            }

            public void Init(uint numPosStates)
            {
                _choice.Init();
                _choice2.Init();
                for (uint posState = 0; posState < numPosStates; posState++)
                {
                    _lowCoder[posState].Init();
                    _midCoder[posState].Init();
                }
                _highCoder.Init();
            }

            public virtual void Encode(RangeCoder.Encoder rangeEncoder, uint symbol, uint posState)
            {
                if (symbol < Base.kNumLowLenSymbols)
                {
                    _choice.Encode(rangeEncoder, 0);
                    _lowCoder[posState].Encode(rangeEncoder, symbol);
                }
                else
                {
                    symbol -= Base.kNumLowLenSymbols;
                    _choice.Encode(rangeEncoder, 1);
                    if (symbol < Base.kNumMidLenSymbols)
                    {
                        _choice2.Encode(rangeEncoder, 0);
                        _midCoder[posState].Encode(rangeEncoder, symbol);
                    }
                    else
                    {
                        _choice2.Encode(rangeEncoder, 1);
                        _highCoder.Encode(rangeEncoder, symbol - Base.kNumMidLenSymbols);
                    }
                }
            }

            public void SetPrices(uint posState, uint numSymbols, uint[] prices, uint st)
            {
                uint a0 = _choice.GetPrice0();
                uint a1 = _choice.GetPrice1();
                uint b0 = a1 + _choice2.GetPrice0();
                uint b1 = a1 + _choice2.GetPrice1();
                uint i = 0;
                for (; i < Base.kNumLowLenSymbols; i++)
                {
                    if (i >= numSymbols)
                    {
                        return;
                    }
                    prices[st + i] = a0 + _lowCoder[posState].GetPrice(i);
                }
                for (; i < Base.kNumLowLenSymbols + Base.kNumMidLenSymbols; i++)
                {
                    if (i >= numSymbols)
                    {
                        return;
                    }
                    prices[st + i] = b0 + _midCoder[posState].GetPrice(i - Base.kNumLowLenSymbols);
                }
                for (; i < numSymbols; i++)
                {
                    prices[st + i] = b1 + _highCoder.GetPrice(i - Base.kNumLowLenSymbols - Base.kNumMidLenSymbols);
                }
            }
        }

        private sealed class LenPriceTableEncoder : LenEncoder
        {
            private readonly uint[] _prices = new uint[Base.kNumLenSymbols << Base.kNumPosStatesBitsEncodingMax];
            private uint _tableSize;
            private readonly uint[] _counters = new uint[Base.kNumPosStatesEncodingMax];

            public void SetTableSize(uint tableSize)
            {
                _tableSize = tableSize;
            }

            public uint GetPrice(uint symbol, uint posState)
            {
                return _prices[posState * Base.kNumLenSymbols + symbol];
            }

            private void UpdateTable(uint posState)
            {
                SetPrices(posState, _tableSize, _prices, posState * Base.kNumLenSymbols);
                _counters[posState] = _tableSize;
            }

            public void UpdateTables(uint numPosStates)
            {
                for (uint posState = 0; posState < numPosStates; posState++)
                {
                    UpdateTable(posState);
                }
            }

            public override void Encode(RangeCoder.Encoder rangeEncoder, uint symbol, uint posState)
            {
                base.Encode(rangeEncoder, symbol, posState);
                if (--_counters[posState] == 0)
                {
                    UpdateTable(posState);
                }
            }
        }

        private struct Optimal
        {
            public Base.State State;
            public bool Prev1IsChar;
            public bool Prev2;
            public uint PosPrev2;
            public uint BackPrev2;
            public uint Price;
            public uint PosPrev;
            public uint BackPrev;
            public uint Backs0;
            public uint Backs1;
            public uint Backs2;
            public uint Backs3;

            public void MakeAsChar()
            {
                BackPrev = 0xFFFFFFFFu;
                Prev1IsChar = false;
            }

            public void MakeAsShortRep()
            {
                BackPrev = 0;
                Prev1IsChar = false;
            }

            public readonly bool IsShortRep() => BackPrev == 0;
        }

        private Base.State _state;
        private byte _previousByte;
        private readonly uint[] _repDistances = new uint[Base.kNumRepDistances];

        private readonly Optimal[] _optimum = new Optimal[kNumOpts];
        private readonly System.Buffers.ArrayPool<uint>? _matchFinderSonPool;
        private LZ.BinTree? _matchFinder;
        private readonly RangeCoder.Encoder _rangeEncoder = new();

        private readonly BitEncoder[] _isMatch = new BitEncoder[Base.kNumStates << Base.kNumPosStatesBitsMax];
        private readonly BitEncoder[] _isRep = new BitEncoder[Base.kNumStates];
        private readonly BitEncoder[] _isRepG0 = new BitEncoder[Base.kNumStates];
        private readonly BitEncoder[] _isRepG1 = new BitEncoder[Base.kNumStates];
        private readonly BitEncoder[] _isRepG2 = new BitEncoder[Base.kNumStates];
        private readonly BitEncoder[] _isRep0Long = new BitEncoder[Base.kNumStates << Base.kNumPosStatesBitsMax];

        private readonly BitTreeEncoder[] _posSlotEncoder = new BitTreeEncoder[Base.kNumLenToPosStates];
        private readonly BitEncoder[] _posEncoders = new BitEncoder[Base.kNumFullDistances - Base.kEndPosModelIndex];
        private BitTreeEncoder _posAlignEncoder = new BitTreeEncoder(Base.kNumAlignBits);

        private readonly LenPriceTableEncoder _lenEncoder = new();
        private readonly LenPriceTableEncoder _repMatchLenEncoder = new();
        private readonly LiteralEncoder _literalEncoder = new();

        private readonly uint[] _matchDistances = new uint[Base.kMatchMaxLen * 2 + 2];

        private uint _numFastBytes = kNumFastBytesDefault;
        private uint _longestMatchLength;
        private uint _numDistancePairs;
        private uint _additionalOffset;
        private uint _optimumEndIndex;
        private uint _optimumCurrentIndex;
        private bool _longestMatchWasFound;

        private readonly uint[] _posSlotPrices = new uint[1 << (Base.kNumPosSlotBits + Base.kNumLenToPosStatesBits)];
        private readonly uint[] _distancesPrices = new uint[Base.kNumFullDistances << Base.kNumLenToPosStatesBits];
        private readonly uint[] _alignPrices = new uint[Base.kAlignTableSize];
        private uint _alignPriceCount;
        private uint _distTableSize = kDefaultDictionaryLogSize * 2;

        private int _posStateBits = 2;
        private uint _posStateMask = 4 - 1;
        private int _numLiteralPosStateBits = 0;
        private int _numLiteralContextBits = 3;

        private uint _dictionarySize = 1u << kDefaultDictionaryLogSize;
        private uint _dictionarySizePrev = 0xFFFFFFFFu;
        private uint _numFastBytesPrev = 0xFFFFFFFFu;

        private long _nowPos64;
        private bool _finished;
        private bool _writeEndMark;
        private bool _needReleaseMFStream;

        private readonly uint[] _reps = new uint[Base.kNumRepDistances];
        private readonly uint[] _repLens = new uint[Base.kNumRepDistances];
        private uint _matchPriceCount;

        public long ProcessedInSize => _nowPos64;
        public long EncodedBytesWritten => _rangeEncoder.BytesWritten;

        public Encoder()
            : this(null)
        {
        }

        public Encoder(System.Buffers.ArrayPool<uint>? matchFinderSonPool)
        {
            _matchFinderSonPool = matchFinderSonPool;
            for (int i = 0; i < Base.kNumLenToPosStates; i++)
            {
                _posSlotEncoder[i] = new BitTreeEncoder(Base.kNumPosSlotBits);
            }
        }

        public void Configure(
            int dictionarySize = 1 << kDefaultDictionaryLogSize,
            int lc = 3,
            int lp = 0,
            int pb = 2,
            int numFastBytes = (int)kNumFastBytesDefault,
            bool writeEndMarker = false)
        {
            if (dictionarySize < (1 << 12) || dictionarySize > (1 << 27))
            {
                throw new ArgumentOutOfRangeException(nameof(dictionarySize), "LZMA dictionary size must be between 4 KiB and 128 MiB.");
            }
            if (lc < 0 || lc > (int)Base.kNumLitContextBitsMax)
            {
                throw new ArgumentOutOfRangeException(nameof(lc));
            }
            if (lp < 0 || lp > (int)Base.kNumLitPosStatesBitsEncodingMax)
            {
                throw new ArgumentOutOfRangeException(nameof(lp));
            }
            if (pb < 0 || pb > Base.kNumPosStatesBitsEncodingMax)
            {
                throw new ArgumentOutOfRangeException(nameof(pb));
            }
            if (numFastBytes < 5 || numFastBytes > (int)Base.kMatchMaxLen)
            {
                throw new ArgumentOutOfRangeException(nameof(numFastBytes));
            }

            _dictionarySize = (uint)dictionarySize;
            int dicLogSize = 0;
            while (dicLogSize < 30 && _dictionarySize > (1u << dicLogSize))
            {
                dicLogSize++;
            }
            _distTableSize = (uint)(dicLogSize * 2);

            _numLiteralContextBits = lc;
            _numLiteralPosStateBits = lp;
            _posStateBits = pb;
            _posStateMask = (1u << pb) - 1u;
            _numFastBytes = (uint)numFastBytes;
            _writeEndMark = writeEndMarker;
        }

        public void WriteCoderProperties(Stream outStream)
        {
            ArgumentNullException.ThrowIfNull(outStream);
            Span<byte> properties = stackalloc byte[5];
            properties[0] = (byte)((_posStateBits * 5 + _numLiteralPosStateBits) * 9 + _numLiteralContextBits);
            BinaryPrimitives.WriteUInt32LittleEndian(properties.Slice(1, 4), _dictionarySize);
            outStream.Write(properties);
        }

        public void Code(Stream inStream, Stream outStream, long inSize, long outSize, ICodeProgress? progress)
        {
            Code(inStream, outStream, inSize, outSize, progress, CancellationToken.None);
        }

        public void Code(
            Stream inStream,
            Stream outStream,
            long inSize,
            long outSize,
            ICodeProgress? progress,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(inStream);
            ArgumentNullException.ThrowIfNull(outStream);

            _needReleaseMFStream = false;
            try
            {
                SetStreams(inStream, outStream);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CodeOneBlock(out long processedInSize, out long processedOutSize, out bool finished, cancellationToken);
                    if (finished)
                    {
                        return;
                    }
                    progress?.SetProgress(processedInSize, processedOutSize);
                }
            }
            finally
            {
                ReleaseStreams();
            }
        }

        private void BaseInit()
        {
            _state.Init();
            _previousByte = 0;
            for (uint i = 0; i < Base.kNumRepDistances; i++)
            {
                _repDistances[i] = 0;
            }
        }

        private void Create()
        {
            _matchFinder ??= new LZ.BinTree(_matchFinderSonPool);
            _literalEncoder.Create(_numLiteralPosStateBits, _numLiteralContextBits);

            if (_dictionarySize == _dictionarySizePrev && _numFastBytesPrev == _numFastBytes)
            {
                return;
            }

            _matchFinder.Create(_dictionarySize, kNumOpts, _numFastBytes, Base.kMatchMaxLen + 1u);
            _dictionarySizePrev = _dictionarySize;
            _numFastBytesPrev = _numFastBytes;
        }

        private void SetStreams(Stream inStream, Stream outStream)
        {
            _finished = false;
            Create();
            _rangeEncoder.SetStream(outStream);
            Init();
            FillDistancesPrices();
            FillAlignPrices();

            _lenEncoder.SetTableSize(_numFastBytes + 1u - Base.kMatchMinLen);
            _lenEncoder.UpdateTables(1u << _posStateBits);
            _repMatchLenEncoder.SetTableSize(_numFastBytes + 1u - Base.kMatchMinLen);
            _repMatchLenEncoder.UpdateTables(1u << _posStateBits);

            _nowPos64 = 0;
            _matchFinder!.SetStream(inStream);
            _matchFinder.Init();
            _needReleaseMFStream = true;
        }

        private void ReleaseStreams()
        {
            if (_matchFinder != null && _needReleaseMFStream)
            {
                _matchFinder.ReleaseStream();
                _needReleaseMFStream = false;
            }
            _rangeEncoder.ReleaseStream();
        }

        private void Init()
        {
            BaseInit();
            _rangeEncoder.Init();

            for (uint i = 0; i < Base.kNumStates; i++)
            {
                for (uint j = 0; j <= _posStateMask; j++)
                {
                    uint complexState = (i << Base.kNumPosStatesBitsMax) + j;
                    _isMatch[complexState].Init();
                    _isRep0Long[complexState].Init();
                }
                _isRep[i].Init();
                _isRepG0[i].Init();
                _isRepG1[i].Init();
                _isRepG2[i].Init();
            }

            _literalEncoder.Init();
            for (uint i = 0; i < Base.kNumLenToPosStates; i++)
            {
                _posSlotEncoder[i].Init();
            }
            for (uint i = 0; i < Base.kNumFullDistances - Base.kEndPosModelIndex; i++)
            {
                _posEncoders[i].Init();
            }

            _lenEncoder.Init(1u << _posStateBits);
            _repMatchLenEncoder.Init(1u << _posStateBits);
            _posAlignEncoder.Init();

            _longestMatchWasFound = false;
            _optimumEndIndex = 0;
            _optimumCurrentIndex = 0;
            _additionalOffset = 0;
        }

        private void ReadMatchDistances(out uint lenRes, out uint numDistancePairs)
        {
            lenRes = 0;
            numDistancePairs = _matchFinder!.GetMatches(_matchDistances);
            if (numDistancePairs > 0)
            {
                lenRes = _matchDistances[numDistancePairs - 2];
                if (lenRes == _numFastBytes)
                {
                    lenRes += _matchFinder.GetMatchLen(
                        (int)lenRes - 1,
                        _matchDistances[numDistancePairs - 1],
                        Base.kMatchMaxLen - lenRes);
                }
            }
            _additionalOffset++;
        }

        private void MovePos(uint num)
        {
            if (num > 0)
            {
                _matchFinder!.Skip(num);
                _additionalOffset += num;
            }
        }

        private uint GetRepLen1Price(Base.State state, uint posState)
        {
            return _isRepG0[state.Index].GetPrice0()
                + _isRep0Long[(state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice0();
        }

        private uint GetPureRepPrice(uint repIndex, Base.State state, uint posState)
        {
            uint price;
            if (repIndex == 0)
            {
                price = _isRepG0[state.Index].GetPrice0();
                price += _isRep0Long[(state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice1();
            }
            else
            {
                price = _isRepG0[state.Index].GetPrice1();
                if (repIndex == 1)
                {
                    price += _isRepG1[state.Index].GetPrice0();
                }
                else
                {
                    price += _isRepG1[state.Index].GetPrice1();
                    price += _isRepG2[state.Index].GetPrice(repIndex - 2u);
                }
            }
            return price;
        }

        private uint GetRepPrice(uint repIndex, uint len, Base.State state, uint posState)
        {
            uint price = _repMatchLenEncoder.GetPrice(len - Base.kMatchMinLen, posState);
            return price + GetPureRepPrice(repIndex, state, posState);
        }

        private uint GetPosLenPrice(uint pos, uint len, uint posState)
        {
            uint price;
            uint lenToPosState = Base.GetLenToPosState(len);
            if (pos < Base.kNumFullDistances)
            {
                price = _distancesPrices[(lenToPosState * Base.kNumFullDistances) + pos];
            }
            else
            {
                price = _posSlotPrices[(lenToPosState << Base.kNumPosSlotBits) + GetPosSlot2(pos)]
                    + _alignPrices[pos & Base.kAlignMask];
            }
            return price + _lenEncoder.GetPrice(len - Base.kMatchMinLen, posState);
        }

        private uint Backward(out uint backRes, uint cur)
        {
            _optimumEndIndex = cur;
            uint posMem = _optimum[cur].PosPrev;
            uint backMem = _optimum[cur].BackPrev;
            do
            {
                if (_optimum[cur].Prev1IsChar)
                {
                    _optimum[posMem].MakeAsChar();
                    _optimum[posMem].PosPrev = posMem - 1u;
                    if (_optimum[cur].Prev2)
                    {
                        _optimum[posMem - 1u].Prev1IsChar = false;
                        _optimum[posMem - 1u].PosPrev = _optimum[cur].PosPrev2;
                        _optimum[posMem - 1u].BackPrev = _optimum[cur].BackPrev2;
                    }
                }
                uint posPrev = posMem;
                uint backCur = backMem;

                backMem = _optimum[posPrev].BackPrev;
                posMem = _optimum[posPrev].PosPrev;

                _optimum[posPrev].BackPrev = backCur;
                _optimum[posPrev].PosPrev = cur;
                cur = posPrev;
            }
            while (cur > 0);
            backRes = _optimum[0].BackPrev;
            _optimumCurrentIndex = _optimum[0].PosPrev;
            return _optimumCurrentIndex;
        }

        private uint GetOptimum(uint position, out uint backRes)
        {
            if (_optimumEndIndex != _optimumCurrentIndex)
            {
                uint lenRes = _optimum[_optimumCurrentIndex].PosPrev - _optimumCurrentIndex;
                backRes = _optimum[_optimumCurrentIndex].BackPrev;
                _optimumCurrentIndex = _optimum[_optimumCurrentIndex].PosPrev;
                return lenRes;
            }

            _optimumCurrentIndex = 0;
            _optimumEndIndex = 0;

            uint lenMain;
            uint numDistancePairs;
            if (!_longestMatchWasFound)
            {
                ReadMatchDistances(out lenMain, out numDistancePairs);
            }
            else
            {
                lenMain = _longestMatchLength;
                numDistancePairs = _numDistancePairs;
                _longestMatchWasFound = false;
            }

            uint numAvailableBytes = _matchFinder!.GetNumAvailableBytes() + 1u;
            if (numAvailableBytes < 2)
            {
                backRes = 0xFFFFFFFFu;
                return 1;
            }
            if (numAvailableBytes > Base.kMatchMaxLen)
            {
                numAvailableBytes = Base.kMatchMaxLen;
            }

            uint repMaxIndex = 0;
            for (uint i = 0; i < Base.kNumRepDistances; i++)
            {
                _reps[i] = _repDistances[i];
                _repLens[i] = _matchFinder.GetMatchLen(-1, _reps[i], Base.kMatchMaxLen);
                if (_repLens[i] > _repLens[repMaxIndex])
                {
                    repMaxIndex = i;
                }
            }
            if (_repLens[repMaxIndex] >= _numFastBytes)
            {
                backRes = repMaxIndex;
                uint lenRes = _repLens[repMaxIndex];
                MovePos(lenRes - 1u);
                return lenRes;
            }

            if (lenMain >= _numFastBytes)
            {
                backRes = _matchDistances[numDistancePairs - 1u] + Base.kNumRepDistances;
                MovePos(lenMain - 1u);
                return lenMain;
            }

            byte currentByte = _matchFinder.GetIndexByte(-1);
            byte matchByte = _matchFinder.GetIndexByte(unchecked((int)(0u - _repDistances[0] - 1u - 1u)));

            if (lenMain < 2 && currentByte != matchByte && _repLens[repMaxIndex] < 2)
            {
                backRes = 0xFFFFFFFFu;
                return 1;
            }

            _optimum[0].State = _state;
            uint posState = position & _posStateMask;

            _optimum[1].Price = _isMatch[(_state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice0()
                + _literalEncoder.GetSubCoder(position, _previousByte).GetPrice(!_state.IsCharState(), matchByte, currentByte);
            _optimum[1].MakeAsChar();

            uint matchPrice = _isMatch[(_state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice1();
            uint repMatchPrice = matchPrice + _isRep[_state.Index].GetPrice1();

            if (matchByte == currentByte)
            {
                uint shortRepPrice = repMatchPrice + GetRepLen1Price(_state, posState);
                if (shortRepPrice < _optimum[1].Price)
                {
                    _optimum[1].Price = shortRepPrice;
                    _optimum[1].MakeAsShortRep();
                }
            }

            uint lenEnd = lenMain >= _repLens[repMaxIndex] ? lenMain : _repLens[repMaxIndex];
            if (lenEnd < 2)
            {
                backRes = _optimum[1].BackPrev;
                return 1;
            }

            _optimum[1].PosPrev = 0;
            _optimum[0].Backs0 = _reps[0];
            _optimum[0].Backs1 = _reps[1];
            _optimum[0].Backs2 = _reps[2];
            _optimum[0].Backs3 = _reps[3];

            uint len = lenEnd;
            do
            {
                _optimum[len--].Price = kIfinityPrice;
            }
            while (len >= 2);

            for (uint i = 0; i < Base.kNumRepDistances; i++)
            {
                uint repLen = _repLens[i];
                if (repLen < 2)
                {
                    continue;
                }
                uint price = repMatchPrice + GetPureRepPrice(i, _state, posState);
                do
                {
                    uint curAndLenPrice = price + _repMatchLenEncoder.GetPrice(repLen - 2u, posState);
                    ref Optimal optimum = ref _optimum[repLen];
                    if (curAndLenPrice < optimum.Price)
                    {
                        optimum.Price = curAndLenPrice;
                        optimum.PosPrev = 0;
                        optimum.BackPrev = i;
                        optimum.Prev1IsChar = false;
                    }
                }
                while (--repLen >= 2);
            }

            uint normalMatchPrice = matchPrice + _isRep[_state.Index].GetPrice0();
            len = _repLens[0] >= 2 ? _repLens[0] + 1u : 2u;
            if (len <= lenMain)
            {
                uint offs = 0;
                while (len > _matchDistances[offs])
                {
                    offs += 2;
                }
                for (;; len++)
                {
                    uint distance = _matchDistances[offs + 1u];
                    uint curAndLenPrice = normalMatchPrice + GetPosLenPrice(distance, len, posState);
                    ref Optimal optimum = ref _optimum[len];
                    if (curAndLenPrice < optimum.Price)
                    {
                        optimum.Price = curAndLenPrice;
                        optimum.PosPrev = 0;
                        optimum.BackPrev = distance + Base.kNumRepDistances;
                        optimum.Prev1IsChar = false;
                    }
                    if (len == _matchDistances[offs])
                    {
                        offs += 2;
                        if (offs == numDistancePairs)
                        {
                            break;
                        }
                    }
                }
            }

            uint cur = 0;
            while (true)
            {
                cur++;
                if (cur == lenEnd)
                {
                    return Backward(out backRes, cur);
                }

                ReadMatchDistances(out uint newLen, out numDistancePairs);
                if (newLen >= _numFastBytes)
                {
                    _numDistancePairs = numDistancePairs;
                    _longestMatchLength = newLen;
                    _longestMatchWasFound = true;
                    return Backward(out backRes, cur);
                }

                position++;
                uint posPrev = _optimum[cur].PosPrev;
                Base.State state;
                if (_optimum[cur].Prev1IsChar)
                {
                    posPrev--;
                    if (_optimum[cur].Prev2)
                    {
                        state = _optimum[_optimum[cur].PosPrev2].State;
                        if (_optimum[cur].BackPrev2 < Base.kNumRepDistances)
                        {
                            state.UpdateRep();
                        }
                        else
                        {
                            state.UpdateMatch();
                        }
                    }
                    else
                    {
                        state = _optimum[posPrev].State;
                    }
                    state.UpdateChar();
                }
                else
                {
                    state = _optimum[posPrev].State;
                }

                if (posPrev == cur - 1u)
                {
                    if (_optimum[cur].IsShortRep())
                    {
                        state.UpdateShortRep();
                    }
                    else
                    {
                        state.UpdateChar();
                    }
                }
                else
                {
                    uint pos;
                    if (_optimum[cur].Prev1IsChar && _optimum[cur].Prev2)
                    {
                        posPrev = _optimum[cur].PosPrev2;
                        pos = _optimum[cur].BackPrev2;
                        state.UpdateRep();
                    }
                    else
                    {
                        pos = _optimum[cur].BackPrev;
                        if (pos < Base.kNumRepDistances)
                        {
                            state.UpdateRep();
                        }
                        else
                        {
                            state.UpdateMatch();
                        }
                    }
                    Optimal opt = _optimum[posPrev];
                    if (pos < Base.kNumRepDistances)
                    {
                        if (pos == 0)
                        {
                            _reps[0] = opt.Backs0;
                            _reps[1] = opt.Backs1;
                            _reps[2] = opt.Backs2;
                            _reps[3] = opt.Backs3;
                        }
                        else if (pos == 1)
                        {
                            _reps[0] = opt.Backs1;
                            _reps[1] = opt.Backs0;
                            _reps[2] = opt.Backs2;
                            _reps[3] = opt.Backs3;
                        }
                        else if (pos == 2)
                        {
                            _reps[0] = opt.Backs2;
                            _reps[1] = opt.Backs0;
                            _reps[2] = opt.Backs1;
                            _reps[3] = opt.Backs3;
                        }
                        else
                        {
                            _reps[0] = opt.Backs3;
                            _reps[1] = opt.Backs0;
                            _reps[2] = opt.Backs1;
                            _reps[3] = opt.Backs2;
                        }
                    }
                    else
                    {
                        _reps[0] = pos - Base.kNumRepDistances;
                        _reps[1] = opt.Backs0;
                        _reps[2] = opt.Backs1;
                        _reps[3] = opt.Backs2;
                    }
                }

                _optimum[cur].State = state;
                _optimum[cur].Backs0 = _reps[0];
                _optimum[cur].Backs1 = _reps[1];
                _optimum[cur].Backs2 = _reps[2];
                _optimum[cur].Backs3 = _reps[3];

                uint curPrice = _optimum[cur].Price;
                currentByte = _matchFinder.GetIndexByte(-1);
                matchByte = _matchFinder.GetIndexByte(unchecked((int)(0u - _reps[0] - 1u - 1u)));
                posState = position & _posStateMask;

                uint curAnd1Price = curPrice
                    + _isMatch[(state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice0()
                    + _literalEncoder.GetSubCoder(position, _matchFinder.GetIndexByte(-2)).GetPrice(!state.IsCharState(), matchByte, currentByte);

                bool nextIsChar = false;
                if (curAnd1Price < _optimum[cur + 1u].Price)
                {
                    _optimum[cur + 1u].Price = curAnd1Price;
                    _optimum[cur + 1u].PosPrev = cur;
                    _optimum[cur + 1u].MakeAsChar();
                    nextIsChar = true;
                }

                matchPrice = curPrice + _isMatch[(state.Index << Base.kNumPosStatesBitsMax) + posState].GetPrice1();
                repMatchPrice = matchPrice + _isRep[state.Index].GetPrice1();

                if (matchByte == currentByte && !(_optimum[cur + 1u].PosPrev < cur && _optimum[cur + 1u].BackPrev == 0))
                {
                    uint shortRepPrice = repMatchPrice + GetRepLen1Price(state, posState);
                    if (shortRepPrice <= _optimum[cur + 1u].Price)
                    {
                        _optimum[cur + 1u].Price = shortRepPrice;
                        _optimum[cur + 1u].PosPrev = cur;
                        _optimum[cur + 1u].MakeAsShortRep();
                        nextIsChar = true;
                    }
                }

                uint numAvailableBytesFull = _matchFinder.GetNumAvailableBytes() + 1u;
                numAvailableBytesFull = Math.Min(kNumOpts - 1u - cur, numAvailableBytesFull);
                numAvailableBytes = numAvailableBytesFull;

                if (numAvailableBytes < 2)
                {
                    continue;
                }
                if (numAvailableBytes > _numFastBytes)
                {
                    numAvailableBytes = _numFastBytes;
                }

                if (!nextIsChar && matchByte != currentByte)
                {
                    uint t = Math.Min(numAvailableBytesFull - 1u, _numFastBytes);
                    uint lenTest2 = _matchFinder.GetMatchLen(0, _reps[0], t);
                    if (lenTest2 >= 2)
                    {
                        Base.State state2 = state;
                        state2.UpdateChar();
                        uint posStateNext = (position + 1u) & _posStateMask;
                        uint nextRepMatchPrice = curAnd1Price
                            + _isMatch[(state2.Index << Base.kNumPosStatesBitsMax) + posStateNext].GetPrice1()
                            + _isRep[state2.Index].GetPrice1();
                        uint offset = cur + 1u + lenTest2;
                        while (lenEnd < offset)
                        {
                            _optimum[++lenEnd].Price = kIfinityPrice;
                        }
                        uint curAndLenPrice = nextRepMatchPrice + GetRepPrice(0, lenTest2, state2, posStateNext);
                        ref Optimal optimum = ref _optimum[offset];
                        if (curAndLenPrice < optimum.Price)
                        {
                            optimum.Price = curAndLenPrice;
                            optimum.PosPrev = cur + 1u;
                            optimum.BackPrev = 0;
                            optimum.Prev1IsChar = true;
                            optimum.Prev2 = false;
                        }
                    }
                }

                uint startLen = 2;
                for (uint repIndex = 0; repIndex < Base.kNumRepDistances; repIndex++)
                {
                    uint lenTest = _matchFinder.GetMatchLen(-1, _reps[repIndex], numAvailableBytes);
                    if (lenTest < 2)
                    {
                        continue;
                    }
                    uint lenTestTemp = lenTest;
                    do
                    {
                        while (lenEnd < cur + lenTest)
                        {
                            _optimum[++lenEnd].Price = kIfinityPrice;
                        }
                        uint curAndLenPrice = repMatchPrice + GetRepPrice(repIndex, lenTest, state, posState);
                        ref Optimal optimum = ref _optimum[cur + lenTest];
                        if (curAndLenPrice < optimum.Price)
                        {
                            optimum.Price = curAndLenPrice;
                            optimum.PosPrev = cur;
                            optimum.BackPrev = repIndex;
                            optimum.Prev1IsChar = false;
                        }
                    }
                    while (--lenTest >= 2);
                    lenTest = lenTestTemp;

                    if (repIndex == 0)
                    {
                        startLen = lenTest + 1u;
                    }

                    if (lenTest < numAvailableBytesFull)
                    {
                        uint t = Math.Min(numAvailableBytesFull - 1u - lenTest, _numFastBytes);
                        uint lenTest2 = _matchFinder.GetMatchLen((int)lenTest, _reps[repIndex], t);
                        if (lenTest2 >= 2)
                        {
                            Base.State state2 = state;
                            state2.UpdateRep();
                            uint posStateNext = (position + lenTest) & _posStateMask;
                            uint curAndLenCharPrice = repMatchPrice
                                + GetRepPrice(repIndex, lenTest, state, posState)
                                + _isMatch[(state2.Index << Base.kNumPosStatesBitsMax) + posStateNext].GetPrice0()
                                + _literalEncoder.GetSubCoder(position + lenTest, _matchFinder.GetIndexByte((int)lenTest - 1 - 1))
                                    .GetPrice(true, _matchFinder.GetIndexByte((int)lenTest - 1 - (int)(_reps[repIndex] + 1u)), _matchFinder.GetIndexByte((int)lenTest - 1));
                            state2.UpdateChar();
                            posStateNext = (position + lenTest + 1u) & _posStateMask;
                            uint nextMatchPrice = curAndLenCharPrice + _isMatch[(state2.Index << Base.kNumPosStatesBitsMax) + posStateNext].GetPrice1();
                            uint nextRepMatchPrice = nextMatchPrice + _isRep[state2.Index].GetPrice1();

                            uint offset = lenTest + 1u + lenTest2;
                            while (lenEnd < cur + offset)
                            {
                                _optimum[++lenEnd].Price = kIfinityPrice;
                            }
                            uint curAndLenPrice = nextRepMatchPrice + GetRepPrice(0, lenTest2, state2, posStateNext);
                            ref Optimal optimum = ref _optimum[cur + offset];
                            if (curAndLenPrice < optimum.Price)
                            {
                                optimum.Price = curAndLenPrice;
                                optimum.PosPrev = cur + lenTest + 1u;
                                optimum.BackPrev = 0;
                                optimum.Prev1IsChar = true;
                                optimum.Prev2 = true;
                                optimum.PosPrev2 = cur;
                                optimum.BackPrev2 = repIndex;
                            }
                        }
                    }
                }

                if (newLen > numAvailableBytes)
                {
                    newLen = numAvailableBytes;
                    numDistancePairs = 0;
                    while (newLen > _matchDistances[numDistancePairs])
                    {
                        numDistancePairs += 2;
                    }
                    _matchDistances[numDistancePairs] = newLen;
                    numDistancePairs += 2;
                }

                if (newLen >= startLen)
                {
                    normalMatchPrice = matchPrice + _isRep[state.Index].GetPrice0();
                    while (lenEnd < cur + newLen)
                    {
                        _optimum[++lenEnd].Price = kIfinityPrice;
                    }

                    uint offs = 0;
                    while (startLen > _matchDistances[offs])
                    {
                        offs += 2;
                    }

                    for (uint lenTest = startLen;; lenTest++)
                    {
                        uint curBack = _matchDistances[offs + 1u];
                        uint curAndLenPrice = normalMatchPrice + GetPosLenPrice(curBack, lenTest, posState);
                        ref Optimal optimum = ref _optimum[cur + lenTest];
                        if (curAndLenPrice < optimum.Price)
                        {
                            optimum.Price = curAndLenPrice;
                            optimum.PosPrev = cur;
                            optimum.BackPrev = curBack + Base.kNumRepDistances;
                            optimum.Prev1IsChar = false;
                        }

                        if (lenTest == _matchDistances[offs])
                        {
                            if (lenTest < numAvailableBytesFull)
                            {
                                uint t = Math.Min(numAvailableBytesFull - 1u - lenTest, _numFastBytes);
                                uint lenTest2 = _matchFinder.GetMatchLen((int)lenTest, curBack, t);
                                if (lenTest2 >= 2)
                                {
                                    Base.State state2 = state;
                                    state2.UpdateMatch();
                                    uint posStateNext = (position + lenTest) & _posStateMask;
                                    uint curAndLenCharPrice = curAndLenPrice
                                        + _isMatch[(state2.Index << Base.kNumPosStatesBitsMax) + posStateNext].GetPrice0()
                                        + _literalEncoder.GetSubCoder(position + lenTest, _matchFinder.GetIndexByte((int)lenTest - 1 - 1))
                                            .GetPrice(true, _matchFinder.GetIndexByte((int)lenTest - (int)(curBack + 1u) - 1), _matchFinder.GetIndexByte((int)lenTest - 1));
                                    state2.UpdateChar();
                                    posStateNext = (position + lenTest + 1u) & _posStateMask;
                                    uint nextMatchPrice = curAndLenCharPrice + _isMatch[(state2.Index << Base.kNumPosStatesBitsMax) + posStateNext].GetPrice1();
                                    uint nextRepMatchPrice = nextMatchPrice + _isRep[state2.Index].GetPrice1();

                                    uint offset = lenTest + 1u + lenTest2;
                                    while (lenEnd < cur + offset)
                                    {
                                        _optimum[++lenEnd].Price = kIfinityPrice;
                                    }
                                    curAndLenPrice = nextRepMatchPrice + GetRepPrice(0, lenTest2, state2, posStateNext);
                                    ref Optimal opt2 = ref _optimum[cur + offset];
                                    if (curAndLenPrice < opt2.Price)
                                    {
                                        opt2.Price = curAndLenPrice;
                                        opt2.PosPrev = cur + lenTest + 1u;
                                        opt2.BackPrev = 0;
                                        opt2.Prev1IsChar = true;
                                        opt2.Prev2 = true;
                                        opt2.PosPrev2 = cur;
                                        opt2.BackPrev2 = curBack + Base.kNumRepDistances;
                                    }
                                }
                            }
                            offs += 2;
                            if (offs == numDistancePairs)
                            {
                                break;
                            }
                        }
                    }
                }
            }
        }

        private void WriteEndMarker(uint posState)
        {
            if (!_writeEndMark)
            {
                return;
            }

            _isMatch[(_state.Index << Base.kNumPosStatesBitsMax) + posState].Encode(_rangeEncoder, 1);
            _isRep[_state.Index].Encode(_rangeEncoder, 0);
            _state.UpdateMatch();
            const uint len = Base.kMatchMinLen;
            _lenEncoder.Encode(_rangeEncoder, len - Base.kMatchMinLen, posState);
            const uint posSlot = (1u << Base.kNumPosSlotBits) - 1u;
            uint lenToPosState = Base.GetLenToPosState(len);
            _posSlotEncoder[lenToPosState].Encode(_rangeEncoder, posSlot);
            const int footerBits = 30;
            const uint posReduced = (1u << footerBits) - 1u;
            _rangeEncoder.EncodeDirectBits(posReduced >> Base.kNumAlignBits, footerBits - Base.kNumAlignBits);
            _posAlignEncoder.ReverseEncode(_rangeEncoder, posReduced & Base.kAlignMask);
        }

        private void Flush(uint nowPos)
        {
            WriteEndMarker(nowPos & _posStateMask);
            _rangeEncoder.FlushData();
            _rangeEncoder.FlushStream();
        }

        private void CodeOneBlock(out long inSize, out long outSize, out bool finished, CancellationToken cancellationToken)
        {
            inSize = 0;
            outSize = 0;
            finished = true;

            if (_finished)
            {
                return;
            }

            long progressPosValuePrev = _nowPos64;
            if (_nowPos64 == 0)
            {
                if (_matchFinder!.GetNumAvailableBytes() == 0)
                {
                    Flush((uint)_nowPos64);
                    _finished = true;
                    return;
                }
                ReadMatchDistances(out _, out _);
                uint posState = (uint)_nowPos64 & _posStateMask;
                _isMatch[(_state.Index << Base.kNumPosStatesBitsMax) + posState].Encode(_rangeEncoder, 0);
                _state.UpdateChar();
                byte curByte = _matchFinder.GetIndexByte(unchecked((int)(0u - _additionalOffset)));
                _literalEncoder.GetSubCoder((uint)_nowPos64, _previousByte).Encode(_rangeEncoder, curByte);
                _previousByte = curByte;
                _additionalOffset--;
                _nowPos64++;
            }

            if (_matchFinder!.GetNumAvailableBytes() == 0)
            {
                Flush((uint)_nowPos64);
                _finished = true;
                return;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                uint len = GetOptimum((uint)_nowPos64, out uint pos);
                uint posState = (uint)_nowPos64 & _posStateMask;
                uint complexState = (_state.Index << Base.kNumPosStatesBitsMax) + posState;

                if (len == 1 && pos == 0xFFFFFFFFu)
                {
                    _isMatch[complexState].Encode(_rangeEncoder, 0);
                    byte curByte = _matchFinder.GetIndexByte(unchecked((int)(0u - _additionalOffset)));
                    ref LiteralEncoder.Encoder2 subCoder = ref _literalEncoder.GetSubCoder((uint)_nowPos64, _previousByte);
                    if (!_state.IsCharState())
                    {
                        byte matchByte = _matchFinder.GetIndexByte(unchecked((int)(0u - _repDistances[0] - 1u - _additionalOffset)));
                        subCoder.EncodeMatched(_rangeEncoder, matchByte, curByte);
                    }
                    else
                    {
                        subCoder.Encode(_rangeEncoder, curByte);
                    }
                    _previousByte = curByte;
                    _state.UpdateChar();
                }
                else
                {
                    _isMatch[complexState].Encode(_rangeEncoder, 1);
                    if (pos < Base.kNumRepDistances)
                    {
                        _isRep[_state.Index].Encode(_rangeEncoder, 1);
                        if (pos == 0)
                        {
                            _isRepG0[_state.Index].Encode(_rangeEncoder, 0);
                            if (len == 1)
                            {
                                _isRep0Long[complexState].Encode(_rangeEncoder, 0);
                            }
                            else
                            {
                                _isRep0Long[complexState].Encode(_rangeEncoder, 1);
                            }
                        }
                        else
                        {
                            _isRepG0[_state.Index].Encode(_rangeEncoder, 1);
                            if (pos == 1)
                            {
                                _isRepG1[_state.Index].Encode(_rangeEncoder, 0);
                            }
                            else
                            {
                                _isRepG1[_state.Index].Encode(_rangeEncoder, 1);
                                _isRepG2[_state.Index].Encode(_rangeEncoder, pos - 2u);
                            }
                        }

                        if (len == 1)
                        {
                            _state.UpdateShortRep();
                        }
                        else
                        {
                            _repMatchLenEncoder.Encode(_rangeEncoder, len - Base.kMatchMinLen, posState);
                            _state.UpdateRep();
                        }

                        uint distance = _repDistances[pos];
                        if (pos != 0)
                        {
                            for (uint i = pos; i >= 1; i--)
                            {
                                _repDistances[i] = _repDistances[i - 1u];
                            }
                            _repDistances[0] = distance;
                        }
                    }
                    else
                    {
                        _isRep[_state.Index].Encode(_rangeEncoder, 0);
                        _state.UpdateMatch();
                        _lenEncoder.Encode(_rangeEncoder, len - Base.kMatchMinLen, posState);
                        pos -= Base.kNumRepDistances;
                        uint posSlot = GetPosSlot(pos);
                        uint lenToPosState = Base.GetLenToPosState(len);
                        _posSlotEncoder[lenToPosState].Encode(_rangeEncoder, posSlot);

                        if (posSlot >= Base.kStartPosModelIndex)
                        {
                            int footerBits = (int)((posSlot >> 1) - 1);
                            uint baseVal = (2u | (posSlot & 1u)) << footerBits;
                            uint posReduced = pos - baseVal;

                            if (posSlot < Base.kEndPosModelIndex)
                            {
                                BitTreeEncoder.ReverseEncode(_posEncoders, baseVal - posSlot - 1u, _rangeEncoder, footerBits, posReduced);
                            }
                            else
                            {
                                _rangeEncoder.EncodeDirectBits(posReduced >> Base.kNumAlignBits, footerBits - Base.kNumAlignBits);
                                _posAlignEncoder.ReverseEncode(_rangeEncoder, posReduced & Base.kAlignMask);
                                _alignPriceCount++;
                            }
                        }

                        uint distance = pos;
                        for (uint i = Base.kNumRepDistances - 1u; i >= 1; i--)
                        {
                            _repDistances[i] = _repDistances[i - 1u];
                        }
                        _repDistances[0] = distance;
                        _matchPriceCount++;
                    }
                    _previousByte = _matchFinder.GetIndexByte(unchecked((int)(len - 1u - _additionalOffset)));
                }

                _additionalOffset -= len;
                _nowPos64 += len;
                if (_additionalOffset == 0)
                {
                    if (_matchPriceCount >= (1u << 7))
                    {
                        FillDistancesPrices();
                    }
                    if (_alignPriceCount >= Base.kAlignTableSize)
                    {
                        FillAlignPrices();
                    }
                    inSize = _nowPos64;
                    outSize = _rangeEncoder.BytesWritten;
                    if (_matchFinder.GetNumAvailableBytes() == 0)
                    {
                        Flush((uint)_nowPos64);
                        _finished = true;
                        return;
                    }
                    if (_nowPos64 - progressPosValuePrev >= (1L << 12))
                    {
                        finished = false;
                        return;
                    }
                }
            }
        }

        private readonly uint[] _tempPrices = new uint[Base.kNumFullDistances];

        private void FillDistancesPrices()
        {
            for (uint i = Base.kStartPosModelIndex; i < Base.kNumFullDistances; i++)
            {
                uint posSlot = GetPosSlot(i);
                int footerBits = (int)((posSlot >> 1) - 1);
                uint baseVal = (2u | (posSlot & 1u)) << footerBits;
                _tempPrices[i] = BitTreeEncoder.ReverseGetPrice(_posEncoders, baseVal - posSlot - 1u, footerBits, i - baseVal);
            }

            for (uint lenToPosState = 0; lenToPosState < Base.kNumLenToPosStates; lenToPosState++)
            {
                BitTreeEncoder encoder = _posSlotEncoder[lenToPosState];
                uint st = lenToPosState << Base.kNumPosSlotBits;
                for (uint posSlot = 0; posSlot < _distTableSize; posSlot++)
                {
                    _posSlotPrices[st + posSlot] = encoder.GetPrice(posSlot);
                }
                for (uint posSlot = Base.kEndPosModelIndex; posSlot < _distTableSize; posSlot++)
                {
                    _posSlotPrices[st + posSlot] += (((posSlot >> 1) - 1u) - Base.kNumAlignBits) << BitEncoder.kNumBitPriceShiftBits;
                }

                uint st2 = lenToPosState * Base.kNumFullDistances;
                uint i;
                for (i = 0; i < Base.kStartPosModelIndex; i++)
                {
                    _distancesPrices[st2 + i] = _posSlotPrices[st + i];
                }
                for (; i < Base.kNumFullDistances; i++)
                {
                    _distancesPrices[st2 + i] = _posSlotPrices[st + GetPosSlot(i)] + _tempPrices[i];
                }
            }
            _matchPriceCount = 0;
        }

        private void FillAlignPrices()
        {
            for (uint i = 0; i < Base.kAlignTableSize; i++)
            {
                _alignPrices[i] = _posAlignEncoder.ReverseGetPrice(i);
            }
            _alignPriceCount = 0;
        }

        public void Dispose()
        {
            ReleaseStreams();
            _matchFinder?.Dispose();
            _matchFinder = null;
            _rangeEncoder.Dispose();
        }
    }
}
