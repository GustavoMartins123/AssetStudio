using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public class SerializedFileHeader
    {
        public uint m_MetadataSize;
        public long m_FileSize;
        public SerializedFileFormatVersion m_Version;
        public long m_DataOffset;
        public byte m_Endianess;
        public byte[] m_Reserved = Array.Empty<byte>();
        /// <summary>
        /// 8-byte reserved/unknown trailer at header offset 40..47 in format 22 (LargeFilesSupport) and newer.
        /// Expected to be 0 in all verified Unity (2020.1..7000.0a22) and Tuanjie 1.x serialized files.
        /// </summary>
        public long m_Unknown;

        public bool HasNonZeroReservedFields
        {
            get
            {
                if (m_Unknown != 0)
                {
                    return true;
                }

                if (m_Reserved != null)
                {
                    for (int i = 0; i < m_Reserved.Length; i++)
                    {
                        if (m_Reserved[i] != 0)
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }
    }
}
