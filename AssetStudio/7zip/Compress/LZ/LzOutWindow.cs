// LzOutWindow.cs

namespace SevenZip.Compression.LZ
{
	public class OutWindow : System.IDisposable
	{
		private const uint InitialBufferSize = 4 * 1024;

		private readonly System.Buffers.ArrayPool<byte> _bufferPool;
		byte[] _buffer = System.Array.Empty<byte>();
		uint _pos;
		uint _windowSize = 0;
		uint _streamPos;
		bool _wrapped;
		bool _solid;
		System.IO.Stream? _stream;

		public uint TrainSize = 0;

		public OutWindow(System.Buffers.ArrayPool<byte>? bufferPool = null)
		{
			_bufferPool = bufferPool ?? System.Buffers.ArrayPool<byte>.Shared;
		}

		public void Create(uint windowSize)
		{
			if (_windowSize != windowSize)
			{
				if ((uint)_buffer.Length > windowSize || windowSize == 0)
				{
					ReleaseBuffer();
				}
			}
			_windowSize = windowSize;
			_pos = 0;
			_streamPos = 0;
			_wrapped = false;
			_solid = false;
		}

		public void Init(System.IO.Stream stream, bool solid)
		{
			Flush();
			_stream = stream;
			_solid = solid;
			if (!solid)
			{
				_streamPos = 0;
				_pos = 0;
				_wrapped = false;
				TrainSize = 0;
			}
		}

		private void ReleaseBuffer()
		{
			var buf = _buffer;
			if (buf.Length > 0)
			{
				_buffer = System.Array.Empty<byte>();
				_bufferPool.Return(buf);
			}
		}

		private void EnsureCapacity(uint requiredLength)
		{
			if (requiredLength <= (uint)_buffer.Length)
			{
				return;
			}

			uint maxBuffer = (uint)System.Math.Min((ulong)_windowSize, (ulong)System.Array.MaxLength);
			if (requiredLength > maxBuffer)
			{
				throw new System.IO.InvalidDataException(
					$"LZMA dictionary window write position {requiredLength} exceeds maximum array buffer size {maxBuffer}.");
			}

			ulong newSize;
			if (_buffer.Length == 0)
			{
				ulong initial = requiredLength > InitialBufferSize ? requiredLength : InitialBufferSize;
				newSize = initial < maxBuffer ? initial : maxBuffer;
			}
			else
			{
				newSize = (ulong)_buffer.Length * 2UL;
				if (newSize < requiredLength)
				{
					newSize = requiredLength;
				}
				if (newSize > maxBuffer)
				{
					newSize = maxBuffer;
				}
			}

			var oldBuffer = _buffer;
			var grown = _bufferPool.Rent((int)newSize);
			if (oldBuffer.Length > 0)
			{
				int copyCount = _wrapped
					? (int)System.Math.Min((uint)oldBuffer.Length, _windowSize)
					: (int)System.Math.Min(_pos, (uint)oldBuffer.Length);
				if (copyCount > 0)
				{
					System.Buffer.BlockCopy(oldBuffer, 0, grown, 0, copyCount);
				}
				_bufferPool.Return(oldBuffer);
			}
			_buffer = grown;
		}

		public bool Train(System.IO.Stream stream)
		{
			_solid = true;
			long len = stream.Length;
			uint size = (len < _windowSize) ? (uint)len : _windowSize;
			TrainSize = size;
			stream.Position = len - size;
			_streamPos = _pos = 0;
			_wrapped = false;
			if (size > 0)
			{
				EnsureCapacity(size);
			}
			while (size > 0)
			{
				uint curSize = _windowSize - _pos;
				if (size < curSize)
					curSize = size;
				int numReadBytes = stream.Read(_buffer, (int)_pos, (int)curSize);
				if (numReadBytes == 0)
					return false;
				size -= (uint)numReadBytes;
				_pos += (uint)numReadBytes;
				_streamPos += (uint)numReadBytes;
				if (_pos == _windowSize)
				{
					_streamPos = _pos = 0;
					_wrapped = true;
				}
			}
			return true;
		}

		public void ReleaseStream()
		{
			try
			{
				Flush();
			}
			finally
			{
				_stream = null;
				if (!_solid)
				{
					ReleaseBuffer();
				}
			}
		}

		public void Dispose()
		{
			_solid = false;
			_stream = null;
			ReleaseBuffer();
			_pos = 0;
			_streamPos = 0;
			_wrapped = false;
			TrainSize = 0;
		}

		public void Flush()
		{
			uint size = _pos - _streamPos;
			if (size == 0)
				return;
			_stream?.Write(_buffer, (int)_streamPos, (int)size);
			if (_pos >= _windowSize)
			{
				_pos = 0;
				_wrapped = true;
			}
			_streamPos = _pos;
		}

		public void CopyBlock(uint distance, uint len)
		{
			if (len == 0)
				return;
			if (distance >= _windowSize)
				throw new SevenZip.DataErrorException();

			uint pos = distance < _pos
				? _pos - distance - 1
				: _windowSize - (distance - _pos) - 1;

			while (len > 0)
			{
				uint remainingBeforeWrap = _windowSize - _pos;
				uint chunk = len < remainingBeforeWrap ? len : remainingBeforeWrap;
				uint targetEnd = _pos + chunk;
				if (targetEnd > (uint)_buffer.Length)
				{
					EnsureCapacity(targetEnd);
				}

				for (uint i = 0; i < chunk; i++)
				{
					if (pos >= _windowSize)
						pos = 0;
					byte b = (_wrapped || pos < _pos) ? _buffer[pos] : (byte)0;
					pos++;
					_buffer[_pos++] = b;
				}

				len -= chunk;
				if (_pos >= _windowSize)
					Flush();
			}
		}

		public void PutByte(byte b)
		{
			if (_pos >= (uint)_buffer.Length)
			{
				EnsureCapacity(_pos + 1);
			}
			_buffer[_pos++] = b;
			if (_pos >= _windowSize)
				Flush();
		}

		public byte GetByte(uint distance)
		{
			if (distance < _pos)
			{
				return _buffer[_pos - distance - 1];
			}
			if (!_wrapped || distance >= _windowSize)
			{
				return 0;
			}
			return _buffer[_windowSize - (distance - _pos) - 1];
		}
	}
}
