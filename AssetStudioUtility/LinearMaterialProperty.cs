using System;

namespace AssetStudio;

// Preserve the transfer rule when a preview reader outlives its serialized shader.
internal readonly record struct LinearMaterialProperty(string Name, bool Scalar)
{
    internal static LinearMaterialProperty? Classify(SerializedProperty property, bool legacyHdr)
    {
        if (property.m_Type is not (SerializedPropertyType.Color or SerializedPropertyType.Float or SerializedPropertyType.Range))
            return null;

        bool gamma = HasFlag(property, SerializedPropertyFlag.Gamma, "Gamma");
        if (property.m_Type != SerializedPropertyType.Color)
            return gamma ? new(property.m_Name, Scalar: true) : null;

        if (gamma || (!legacyHdr && HasFlag(property, SerializedPropertyFlag.HDR, "HDR")))
            return null;
        return new(property.m_Name, Scalar: false);
    }

    private static bool HasFlag(SerializedProperty property, SerializedPropertyFlag flag, string attribute)
    {
        if ((property.m_Flags & (uint)flag) != 0)
            return true;
        foreach (string value in property.m_Attributes ?? [])
            if (string.Equals(value, attribute, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
