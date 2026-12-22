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
        private int[]? mappedVersion;

        public int[] version => mappedVersion ?? assetsFile.version;
        public BuildType? buildType => assetsFile.buildType;
        public EngineVariant EngineVariant => assetsFile.EngineVariant;
        public bool IsTuanjie => assetsFile.IsTuanjie;
        public bool IsUnity7 => version is [>= 7000, ..];
        public bool HasSharedTypeTrees => m_Version is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;
        public long RemainingBytes => byteStart < 0 || Position < byteStart ? 0L : Math.Max(0L, (long)byteSize - (Position - byteStart));

        public bool TryGetTuanjieVersion(out TuanjieVersionInfo? info)
        {
            if (!assetsFile.IsTuanjie)
            {
                info = null;
                return false;
            }
            return TuanjieDetector.TryParseTuanjieVersion(assetsFile.unityVersion, out info);
        }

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
            if (assetsFile.IsTuanjie && assetsFile.version is [1, ..])
            {
                mappedVersion = TuanjieDetector.MapToUnityBaseVersion(assetsFile.unityVersion, assetsFile.version);
            }
        }

        /// <summary>
        /// Creates a lightweight metadata-only clone backed by <see cref="Stream.Null"/> so materialized
        /// <see cref="Object"/> instances never retain temporary cloned <see cref="FileStream"/> buffers
        /// (4 KiB <c>BufferedFileStreamStrategy</c> + handles) after deserialization finishes.
        /// </summary>
        internal ObjectReader(ObjectReader metadataSource) : base(Stream.Null, metadataSource.Endian, leaveOpen: true)
        {
            assetsFile = metadataSource.assetsFile;
            m_PathID = metadataSource.m_PathID;
            byteStart = metadataSource.byteStart;
            byteSize = metadataSource.byteSize;
            type = metadataSource.type;
            serializedType = metadataSource.serializedType;
            platform = metadataSource.platform;
            m_Version = metadataSource.m_Version;
            mappedVersion = metadataSource.mappedVersion;
        }

        internal void Reset(EndianBinaryReader reader, SerializedFile assetsFile, ObjectInfo objectInfo)
        {
            if (!ReferenceEquals(BaseStream, reader.BaseStream))
            {
                throw new ArgumentException("ObjectReader.Reset requires a reader backed by the same BaseStream.", nameof(reader));
            }
            bool sameFile = ReferenceEquals(this.assetsFile, assetsFile);
            this.assetsFile = assetsFile;
            Endian = reader.Endian;
            m_PathID = objectInfo.m_PathID;
            byteStart = objectInfo.byteStart;
            byteSize = objectInfo.byteSize;
            type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
            serializedType = objectInfo.serializedType;
            platform = assetsFile.m_TargetPlatform;
            m_Version = assetsFile.header.m_Version;
            if (!sameFile)
            {
                mappedVersion = assetsFile.IsTuanjie && assetsFile.version is [1, ..]
                    ? TuanjieDetector.MapToUnityBaseVersion(assetsFile.unityVersion, assetsFile.version)
                    : null;
            }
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
            if (byteStart < 0 || Position < byteStart)
            {
                throw new EndOfStreamException($"Object {m_PathID} read position {Position} precedes object byteStart {byteStart}.");
            }
            long remaining = (long)byteSize - (Position - byteStart);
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
