using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace SevenZip.Compression.RangeCoder
{
	class Decoder
	{
		private const int StreamBufferSize = 16 * 1024;

		public const uint kTopValue = (1 << 24);
		public uint Range;
		public uint Code;
		public System.IO.Stream? Stream;

		private byte[]? _buffer;
		private int _bufPos;
		private int _bufEnd;
		private bool _bufferRented;
		private long _remainingStreamBytes = -1;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal byte ReadByteChecked()
		{
			if (_bufPos < _bufEnd)
			{
				return _buffer![_bufPos++];
			}
			return FillBufferAndReadByte();
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private byte FillBufferAndReadByte()
		{
			var stream = Stream;
			if (stream == null)
			{
				throw new System.IO.EndOfStreamException("Unexpected end of LZMA range-coded stream.");
			}

			if (_remainingStreamBytes == 0)
			{
				throw new System.IO.EndOfStreamException("Unexpected end of LZMA range-coded stream.");
			}

			var buffer = _buffer!;
			int toRead = buffer.Length;
			if (_remainingStreamBytes > 0 && _remainingStreamBytes < toRead)
			{
				toRead = (int)_remainingStreamBytes;
			}

			int read = stream.Read(buffer, 0, toRead);
			if (read <= 0)
			{
				throw new System.IO.EndOfStreamException("Unexpected end of LZMA range-coded stream.");
			}

			if (_remainingStreamBytes > 0)
			{
				_remainingStreamBytes -= read;
			}

			_bufPos = 1;
			_bufEnd = read;
			return buffer[0];
		}

		public void Init(byte[] buffer, int offset, int count)
		{
			ArgumentNullException.ThrowIfNull(buffer);
			if ((uint)offset > (uint)buffer.Length || (uint)count > (uint)(buffer.Length - offset))
			{
				throw new ArgumentOutOfRangeException(nameof(count));
			}

			ReleaseStream();
			_buffer = buffer;
			_bufPos = offset;
			_bufEnd = offset + count;
			_bufferRented = false;
			_remainingStreamBytes = 0;

			try
			{
				Code = 0;
				Range = 0xFFFFFFFF;
				for (int i = 0; i < 5; i++)
					Code = (Code << 8) | ReadByteChecked();
			}
			catch
			{
				ReleaseStream();
				throw;
			}
		}

		public void Init(System.IO.Stream stream, long maxBytes = -1)
		{
			ArgumentNullException.ThrowIfNull(stream);
			if (maxBytes < -1)
			{
				throw new ArgumentOutOfRangeException(nameof(maxBytes));
			}

			ReleaseStream();
			Stream = stream;
			_buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
			_bufferRented = true;
			_bufPos = 0;
			_bufEnd = 0;
			_remainingStreamBytes = maxBytes;

			try
			{
				Code = 0;
				Range = 0xFFFFFFFF;
				for (int i = 0; i < 5; i++)
					Code = (Code << 8) | ReadByteChecked();
			}
			catch
			{
				ReleaseStream();
				throw;
			}
		}

		public void ReleaseStream()
		{
			if (_bufferRented && _buffer != null)
			{
				ArrayPool<byte>.Shared.Return(_buffer);
			}
			_buffer = null;
			_bufPos = 0;
			_bufEnd = 0;
			_bufferRented = false;
			_remainingStreamBytes = -1;
			Stream = null;
		}

		public void CloseStream()
		{
			Stream?.Close();
		}

		public void Normalize()
		{
			while (Range < kTopValue)
			{
				Code = (Code << 8) | ReadByteChecked();
				Range <<= 8;
			}
		}

		public void Normalize2()
		{
			if (Range < kTopValue)
			{
				Code = (Code << 8) | ReadByteChecked();
				Range <<= 8;
			}
		}

		public uint GetThreshold(uint total)
		{
			return Code / (Range /= total);
		}

		public void Decode(uint start, uint size, uint total)
		{
			Code -= start * Range;
			Range *= size;
			Normalize();
		}

		public uint DecodeDirectBits(int numTotalBits)
		{
			uint range = Range;
			uint code = Code;
			uint result = 0;
			for (int i = numTotalBits; i > 0; i--)
			{
				range >>= 1;
				/*
				result <<= 1;
				if (code >= range)
				{
					code -= range;
					result |= 1;
				}
				*/
				uint t = (code - range) >> 31;
				code -= range & (t - 1);
				result = (result << 1) | (1 - t);

				if (range < kTopValue)
				{
					code = (code << 8) | ReadByteChecked();
					range <<= 8;
				}
			}
			Range = range;
			Code = code;
			return result;
		}

		public uint DecodeBit(uint size0, int numTotalBits)
		{
			uint newBound = (Range >> numTotalBits) * size0;
			uint symbol;
			if (Code < newBound)
			{
				symbol = 0;
				Range = newBound;
			}
			else
			{
				symbol = 1;
				Code -= newBound;
				Range -= newBound;
			}
			Normalize();
			return symbol;
		}

		// ulong GetProcessedSize() {return Stream.GetProcessedSize(); }
	}
}
