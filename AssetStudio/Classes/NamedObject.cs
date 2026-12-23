using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AssetStudio
{
    public class NamedObject : EditorExtension
    {
        public string m_Name;

        protected NamedObject(ObjectReader reader) : base(reader)
        {
            var category = reader.type switch
            {
                ClassIDType.Material => SessionStringCategory.MaterialName,
                ClassIDType.Shader or ClassIDType.ComputeShader or ClassIDType.RayTracingShader => SessionStringCategory.ShaderName,
                _ => SessionStringCategory.AssetName
            };
            m_Name = reader.ReadAlignedStringInterned(category);
        }
    }
}
