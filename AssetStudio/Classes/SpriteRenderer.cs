using System;

namespace AssetStudio;

/// <summary>
/// Unity's 2D renderer component.
/// </summary>
public sealed class SpriteRenderer : Renderer
{
    public PPtr<Sprite> m_Sprite;
    public Color m_Color = new(1f, 1f, 1f, 1f);
    public bool m_FlipX;
    public bool m_FlipY;
    public int m_DrawMode;
    public Vector2 m_Size;
    public float m_AdaptiveModeThreshold;
    public int m_SpriteTileMode;
    public bool m_WasSpriteAssigned;
    public int m_SpriteSortPoint;

    public SpriteRenderer(ObjectReader reader) : base(reader)
    {
        m_Sprite = new PPtr<Sprite>(reader);
        m_Color = reader.ReadColor4();

        if (version[0] > 5 || (version[0] == 5 && version[1] >= 3)) // 5.3 and up
        {
            m_FlipX = reader.ReadBoolean();
            m_FlipY = reader.ReadBoolean();
            reader.AlignStream();
        }

        if (version[0] > 5 || (version[0] == 5 && version[1] >= 6)) // 5.6 and up
        {
            m_DrawMode = reader.ReadInt32();
            m_Size = reader.ReadVector2();
            m_AdaptiveModeThreshold = reader.ReadSingle();
            m_SpriteTileMode = reader.ReadInt32();

            if (version[0] > 5 || (version[0] == 5 && (version[1] > 6 || (version[1] == 6 && version[2] >= 2)))) // 5.6.2 and up
            {
                m_WasSpriteAssigned = reader.ReadBoolean();
                reader.AlignStream();
            }
        }

        if (version[0] >= 2017 && (version[0] < 6000 || (version[0] == 6000 && version[1] < 3))) // 2017.1 .. 6000.2 (moved to Renderer in 6000.3+)
        {
            m_MaskInteraction = reader.ReadInt32();
        }

        if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 2)) // 2018.2 and up
        {
            m_SpriteSortPoint = reader.ReadInt32();
        }
    }
}
