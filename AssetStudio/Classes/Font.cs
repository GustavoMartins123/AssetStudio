using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public readonly record struct FontCharacterRect(
        int Index,
        float UvX,
        float UvY,
        float UvWidth,
        float UvHeight,
        float VertX,
        float VertY,
        float VertWidth,
        float VertHeight,
        float Advance,
        bool Flipped);

    public readonly record struct FontKerningValue(ushort First, ushort Second, float Value);

    public sealed class Font : NamedObject
    {
        public float m_LineSpacing;
        public PPtr<Material>? m_DefaultMaterial;
        public float m_FontSize;
        public PPtr<Texture>? m_Texture;
        public int m_AsciiStartOffset;
        public float m_Tracking;
        public int m_CharacterSpacing;
        public int m_CharacterPadding;
        public int m_ConvertCase;
        public int m_CharacterRectCount;
        public FontCharacterRect[]? m_CharacterRects;
        public FontKerningValue[]? m_KerningValues;
        public KeyValuePair<int, float>[]? m_PerCharacterKerning;
        public float m_PixelScale;
        public byte[]? m_FontData;
        public float m_Ascent;
        public float m_Descent;
        public string[]? m_FontNames;

        public Font(ObjectReader reader) : base(reader)
        {
            var objectEnd = reader.byteStart + reader.byteSize;
            if ((version[0] == 5 && version[1] >= 5) || version[0] > 5)
            {
                m_LineSpacing = reader.ReadSingle();
                m_DefaultMaterial = new PPtr<Material>(reader);
                m_FontSize = reader.ReadSingle();
                m_Texture = new PPtr<Texture>(reader);
                m_AsciiStartOffset = reader.ReadInt32();
                m_Tracking = reader.ReadSingle();
                m_CharacterSpacing = reader.ReadInt32();
                m_CharacterPadding = reader.ReadInt32();
                m_ConvertCase = reader.ReadInt32();
                int m_CharacterRects_size = reader.ReadInt32();
                m_CharacterRects = ReadCharacterRects(reader, m_CharacterRects_size, hasFlipped: true);
                m_CharacterRectCount = m_CharacterRects.Length;
                int m_KerningValues_size = reader.ReadInt32();
                m_KerningValues = ReadKerningValues(reader, m_KerningValues_size);
                m_PixelScale = reader.ReadSingle();
                int m_FontData_size = reader.ReadInt32();
                if (m_FontData_size < 0)
                {
                    throw new InvalidDataException($"Invalid Font data length {m_FontData_size}.");
                }
                if (m_FontData_size > 0)
                {
                    reader.CheckArrayLength(m_FontData_size, 1);
                    m_FontData = reader.ReadBytes(m_FontData_size);
                }

                TryReadTrailingFontNames(reader, objectEnd, hasDescent: true);
            }
            else
            {
                m_AsciiStartOffset = reader.ReadInt32();

                if (version[0] <= 3)
                {
                    _ = reader.ReadInt32();
                    _ = reader.ReadInt32();
                }

                _ = reader.ReadSingle();
                m_LineSpacing = reader.ReadSingle();

                if (version[0] <= 3)
                {
                    int m_PerCharacterKerning_size = reader.ReadInt32();
                    if (m_PerCharacterKerning_size < 0)
                    {
                        throw new InvalidDataException($"Invalid Font per-character kerning count {m_PerCharacterKerning_size}.");
                    }
                    if (m_PerCharacterKerning_size > 0)
                    {
                        reader.CheckArrayLength(m_PerCharacterKerning_size, 8);
                        var perChar = new KeyValuePair<int, float>[m_PerCharacterKerning_size];
                        for (int i = 0; i < m_PerCharacterKerning_size; i++)
                        {
                            int first = reader.ReadInt32();
                            float second = reader.ReadSingle();
                            perChar[i] = new KeyValuePair<int, float>(first, second);
                        }
                        m_PerCharacterKerning = perChar;
                    }
                }
                else
                {
                    m_CharacterSpacing = reader.ReadInt32();
                    m_CharacterPadding = reader.ReadInt32();
                }

                m_ConvertCase = reader.ReadInt32();
                m_DefaultMaterial = new PPtr<Material>(reader);

                int m_CharacterRects_size = reader.ReadInt32();
                m_CharacterRects = ReadCharacterRects(reader, m_CharacterRects_size, hasFlipped: version[0] >= 4);
                m_CharacterRectCount = m_CharacterRects.Length;

                m_Texture = new PPtr<Texture>(reader);

                int m_KerningValues_size = reader.ReadInt32();
                m_KerningValues = ReadKerningValues(reader, m_KerningValues_size);

                if (version[0] <= 3)
                {
                    _ = reader.ReadBoolean();
                    reader.AlignStream();
                }
                else
                {
                    m_PixelScale = reader.ReadSingle();
                }

                int m_FontData_size = reader.ReadInt32();
                if (m_FontData_size < 0)
                {
                    throw new InvalidDataException($"Invalid Font data length {m_FontData_size}.");
                }
                if (m_FontData_size > 0)
                {
                    reader.CheckArrayLength(m_FontData_size, 1);
                    m_FontData = reader.ReadBytes(m_FontData_size);
                }

                if (version[0] >= 4)
                {
                    var hasDescent = version[0] > 5 || (version[0] == 5 && version[1] >= 4);
                    TryReadTrailingFontNames(reader, objectEnd, hasDescent);
                }
            }
        }

        private static FontCharacterRect[] ReadCharacterRects(ObjectReader reader, int count, bool hasFlipped)
        {
            if (count < 0)
            {
                throw new InvalidDataException($"Invalid Font character rect count {count}.");
            }
            if (count == 0)
            {
                return Array.Empty<FontCharacterRect>();
            }

            int elementSize = hasFlipped ? 44 : 40;
            reader.CheckArrayLength(count, elementSize);
            var rects = new FontCharacterRect[count];
            for (int i = 0; i < count; i++)
            {
                int index = reader.ReadInt32();
                float uvX = reader.ReadSingle();
                float uvY = reader.ReadSingle();
                float uvWidth = reader.ReadSingle();
                float uvHeight = reader.ReadSingle();
                float vertX = reader.ReadSingle();
                float vertY = reader.ReadSingle();
                float vertWidth = reader.ReadSingle();
                float vertHeight = reader.ReadSingle();
                float advance = reader.ReadSingle();
                bool flipped = false;
                if (hasFlipped)
                {
                    flipped = reader.ReadBoolean();
                    reader.AlignStream();
                }

                rects[i] = new FontCharacterRect(index, uvX, uvY, uvWidth, uvHeight, vertX, vertY, vertWidth, vertHeight, advance, flipped);
            }

            return rects;
        }

        private static FontKerningValue[] ReadKerningValues(ObjectReader reader, int count)
        {
            if (count < 0)
            {
                throw new InvalidDataException($"Invalid Font kerning count {count}.");
            }
            if (count == 0)
            {
                return Array.Empty<FontKerningValue>();
            }

            reader.CheckArrayLength(count, 8);
            var values = new FontKerningValue[count];
            for (int i = 0; i < count; i++)
            {
                ushort first = reader.ReadUInt16();
                ushort second = reader.ReadUInt16();
                float kerning = reader.ReadSingle();
                values[i] = new FontKerningValue(first, second, kerning);
            }

            return values;
        }

        private void TryReadTrailingFontNames(ObjectReader reader, long objectEnd, bool hasDescent)
        {
            try
            {
                if (reader.Position >= objectEnd)
                {
                    return;
                }

                reader.AlignStream();
                var headerBytes = hasDescent ? 16 : 12;
                if (reader.Position + headerBytes > objectEnd)
                {
                    return;
                }

                var ascent = reader.ReadSingle();
                if (float.IsFinite(ascent))
                {
                    m_Ascent = ascent;
                }
                if (hasDescent)
                {
                    var descent = reader.ReadSingle();
                    if (float.IsFinite(descent))
                    {
                        m_Descent = descent;
                    }
                }
                _ = reader.ReadUInt32();
                var fontNamesCount = reader.ReadInt32();
                if (fontNamesCount <= 0 || (long)fontNamesCount * 4L > objectEnd - reader.Position)
                {
                    return;
                }

                var names = new List<string>(fontNamesCount);
                for (var i = 0; i < fontNamesCount; i++)
                {
                    if (reader.Position + 4 > objectEnd)
                    {
                        return;
                    }

                    var len = reader.ReadInt32();
                    if (len < 0 || len > objectEnd - reader.Position)
                    {
                        return;
                    }

                    var bytes = reader.ReadBytes(len);
                    reader.AlignStream();
                    var name = Encoding.UTF8.GetString(bytes).Trim();
                    if (!string.IsNullOrEmpty(name))
                    {
                        names.Add(name);
                    }
                }

                if (names.Count > 0)
                {
                    m_FontNames = names.ToArray();
                }
            }
            catch
            {
            }
        }
    }
}
