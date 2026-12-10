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

            if (!file.ObjectInfoDic.TryGetValue(id, out var info) || info.classID != (int)ClassIDType.MonoScript)
                return string.Empty;
            using var reader = file.reader.Clone();
            return new MonoScript(new ObjectReader(reader, file, info)).m_ClassName;
        }
    }
}
