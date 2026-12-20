using System;
using System.IO;

namespace AssetStudio
{
    // The Unity 7 muscle clip is a relocatable blob. Offsets are relative to the
    // address of the offset field, and SIMD vectors occupy 16 bytes.
    internal sealed class MuscleClipBlobReader : EndianBinaryReader
    {
        private MuscleClipBlobReader(byte[] data, EndianType endian) : base(new ReadOnlyMemoryStream(data), endian) { }

        public static ClipMuscleConstant? Read(ObjectReader source, uint expectedSize)
        {
            int size = source.ReadInt32();
            if (size == 0 && expectedSize == 0) return null;
            if (size != 32L + expectedSize || size > source.byteSize - (source.Position - source.byteStart))
                throw new InvalidDataException("Invalid Unity 7 muscle clip blob size.");
            source.ReadInt64();
            if (source.ReadUInt32() != expectedSize)
                throw new InvalidDataException("Muscle clip payload length disagrees with its blob header.");
            source.ReadBytes(20);
            using var blob = new MuscleClipBlobReader(source.ReadBytes(checked((int)expectedSize)), source.Endian);
            source.AlignStream();
            return new ClipMuscleConstant(blob);
        }

        public T ReadRelative<T>(Func<T> read, int minimumSize)
        {
            long field = Position;
            long offset = ReadInt64();
            if (offset == 0 || offset < -field || offset > BaseStream.Length - minimumSize - field)
                throw new InvalidDataException("Muscle clip offset outside its payload.");
            Position = field + offset;
            var value = read();
            Position = field + sizeof(long);
            return value;
        }

        public T[] ReadRelativeArray<T>(int elementSize, Func<int, T[]> read)
        {
            int count = ReadInt32();
            this.AlignStream(8);
            if (count < 0 || (long)count * elementSize > BaseStream.Length)
                throw new InvalidDataException("Invalid muscle clip array length.");
            if (count == 0)
            {
                ReadInt64();
                return Array.Empty<T>();
            }
            return ReadRelative(() => read(count), checked(count * elementSize));
        }
    }
}
