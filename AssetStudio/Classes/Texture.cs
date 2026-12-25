using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public closed class Texture : NamedObject
    {
        public int m_ForcedFallbackFormat { get; set; }
        public bool m_DownscaleFallback { get; set; }

        protected Texture(ObjectReader reader) : base(reader)
        {
            if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) //2017.3 and up
            {
                if (version[0] < 2023 || (version[0] == 2023 && version[1] < 2)) //2023.1 and down
                {
                    m_ForcedFallbackFormat = reader.ReadInt32();
                    m_DownscaleFallback = reader.ReadBoolean();
                }
                if (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2)) //2020.2 and up
                {
                    var m_IsAlphaChannelOptional = reader.ReadBoolean();
                }
                reader.AlignStream();
            }
        }
    }
}
