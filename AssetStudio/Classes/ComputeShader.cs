#nullable enable
using System;
using System.IO;

namespace AssetStudio
{
    public sealed class ComputeShader : NamedObject
    {
        public long VariantsPayloadOffset { get; }
        public long VariantsPayloadLength { get; }
        public int SerializedVariantCount { get; }

        public ComputeShader(ObjectReader reader) : base(reader)
        {
            long objectEnd = reader.byteStart + reader.byteSize;
            VariantsPayloadOffset = reader.Position;
            VariantsPayloadLength = Math.Max(0L, objectEnd - VariantsPayloadOffset);

            if (VariantsPayloadLength >= sizeof(int))
            {
                int count = reader.ReadInt32();
                SerializedVariantCount = count >= 0 ? count : 0;
            }
            else
            {
                SerializedVariantCount = 0;
            }
        }

        public int[] GetEffectiveUnityVersion()
        {
            var current = version ?? Array.Empty<int>();
            if (assetsFile?.IsTuanjie == true && current is [1, ..])
            {
                return TuanjieDetector.MapToUnityBaseVersion(assetsFile.unityVersion, current);
            }
            return current;
        }

        public byte[] ReadVariantsPayload()
        {
            if (VariantsPayloadLength <= 0)
            {
                return Array.Empty<byte>();
            }

            if (assetsFile?.reader == null)
            {
                throw new InvalidOperationException("ComputeShader is not backed by an open SerializedFile reader.");
            }

            using var cloned = assetsFile.reader.Clone();
            cloned.Position = VariantsPayloadOffset;
            return cloned.ReadBytes(checked((int)VariantsPayloadLength));
        }

        public T ReadVariantsPayload<T>(Func<EndianBinaryReader, long, T> readAction)
        {
            ArgumentNullException.ThrowIfNull(readAction);

            if (assetsFile?.reader == null)
            {
                throw new InvalidOperationException("ComputeShader is not backed by an open SerializedFile reader.");
            }

            using var cloned = assetsFile.reader.Clone();
            cloned.Position = VariantsPayloadOffset;
            long payloadEnd = VariantsPayloadOffset + VariantsPayloadLength;
            return readAction(cloned, payloadEnd);
        }
    }
}
