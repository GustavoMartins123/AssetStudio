using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public class ObjectReader : EndianBinaryReader
    {
        public SerializedFile assetsFile;
        public long m_PathID;
        public long byteStart;
        public uint byteSize;
        public ClassIDType type;
        public SerializedType? serializedType;
        public BuildTarget platform;
        public SerializedFileFormatVersion m_Version;

        public int[] version => assetsFile.version;
        public BuildType? buildType => assetsFile.buildType;
        public bool IsTuanjie => assetsFile.IsTuanjie;

        public ObjectReader(EndianBinaryReader reader, SerializedFile assetsFile, ObjectInfo objectInfo) : base(reader.BaseStream, reader.Endian)
        {
            this.assetsFile = assetsFile;
            m_PathID = objectInfo.m_PathID;
            byteStart = objectInfo.byteStart;
            byteSize = objectInfo.byteSize;
            type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
            serializedType = objectInfo.serializedType;
            platform = assetsFile.m_TargetPlatform;
            m_Version = assetsFile.header.m_Version;
        }

        public void Reset()
        {
            if (byteStart < 0 || (BaseStream.CanSeek && byteStart > BaseStream.Length))
            {
                throw new EndOfStreamException($"Object {m_PathID} byteStart {byteStart} is outside stream bounds.");
            }
            Position = byteStart;
        }

        public override byte[] ReadBytes(int count)
        {
            long remaining = byteSize - (Position - byteStart);
            if (count < 0 || count > remaining)
            {
                throw new EndOfStreamException($"Trying to allocate {count} bytes, but only {remaining} bytes remain in the object.");
            }
            if (BaseStream.CanSeek)
            {
                long streamRemaining = BaseStream.Length - Position;
                if (count > streamRemaining)
                {
                    throw new EndOfStreamException($"Trying to read {count} bytes, but only {Math.Max(0L, streamRemaining)} bytes remain in the stream.");
                }
            }
            var data = base.ReadBytes(count);
            if (data.Length != count)
            {
                throw new EndOfStreamException($"Unexpected end of stream: expected {count} bytes, read {data.Length} bytes.");
            }
            return data;
        }
    }
}
