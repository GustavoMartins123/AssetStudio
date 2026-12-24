// Common/CRC.cs
using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SevenZip
{
	public class CRC
	{
		public static readonly uint[] Table;

		private static class SliceTableHolder
		{
			internal static readonly uint[] SliceTables = BuildSliceTables();

			private static uint[] BuildSliceTables()
			{
				uint[] sliceTables = new uint[8 * 256];
				Array.Copy(Table, 0, sliceTables, 0, 256);

				for (int t = 1; t < 8; t++)
				{
					int prevOffset = (t - 1) * 256;
					int curOffset = t * 256;
					for (int i = 0; i < 256; i++)
					{
						uint prev = sliceTables[prevOffset + i];
						sliceTables[curOffset + i] = (prev >> 8) ^ Table[prev & 0xFF];
					}
				}

				return sliceTables;
			}
		}

		static CRC()
		{
			Table = new uint[256];
			const uint kPoly = 0xEDB88320;
			for (uint i = 0; i < 256; i++)
			{
				uint r = i;
				for (int j = 0; j < 8; j++)
					if ((r & 1) != 0)
						r = (r >> 1) ^ kPoly;
					else
						r >>= 1;
				Table[i] = r;
			}
		}

		uint _value = 0xFFFFFFFF;

		public void Init() { _value = 0xFFFFFFFF; }

		public void UpdateByte(byte b)
		{
			_value = Table[(((byte)(_value)) ^ b)] ^ (_value >> 8);
		}

		public void Update(byte[] data, uint offset, uint size)
		{
			if (size == 0)
			{
				return;
			}
			_value = UpdateCore(_value, data.AsSpan(checked((int)offset), checked((int)size)));
		}

		public void Update(ReadOnlySpan<byte> data)
		{
			if (data.IsEmpty)
			{
				return;
			}
			_value = UpdateCore(_value, data);
		}

		public uint GetDigest() { return _value ^ 0xFFFFFFFF; }

		public static uint CalculateDigest(ReadOnlySpan<byte> data)
		{
			return UpdateCore(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
		}

		static uint CalculateDigest(byte[] data, uint offset, uint size)
		{
			return CalculateDigest(data.AsSpan(checked((int)offset), checked((int)size)));
		}

		static bool VerifyDigest(uint digest, byte[] data, uint offset, uint size)
		{
			return (CalculateDigest(data, offset, size) == digest);
		}

		private static uint UpdateCore(uint crc, ReadOnlySpan<byte> data)
		{
			ref byte src = ref MemoryMarshal.GetReference(data);
			nuint offset = 0;
			nuint length = (nuint)data.Length;
			ref uint tables = ref MemoryMarshal.GetArrayDataReference(SliceTableHolder.SliceTables);

			while (length - offset >= 8)
			{
				uint lo = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, offset));
				uint hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, offset + 4));
				if (!BitConverter.IsLittleEndian)
				{
					lo = BinaryPrimitives.ReverseEndianness(lo);
					hi = BinaryPrimitives.ReverseEndianness(hi);
				}

				uint one = crc ^ lo;
				crc =
					Unsafe.Add(ref tables, (7 * 256) + (byte)one) ^
					Unsafe.Add(ref tables, (6 * 256) + (byte)(one >> 8)) ^
					Unsafe.Add(ref tables, (5 * 256) + (byte)(one >> 16)) ^
					Unsafe.Add(ref tables, (4 * 256) + (one >> 24)) ^
					Unsafe.Add(ref tables, (3 * 256) + (byte)hi) ^
					Unsafe.Add(ref tables, (2 * 256) + (byte)(hi >> 8)) ^
					Unsafe.Add(ref tables, (1 * 256) + (byte)(hi >> 16)) ^
					Unsafe.Add(ref tables, hi >> 24);
				offset += 8;
			}

			while (offset < length)
			{
				crc = Unsafe.Add(ref tables, (byte)(crc ^ Unsafe.Add(ref src, offset))) ^ (crc >> 8);
				offset++;
			}

			return crc;
		}
	}
}
