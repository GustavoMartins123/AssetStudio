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
    public int m_AdaptiveMode;
    public float m_AdaptiveThreshold;
    public bool m_SpriteTileMode;
    public bool m_WasSpriteAssigned;
    public int m_SpriteSortPoint;

    public SpriteRenderer(ObjectReader reader) : base(reader)
    {
        m_Sprite = new PPtr<Sprite>(reader);
        m_Color = reader.ReadColor4();
        m_FlipX = reader.ReadBoolean();
        m_FlipY = reader.ReadBoolean();
        reader.AlignStream();

        if (version[0] >= 5)
        {
            m_DrawMode = reader.ReadInt32();
            m_Size = reader.ReadVector2();
            m_AdaptiveMode = reader.ReadInt32();
            m_AdaptiveThreshold = reader.ReadSingle();
            m_SpriteTileMode = reader.ReadBoolean();
            m_WasSpriteAssigned = reader.ReadBoolean();
            reader.AlignStream();
            m_MaskInteraction = reader.ReadInt32();
            m_SpriteSortPoint = reader.ReadInt32();
        }
    }
}
