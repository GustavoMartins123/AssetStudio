using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class MonoBehaviour : Behaviour
    {
        public PPtr<MonoScript> m_Script;
        public string m_Name;

        public MonoBehaviour(ObjectReader reader) : base(reader)
        {
            m_Script = new PPtr<MonoScript>(reader);
            m_Name = reader.ReadAlignedString();
        }

        public string GetDisplayName()
        {
            if (!string.IsNullOrEmpty(m_Name))
                return m_Name;
            if (m_Script == null || m_Script.IsNull || !m_Script.TryGetAssetsFile(out var file))
                return string.Empty;

            var id = m_Script.m_PathID;
            if (file.TryGetObject(id, out var asset))
                return asset is MonoScript script ? script.m_ClassName : string.Empty;

            if (!file.TryGetObjectMetadata(id, out long byteStart, out uint byteSize, out int classId, out int typeId)
                || classId != (int)ClassIDType.MonoScript)
                return string.Empty;
            var resolvedType = file.ResolveSerializedTypeForObject(typeId, classId, id);
            var info = new ObjectInfo
            {
                m_PathID = id,
                byteStart = byteStart,
                byteSize = byteSize,
                classID = classId,
                typeID = typeId,
                serializedType = resolvedType
            };
            if (file.reader == null)
                return string.Empty;
            using var reader = file.reader.Clone();
            var objectReader = new ObjectReader(reader, file, info);
            return ReadMonoScriptClassName(objectReader);
        }

        private static string ReadMonoScriptClassName(ObjectReader reader)
        {
            reader.Reset();
            if (reader.platform == BuildTarget.NoTarget)
            {
                reader.ReadUInt32();
                SkipPPtr(reader);
                SkipPPtr(reader);
            }
            SkipAlignedString(reader); // m_Name
            var version = reader.version;
            if (version[0] > 3 || (version[0] == 3 && version[1] >= 4))
            {
                SkipBytes(reader, 4); // m_ExecutionOrder
            }
            SkipBytes(reader, version[0] < 5 ? 4 : 16); // m_PropertiesHash
            if (version[0] < 3)
            {
                SkipAlignedString(reader); // m_PathName
            }
            return reader.ReadAlignedString(); // m_ClassName
        }

        private static void SkipPPtr(ObjectReader reader)
        {
            SkipBytes(reader, reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12);
        }

        private static void SkipBytes(ObjectReader reader, long byteCount)
        {
            if (byteCount < 0
                || byteCount > reader.RemainingBytes
                || (reader.BaseStream.CanSeek && byteCount > reader.BaseStream.Length - reader.Position))
            {
                throw new System.IO.EndOfStreamException($"Cannot skip {byteCount} bytes; only {reader.RemainingBytes} remain.");
            }
            reader.Position += byteCount;
        }

        private static void SkipAlignedString(ObjectReader reader)
        {
            int length = reader.ReadInt32();
            SkipBytes(reader, length);
            reader.AlignStream();
        }
    }
}
