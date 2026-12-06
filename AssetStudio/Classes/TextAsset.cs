using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text;

namespace AssetStudio
{
    public sealed class TextAsset : NamedObject
    {
        public byte[] m_Script;
        public string m_PathName = string.Empty;

        public TextAsset(ObjectReader reader) : base(reader)
        {
            m_Script = reader.ReadUInt8Array();
            reader.AlignStream();
            if (version.Length > 0 && version[0] < 2017) // Unity 3.x-5.6 serialized m_PathName (removed in Unity 2017.1)
            {
                long objectEnd = Math.Min(reader.byteStart + reader.byteSize, reader.BaseStream.Length);
                if (reader.Position + 4 <= objectEnd)
                {
                    m_PathName = reader.ReadAlignedString();
                }
            }
        }
    }
}
