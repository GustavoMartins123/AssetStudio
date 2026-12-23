using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public sealed class GameObject : EditorExtension
    {
        public PPtr<Component>[] m_Components;
        public int m_Layer;
        public string m_Name;
        public ushort m_Tag;
        public bool m_IsActive;

        public Transform? m_Transform;
        public MeshRenderer? m_MeshRenderer;
        public MeshFilter? m_MeshFilter;
        public SkinnedMeshRenderer? m_SkinnedMeshRenderer;
        public SpriteRenderer? m_SpriteRenderer;
        public Animator? m_Animator;
        public Animation? m_Animation;

        public GameObject(ObjectReader reader) : base(reader)
        {
            int m_Component_size = reader.ReadInt32();
            reader.CheckArrayLength(m_Component_size);
            m_Components = new PPtr<Component>[m_Component_size];
            for (int i = 0; i < m_Component_size; i++)
            {
                if ((version[0] == 5 && version[1] < 5) || version[0] < 5) //5.5 down
                {
                    int first = reader.ReadInt32();
                }
                m_Components[i] = new PPtr<Component>(reader);
            }

            m_Layer = reader.ReadInt32();
            if (reader.IsTuanjie)
            {
                _ = reader.ReadBoolean(); // m_HasEditorInfo
                reader.AlignStream();
            }
            m_Name = reader.ReadAlignedStringInterned(SessionStringCategory.AssetName);
            m_Tag = reader.ReadUInt16();
            m_IsActive = reader.ReadBoolean();
        }
    }
}
