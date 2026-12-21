using System;
using System.Globalization;
using System.IO;
using static AssetStudio.UnityYamlText;

namespace AssetStudio.AnimationExport;

internal enum UnityClipLayout
{
    Native = 6,
    Imported = 7
}

// The serialized versions share curve syntax but differ in precision, scalar wrappers and binding flags.
internal sealed class UnityAnimationYaml(TextWriter writer, UnityClipLayout layout)
{
    private readonly string floatFormat = layout == UnityClipLayout.Native ? "0.########" : "0.######";

    internal void Header(string name, bool legacy, bool compressed, bool highQuality)
    {
        writer.WriteLine("%YAML 1.1");
        writer.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        writer.WriteLine("--- !u!74 &7400000");
        writer.WriteLine("AnimationClip:");
        writer.WriteLine("  m_ObjectHideFlags: 0");
        writer.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        writer.WriteLine("  m_PrefabInstance: {fileID: 0}");
        writer.WriteLine("  m_PrefabAsset: {fileID: 0}");
        writer.Write("  m_Name: ");
        writer.WriteLine(YamlString(name));
        writer.WriteLine(layout == UnityClipLayout.Native ? "  serializedVersion: 6" : "  serializedVersion: 7");
        writer.WriteLine(legacy ? "  m_Legacy: 1" : "  m_Legacy: 0");
        writer.WriteLine(compressed ? "  m_Compressed: 1" : "  m_Compressed: 0");
        writer.WriteLine(highQuality ? "  m_UseHighQualityCurve: 1" : "  m_UseHighQualityCurve: 0");
    }

    private void Float(float value)
    {
        Span<char> buffer = stackalloc char[64];
        if (!value.TryFormat(buffer, out int written, floatFormat, CultureInfo.InvariantCulture))
            throw new InvalidDataException("Could not format a Unity animation value.");
        writer.Write(buffer[..written]);
    }

    internal void Number(string prefix, float value)
    {
        writer.Write(prefix);
        Float(value);
        writer.WriteLine();
    }

    internal void Flag(string prefix, bool value)
    {
        writer.Write(prefix);
        writer.WriteLine(value ? "1" : "0");
    }

    internal void BeginCurve(bool scalar = false)
    {
        if (scalar && layout == UnityClipLayout.Imported)
        {
            writer.WriteLine("  - serializedVersion: 2");
            writer.WriteLine("    curve:");
        }
        else
        {
            writer.WriteLine("  - curve:");
        }
        writer.WriteLine("      serializedVersion: 2");
        writer.WriteLine("      m_Curve:");
    }

    private void EndCurve()
    {
        writer.WriteLine("      m_PreInfinity: 2");
        writer.WriteLine("      m_PostInfinity: 2");
        writer.WriteLine("      m_RotationOrder: 4");
    }

    internal void EndTransform(string path)
    {
        EndCurve();
        writer.Write("    path: ");
        writer.WriteLine(YamlString(path));
    }

    internal void EndScalar(string path, string attribute, ClassIDType classId)
    {
        EndCurve();
        writer.Write("    attribute: ");
        writer.WriteLine(YamlString(attribute));
        writer.Write("    path: ");
        writer.WriteLine(YamlString(path));
        writer.Write("    classID: ");
        writer.WriteLine((int)classId);
        writer.WriteLine("    script: {fileID: 0}");
        if (layout == UnityClipLayout.Imported)
            writer.WriteLine("    flags: 0");
    }

    private void BeginKey(float time)
    {
        writer.WriteLine("      - serializedVersion: 3");
        Number("        time: ", time);
    }

    private void Tangents()
    {
        writer.WriteLine("        tangentMode: 0");
        writer.WriteLine("        weightedMode: 0");
    }

    internal void ScalarKey(float time, float value, float inSlope, float outSlope, bool stepped = false)
    {
        BeginKey(time);
        Number("        value: ", value);
        if (stepped)
        {
            writer.WriteLine("        inSlope: Infinity");
            writer.WriteLine("        outSlope: Infinity");
        }
        else
        {
            Number("        inSlope: ", float.IsFinite(inSlope) ? inSlope : 0f);
            Number("        outSlope: ", float.IsFinite(outSlope) ? outSlope : 0f);
        }
        Tangents();
        writer.WriteLine("        inWeight: 0.33333334");
        writer.WriteLine("        outWeight: 0.33333334");
    }

    private void Components(float x, float y, float z)
    {
        writer.Write("{x: ");
        Float(x);
        writer.Write(", y: ");
        Float(y);
        writer.Write(", z: ");
        Float(z);
    }

    internal void Vector(string prefix, Vector3 value)
    {
        writer.Write(prefix);
        Components(value.X, value.Y, value.Z);
        writer.WriteLine("}");
    }

    internal void VectorKey(float time, Vector3 value)
    {
        BeginKey(time);
        Vector("        value: ", value);
        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
        Tangents();
        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
    }

    internal void RotationKey(float time, Quaternion value)
    {
        BeginKey(time);
        writer.Write("        value: ");
        Components(value.X, value.Y, value.Z);
        writer.Write(", w: ");
        Float(value.W);
        writer.WriteLine("}");
        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0, w: 0}");
        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0, w: 0}");
        Tangents();
        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
    }

    internal void BeginBindings(bool hasBindings)
    {
        writer.WriteLine("  m_ClipBindingConstant:");
        writer.WriteLine(hasBindings ? "    genericBindings:" : "    genericBindings: []");
    }

    internal void Binding(uint path, uint attribute, int type, int customType, bool pointer = false)
    {
        writer.WriteLine("    - serializedVersion: 2");
        writer.Write("      path: ");
        writer.WriteLine(path);
        writer.Write("      attribute: ");
        writer.WriteLine(attribute);
        writer.WriteLine("      script: {fileID: 0}");
        writer.Write("      typeID: ");
        writer.WriteLine(type);
        writer.Write("      customType: ");
        writer.WriteLine(customType);
        Flag("      isPPtrCurve: ", pointer);
        if (layout == UnityClipLayout.Imported)
        {
            writer.WriteLine("      isIntCurve: 0");
            writer.WriteLine("      isSerializeReferenceCurve: 0");
        }
    }

    internal void Settings(ClipMuscleConstant? muscle, float stopTime, bool hasGenericRootTransform, bool hasMotionFloatCurves)
    {
        bool imported = layout == UnityClipLayout.Imported;
        writer.WriteLine("  m_AnimationClipSettings:");
        writer.WriteLine("    serializedVersion: 2");
        writer.WriteLine("    m_AdditiveReferencePoseClip: {fileID: 0}");
        writer.WriteLine("    m_AdditiveReferencePoseTime: 0");
        Number("    m_StartTime: ", muscle?.m_StartTime ?? 0f);
        Number("    m_StopTime: ", stopTime);
        Number("    m_OrientationOffsetY: ", muscle?.m_OrientationOffsetY ?? 0f);
        Number("    m_Level: ", muscle?.m_Level ?? 0f);
        Number("    m_CycleOffset: ", muscle?.m_CycleOffset ?? 0f);
        writer.WriteLine("    m_HasAdditiveReferencePose: 0");
        Flag("    m_LoopTime: ", imported || muscle?.m_LoopTime == true);
        Flag("    m_LoopBlend: ", muscle?.m_LoopBlend == true);
        Flag("    m_LoopBlendOrientation: ", muscle?.m_LoopBlendOrientation == true);
        Flag("    m_LoopBlendPositionY: ", muscle?.m_LoopBlendPositionY == true);
        Flag("    m_LoopBlendPositionXZ: ", muscle?.m_LoopBlendPositionXZ == true);
        Flag("    m_KeepOriginalOrientation: ", muscle?.m_KeepOriginalOrientation == true);
        Flag("    m_KeepOriginalPositionY: ", imported || muscle?.m_KeepOriginalPositionY == true);
        Flag("    m_KeepOriginalPositionXZ: ", muscle?.m_KeepOriginalPositionXZ == true);
        Flag("    m_HeightFromFeet: ", muscle?.m_HeightFromFeet == true);
        Flag("    m_Mirror: ", muscle?.m_Mirror == true);
        writer.WriteLine("  m_EditorCurves: []");
        writer.WriteLine("  m_EulerEditorCurves: []");
        Flag("  m_HasGenericRootTransform: ", hasGenericRootTransform);
        Flag("  m_HasMotionFloatCurves: ", hasMotionFloatCurves);
    }
}
