#nullable enable
using System;
using System.Buffers;
using System.IO;

namespace SevenZip.Compression.RangeCoder
{
    internal sealed class Encoder : IDisposable
    {
        public const uint kTopValue = 1u << 24;
        private const int OutputBufferSize = 64 * 1024;

        private Stream? _stream;
        private byte[]? _buffer;
        private int _bufferPos;
        private long _bytesWritten;

        public ulong Low;
        public uint Range;
        private uint _cacheSize;
        private byte _cache;

        public long BytesWritten => _bytesWritten;

        public void SetStream(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _buffer ??= ArrayPool<byte>.Shared.Rent(OutputBufferSize);
            _bufferPos = 0;
            _bytesWritten = 0;
        }

        public void ReleaseStream()
        {
            FlushBuffer();
            _stream = null;
        }

        public void Init()
        {
            Low = 0;
            Range = 0xFFFFFFFFu;
            _cacheSize = 1;
            _cache = 0;
            _bufferPos = 0;
            _bytesWritten = 0;
        }

        public void FlushData()
        {
            for (int i = 0; i < 5; i++)
            {
                ShiftLow();
            }
            FlushBuffer();
        }

        public void FlushStream()
        {
            FlushBuffer();
        }

        private void FlushBuffer()
        {
            if (_bufferPos > 0 && _stream != null && _buffer != null)
            {
                _stream.Write(_buffer, 0, _bufferPos);
                _bufferPos = 0;
            }
        }

        private void WriteByteBuffered(byte b)
        {
            _buffer![_bufferPos++] = b;
            _bytesWritten++;
            if (_bufferPos == OutputBufferSize)
            {
                _stream!.Write(_buffer, 0, OutputBufferSize);
                _bufferPos = 0;
            }
        }

        public void ShiftLow()
        {
            uint lowHi = (uint)(Low >> 32);
            if (lowHi != 0 || Low < 0xFF000000UL)
            {
                byte temp = _cache;
                do
                {
                    WriteByteBuffered((byte)(temp + lowHi));
                    temp = 0xFF;
                }
                while (--_cacheSize != 0);
                _cache = (byte)(((uint)Low) >> 24);
            }
            _cacheSize++;
            Low = ((uint)Low) << 8;
        }

        public void EncodeDirectBits(uint v, int numTotalBits)
        {
            for (int i = numTotalBits - 1; i >= 0; i--)
            {
                Range >>= 1;
                if (((v >> i) & 1u) == 1u)
                {
                    Low += Range;
                }
                if (Range < kTopValue)
                {
                    Range <<= 8;
                    ShiftLow();
                }
            }
        }

        public void Dispose()
        {
            FlushBuffer();
            _stream = null;
            if (_buffer != null)
            {
                var buf = _buffer;
                _buffer = null;
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    internal struct BitEncoder
    {
        public const int kNumBitModelTotalBits = 11;
        public const uint kBitModelTotal = 1u << kNumBitModelTotalBits;
        private const int kNumMoveBits = 5;
        private const int kNumMoveReducingBits = 2;
        public const int kNumBitPriceShiftBits = 6;

        private static readonly uint[] ProbPrices = BuildProbPrices();

        private uint _prob;

        private static uint[] BuildProbPrices()
        {
            var prices = new uint[kBitModelTotal >> kNumMoveReducingBits];
            const int kNumBits = kNumBitModelTotalBits - kNumMoveReducingBits;
            for (int i = kNumBits - 1; i >= 0; i--)
            {
                uint start = 1u << (kNumBits - i - 1);
                uint end = 1u << (kNumBits - i);
                for (uint j = start; j < end; j++)
                {
                    prices[j] = ((uint)i << kNumBitPriceShiftBits) +
                        (((end - j) << kNumBitPriceShiftBits) >> (kNumBits - i - 1));
                }
            }
            return prices;
        }

        public void Init()
        {
            _prob = kBitModelTotal >> 1;
        }

        public void Encode(Encoder encoder, uint symbol)
        {
            uint newBound = (encoder.Range >> kNumBitModelTotalBits) * _prob;
            if (symbol == 0)
            {
                encoder.Range = newBound;
                _prob += (kBitModelTotal - _prob) >> kNumMoveBits;
            }
            else
            {
                encoder.Low += newBound;
                encoder.Range -= newBound;
                _prob -= _prob >> kNumMoveBits;
            }
            if (encoder.Range < Encoder.kTopValue)
            {
                encoder.Range <<= 8;
                encoder.ShiftLow();
            }
        }

        public readonly uint GetPrice(uint symbol)
        {
            return ProbPrices[unchecked((((_prob - symbol) ^ (uint)(-(int)symbol)) & (kBitModelTotal - 1u)) >> kNumMoveReducingBits)];
        }

        public readonly uint GetPrice0() => ProbPrices[_prob >> kNumMoveReducingBits];

        public readonly uint GetPrice1() => ProbPrices[(kBitModelTotal - _prob) >> kNumMoveReducingBits];
    }

    internal struct BitTreeEncoder
    {
        private readonly BitEncoder[] _models;
        private readonly int _numBitLevels;

        public BitTreeEncoder(int numBitLevels)
        {
            _numBitLevels = numBitLevels;
            _models = new BitEncoder[1 << numBitLevels];
        }

        public void Init()
        {
            for (uint i = 1; i < (1u << _numBitLevels); i++)
            {
                _models[i].Init();
            }
        }

        public void Encode(Encoder rangeEncoder, uint symbol)
        {
            uint m = 1;
            for (int bitIndex = _numBitLevels; bitIndex > 0;)
            {
                bitIndex--;
                uint bit = (symbol >> bitIndex) & 1u;
                _models[m].Encode(rangeEncoder, bit);
                m = (m << 1) | bit;
            }
        }

        public void ReverseEncode(Encoder rangeEncoder, uint symbol)
        {
            uint m = 1;
            for (int i = 0; i < _numBitLevels; i++)
            {
                uint bit = symbol & 1u;
                _models[m].Encode(rangeEncoder, bit);
                m = (m << 1) | bit;
                symbol >>= 1;
            }
        }

        public readonly uint GetPrice(uint symbol)
        {
            uint price = 0;
            uint m = 1;
            for (int bitIndex = _numBitLevels; bitIndex > 0;)
            {
                bitIndex--;
                uint bit = (symbol >> bitIndex) & 1u;
                price += _models[m].GetPrice(bit);
                m = (m << 1) | bit;
            }
            return price;
        }

        public readonly uint ReverseGetPrice(uint symbol)
        {
            uint price = 0;
            uint m = 1;
            for (int i = _numBitLevels; i > 0; i--)
            {
                uint bit = symbol & 1u;
                symbol >>= 1;
                price += _models[m].GetPrice(bit);
                m = (m << 1) | bit;
            }
            return price;
        }

        public static uint ReverseGetPrice(BitEncoder[] models, uint startIndex, int numBitLevels, uint symbol)
        {
            uint price = 0;
            uint m = 1;
            for (int i = numBitLevels; i > 0; i--)
            {
                uint bit = symbol & 1u;
                symbol >>= 1;
                price += models[startIndex + m].GetPrice(bit);
                m = (m << 1) | bit;
            }
            return price;
        }

        public static void ReverseEncode(BitEncoder[] models, uint startIndex, Encoder rangeEncoder, int numBitLevels, uint symbol)
        {
            uint m = 1;
            for (int i = 0; i < numBitLevels; i++)
            {
                uint bit = symbol & 1u;
                models[startIndex + m].Encode(rangeEncoder, bit);
                m = (m << 1) | bit;
                symbol >>= 1;
            }
        }
    }
}
