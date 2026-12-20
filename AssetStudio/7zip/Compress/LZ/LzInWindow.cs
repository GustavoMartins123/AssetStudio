#nullable enable
using System;
using System.Buffers;
using System.IO;

namespace SevenZip.Compression.LZ
{
    internal interface IInWindowStream : IDisposable
    {
        void SetStream(Stream inStream);
        void Init();
        void ReleaseStream();
        byte GetIndexByte(int index);
        uint GetMatchLen(int index, uint distance, uint limit);
        uint GetNumAvailableBytes();
    }

    internal interface IMatchFinder : IInWindowStream
    {
        void Create(uint historySize, uint keepAddBufferBefore, uint matchMaxLen, uint keepAddBufferAfter);
        uint GetMatches(uint[] distances);
        void Skip(uint num);
    }

    internal class InWindow : IInWindowStream
    {
        protected byte[] _bufferBase = Array.Empty<byte>();
        private bool _rentedBuffer;
        private Stream? _stream;
        protected uint _posLimit;
        private bool _streamEndWasReached;
        private uint _pointerToLastSafePosition;

        protected uint _bufferOffset;
        protected uint _blockSize;
        protected uint _pos;
        private uint _keepSizeBefore;
        private uint _keepSizeAfter;
        protected uint _streamPos;

        public void MoveBlock()
        {
            unchecked
            {
                uint offset = _bufferOffset + _pos - _keepSizeBefore;
                if (offset > 0)
                {
                    offset--;
                }
                uint numBytes = _bufferOffset + _streamPos - offset;
                if (numBytes > 0)
                {
                    Buffer.BlockCopy(_bufferBase, (int)offset, _bufferBase, 0, (int)numBytes);
                }
                _bufferOffset -= offset;
            }
        }

        public virtual void ReadBlock()
        {
            if (_streamEndWasReached)
            {
                return;
            }

            unchecked
            {
                while (true)
                {
                    int size = (int)(0u - _bufferOffset + _blockSize - _streamPos);
                    if (size == 0)
                    {
                        return;
                    }
                    int numReadBytes = _stream!.Read(_bufferBase, (int)(_bufferOffset + _streamPos), size);
                    if (numReadBytes == 0)
                    {
                        _posLimit = _streamPos;
                        uint pointerToPosition = _bufferOffset + _posLimit;
                        if (pointerToPosition > _pointerToLastSafePosition)
                        {
                            _posLimit = _pointerToLastSafePosition - _bufferOffset;
                        }
                        _streamEndWasReached = true;
                        return;
                    }
                    _streamPos += (uint)numReadBytes;
                    if (_streamPos >= _pos + _keepSizeAfter)
                    {
                        _posLimit = _streamPos - _keepSizeAfter;
                    }
                }
            }
        }

        private void FreeBuffer()
        {
            if (_rentedBuffer && _bufferBase.Length > 0)
            {
                var buf = _bufferBase;
                _bufferBase = Array.Empty<byte>();
                _rentedBuffer = false;
                ArrayPool<byte>.Shared.Return(buf);
            }
            else
            {
                _bufferBase = Array.Empty<byte>();
            }
        }

        public void Create(uint keepSizeBefore, uint keepSizeAfter, uint keepSizeReserv)
        {
            _keepSizeBefore = keepSizeBefore;
            _keepSizeAfter = keepSizeAfter;
            uint blockSize = checked(keepSizeBefore + keepSizeAfter + keepSizeReserv);
            if (_bufferBase.Length < blockSize || _blockSize != blockSize)
            {
                FreeBuffer();
                _blockSize = blockSize;
                _bufferBase = ArrayPool<byte>.Shared.Rent(checked((int)_blockSize));
                _rentedBuffer = true;
            }
            _pointerToLastSafePosition = _blockSize - keepSizeAfter;
        }

        public void SetStream(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        public void ReleaseStream()
        {
            _stream = null;
        }

        public virtual void Init()
        {
            _bufferOffset = 0;
            _pos = 0;
            _streamPos = 0;
            _streamEndWasReached = false;
            ReadBlock();
        }

        public virtual void MovePos()
        {
            unchecked
            {
                _pos++;
                if (_pos > _posLimit)
                {
                    uint pointerToPosition = _bufferOffset + _pos;
                    if (pointerToPosition > _pointerToLastSafePosition)
                    {
                        MoveBlock();
                    }
                    ReadBlock();
                }
            }
        }

        public byte GetIndexByte(int index)
        {
            return _bufferBase[unchecked((int)(_bufferOffset + _pos + (uint)index))];
        }

        public uint GetMatchLen(int index, uint distance, uint limit)
        {
            unchecked
            {
                if (_streamEndWasReached)
                {
                    if (_pos + (uint)index + limit > _streamPos)
                    {
                        limit = _streamPos - (_pos + (uint)index);
                    }
                }
                distance++;
                uint pby = _bufferOffset + _pos + (uint)index;
                uint i = 0;
                while (i < limit && _bufferBase[pby + i] == _bufferBase[pby + i - distance])
                {
                    i++;
                }
                return i;
            }
        }

        public uint GetNumAvailableBytes()
        {
            return unchecked(_streamPos - _pos);
        }

        protected void ReduceOffsets(int subValue)
        {
            unchecked
            {
                uint sub = (uint)subValue;
                _bufferOffset += sub;
                _posLimit -= sub;
                _pos -= sub;
                _streamPos -= sub;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stream = null;
                FreeBuffer();
            }
        }
    }
}
