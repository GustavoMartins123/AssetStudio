using System.Collections.Specialized;
using System.Linq;

namespace AssetStudio
{
    public class Object
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public SerializedFile assetsFile;
        public ObjectReader reader;
        public long m_PathID;
        public int[] version;
        protected BuildType? buildType;
        public BuildTarget platform;
        public ClassIDType type;
        public SerializedType? serializedType;
        public uint byteSize;

        public Object(ObjectReader reader)
        {
            this.reader = reader;
            reader.Reset();
            assetsFile = reader.assetsFile;
            type = reader.type;
            m_PathID = reader.m_PathID;
            version = reader.version;
            buildType = reader.buildType;
            platform = reader.platform;
            serializedType = reader.serializedType;
            byteSize = reader.byteSize;

            if (platform == BuildTarget.NoTarget)
            {
                var m_ObjectHideFlags = reader.ReadUInt32();
            }
        }

        public virtual string? Dump() => Dump(serializedType?.m_Type);

        public string? Dump(TypeTree? m_Type)
        {
            if (m_Type != null)
            {
                return assetsFile.DumpObject(GetObjectInfo(), m_Type);
            }
            return null;
        }

        public OrderedDictionary? ToType()
        {
            if (serializedType?.m_Type != null)
            {
                return ReadWithFreshReader(localReader => TypeTreeHelper.ReadType(serializedType.m_Type, localReader));
            }
            return null;
        }

        public OrderedDictionary? ToType(TypeTree? m_Type)
        {
            if (m_Type != null)
            {
                return ReadWithFreshReader(localReader => TypeTreeHelper.ReadType(m_Type, localReader));
            }
            return null;
        }

        public TypeTreeObject? ToTypeTyped()
        {
            if (serializedType?.m_Type != null)
            {
                return ReadWithFreshReader(localReader => TypeTreeHelper.ReadTypeTyped(serializedType.m_Type, localReader));
            }
            return null;
        }

        public TypeTreeObject? ToTypeTyped(TypeTree? m_Type)
        {
            if (m_Type != null)
            {
                return ReadWithFreshReader(localReader => TypeTreeHelper.ReadTypeTyped(m_Type, localReader));
            }
            return null;
        }

        public byte[] GetRawData()
        {
            return ReadWithFreshReader(localReader =>
            {
                localReader.Reset();
                return localReader.ReadBytes((int)byteSize);
            });
        }

        /// <summary>
        /// Detaches <see cref="reader"/> from a short-lived cloned <see cref="FileReader"/> stream while
        /// preserving all object offset/size/type/endian metadata on <see cref="reader"/>. Prevents
        /// materialized objects from pinning disposed <see cref="System.IO.FileStream"/> and 4 KiB read buffers.
        /// </summary>
        public virtual void DetachTemporaryReader()
        {
            var current = reader;
            if (current != null && assetsFile?.reader != null && !ReferenceEquals(current.BaseStream, System.IO.Stream.Null))
            {
                reader = new ObjectReader(current);
            }
        }

        private ObjectInfo GetObjectInfo()
        {
            if (assetsFile.TryGetObjectMetadata(m_PathID, out long metaByteStart, out uint metaByteSize, out int metaClassId, out int metaTypeId))
            {
                var resolvedType = assetsFile.ResolveSerializedTypeForObject(metaTypeId, metaClassId, m_PathID);
                if (resolvedType != null
                    || assetsFile.header == null
                    || assetsFile.header.m_Version >= SerializedFileFormatVersion.HasScriptTypeIndex)
                {
                    return new ObjectInfo
                    {
                        byteStart = metaByteStart,
                        byteSize = metaByteSize,
                        classID = metaClassId,
                        typeID = metaTypeId,
                        m_PathID = m_PathID,
                        serializedType = resolvedType ?? serializedType
                    };
                }

                if (assetsFile.ObjectInfoDic != null && assetsFile.ObjectInfoDic.TryGetValue(m_PathID, out var legacyInfo) && legacyInfo != null)
                {
                    return legacyInfo;
                }
            }

            return new ObjectInfo
            {
                byteStart = reader.byteStart,
                byteSize = byteSize,
                classID = (int)type,
                m_PathID = m_PathID,
                serializedType = serializedType
            };
        }

        private T ReadWithFreshReader<T>(System.Func<ObjectReader, T> read)
        {
            var objectInfo = GetObjectInfo();
            using (var fileReader = assetsFile.reader.Clone())
            {
                var objectReader = new ObjectReader(fileReader, assetsFile, objectInfo);
                return read(objectReader);
            }
        }
    }
}
