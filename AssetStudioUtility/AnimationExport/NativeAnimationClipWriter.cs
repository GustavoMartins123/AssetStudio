using System;
using System.Collections.Generic;
using System.IO;
using static AssetStudio.UnityYamlText;

namespace AssetStudio.AnimationExport;

internal sealed class NativeAnimationClipWriter(TextWriter writer)
{
    private readonly UnityAnimationYaml yaml = new(writer, UnityClipLayout.Native);

    internal void Write(AnimationClip clip, Dictionary<uint, string> bonePaths, Dictionary<uint, string> morphChannels)
    {
        yaml.Header(clip.m_Name, clip.m_Legacy, clip.m_Compressed, clip.m_UseHighQualityCurve);
        var curves = UnityAnimationCurves.Convert(clip, bonePaths, morphChannels);
        WriteCurves(curves);
        WritePointers(clip.m_PPtrCurves);
        if (clip.assetsFile?.header?.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
            WriteDiscreteCurves(clip.m_DiscreteCurves);

        yaml.Number("  m_SampleRate: ", clip.m_SampleRate);
        writer.Write("  m_WrapMode: ");
        writer.WriteLine(clip.m_WrapMode);
        writer.WriteLine("  m_Bounds:");
        yaml.Vector("    m_Center: ", clip.m_Bounds?.m_Center ?? Vector3.Zero);
        yaml.Vector("    m_Extent: ", clip.m_Bounds?.m_Extent ?? Vector3.Zero);

        WriteBindings(clip, curves);
        yaml.Settings(clip.m_MuscleClip, clip.m_MuscleClip?.m_StopTime ?? 0f,
            curves.HasGenericRootTransform, curves.HasMotionFloatCurves);
        WriteEvents(clip.m_Events);
    }

    // Only the path and attribute metadata are needed for the later binding table.
    private void WriteCurves(UnityAnimationCurves curves)
    {
        writer.WriteLine(curves.Rotations.Count == 0 ? "  m_RotationCurves: []" : "  m_RotationCurves:");
        foreach (var curve in curves.Rotations)
        {
            yaml.BeginCurve();
            foreach (var key in curve.Keys)
                yaml.RotationKey(key.Time, key.Value);
            yaml.EndTransform(curve.Path);
            curve.Keys = [];
        }

        writer.WriteLine("  m_CompressedRotationCurves: []");
        WriteVectors("  m_EulerCurves:", curves.EulerAngles);
        WriteVectors("  m_PositionCurves:", curves.Positions);
        WriteVectors("  m_ScaleCurves:", curves.Scales);

        writer.WriteLine(curves.Floats.Count == 0 ? "  m_FloatCurves: []" : "  m_FloatCurves:");
        foreach (var curve in curves.Floats)
        {
            yaml.BeginCurve(scalar: true);
            foreach (var key in curve.Keys)
                yaml.ScalarKey(key.Time, key.Value, key.InSlope, key.OutSlope);
            yaml.EndScalar(curve.Path, curve.Attribute, curve.ClassId);
            curve.Keys = [];
        }
    }

    private void WriteVectors(string section, List<ClipCurve<Vector3>> curves)
    {
        writer.Write(section);
        writer.WriteLine(curves.Count == 0 ? " []" : string.Empty);
        foreach (var curve in curves)
        {
            yaml.BeginCurve();
            foreach (var key in curve.Keys)
                yaml.VectorKey(key.Time, key.Value);
            yaml.EndTransform(curve.Path);
            curve.Keys = [];
        }
    }

    private static string ObjectReference(PPtr<Object>? reference)
    {
        if (reference != null && !reference.IsNull && reference.TryGet(out var target))
            return $"{{fileID: {(int)target.type * 100000}, guid: {AssetExportHelper.GenerateStableGuid(target)}, type: 3}}";
        return "{fileID: 0}";
    }

    private void WritePointers(PPtrCurve[]? pointers)
    {
        if (pointers is not { Length: > 0 })
        {
            writer.WriteLine("  m_PPtrCurves: []");
            return;
        }
        writer.WriteLine("  m_PPtrCurves:");
        foreach (var curve in pointers)
        {
            writer.WriteLine("  - serializedVersion: 2");
            writer.WriteLine("    curve:");
            if (curve.curve != null)
            {
                foreach (var key in curve.curve)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    yaml.Number("      time: ", key.time);
                    writer.Write("      value: ");
                    writer.WriteLine(ObjectReference(key.value));
                }
            }
            writer.Write("    attribute: ");
            writer.WriteLine(YamlString(curve.attribute));
            writer.Write("    path: ");
            writer.WriteLine(YamlString(curve.path));
            writer.Write("    classID: ");
            writer.WriteLine(curve.classID);
            writer.WriteLine("    script: {fileID: 0}");
        }
    }

    private void WriteDiscreteCurves(DiscreteCurve[] curves)
    {
        writer.WriteLine(curves.Length == 0 ? "  m_DiscreteCurves: []" : "  m_DiscreteCurves:");
        foreach (var curve in curves)
        {
            writer.WriteLine(curve.Keys.Length == 0 ? "  - curve: []" : "  - curve:");
            foreach (var key in curve.Keys)
            {
                yaml.Number("    - time: ", key.Time);
                writer.Write("      value: ");
                writer.WriteLine(key.Value);
            }
            writer.Write("    attribute: ");
            writer.WriteLine(YamlString(curve.Attribute));
            writer.Write("    path: ");
            writer.WriteLine(YamlString(curve.Path));
            writer.Write("    classID: ");
            writer.WriteLine((int)curve.ClassId);
            if (curve.Script.IsNull)
                writer.WriteLine("    script: {fileID: 0}");
            else if (curve.Script.TryGet(out var script))
            {
                writer.Write("    script: {fileID: 11500000, guid: ");
                writer.Write(AssetExportHelper.GenerateStableGuid(script));
                writer.WriteLine(", type: 3}");
            }
            else
                throw new InvalidDataException($"Unresolved script for discrete animation curve '{curve.Attribute}'.");
            writer.Write("    flags: ");
            writer.WriteLine(curve.Flags);
        }
    }

    private void WriteBindings(AnimationClip clip, UnityAnimationCurves curves)
    {
        var pointers = clip.m_PPtrCurves;
        yaml.BeginBindings(curves.Positions.Count != 0 || curves.Rotations.Count != 0 || curves.EulerAngles.Count != 0
            || curves.Scales.Count != 0 || curves.Floats.Count != 0 || pointers is { Length: > 0 });
        // Unity serializes these in a different order from the keyframe sections.
        WriteTransformBindings(curves.Positions, 1);
        WriteTransformBindings(curves.Rotations, 2);
        WriteTransformBindings(curves.EulerAngles, 4, 4);
        WriteTransformBindings(curves.Scales, 3);
        foreach (var curve in curves.Floats)
            yaml.Binding(UnityBindingHash.Compute(curve.Path), curve.BindingAttribute ?? UnityBindingHash.Compute(curve.Attribute),
                (int)curve.ClassId, curve.CustomType);

        if (pointers is { Length: > 0 })
            WritePointerBindings(pointers, clip.m_ClipBindingConstant?.genericBindings);

        if (clip.m_ClipBindingConstant?.pptrCurveMapping is not { Length: > 0 } mapping)
        {
            writer.WriteLine("    pptrCurveMapping: []");
            return;
        }
        writer.WriteLine("    pptrCurveMapping:");
        foreach (var pointer in mapping)
        {
            writer.Write("    - ");
            writer.WriteLine(ObjectReference(pointer));
        }
    }

    private void WriteTransformBindings<T>(List<ClipCurve<T>> curves, uint attribute, int customType = 0)
    {
        foreach (var curve in curves)
            yaml.Binding(UnityBindingHash.Compute(curve.Path), attribute, (int)ClassIDType.Transform, customType);
    }

    private void WritePointerBindings(PPtrCurve[] pointers, GenericBinding[]? bindings)
    {
        Dictionary<(uint Path, uint Attribute), GenericBinding>? byPathAndAttribute = null;
        Dictionary<uint, GenericBinding>? byPath = null;
        if (bindings != null)
        {
            foreach (var binding in bindings)
            {
                if (binding.isPPtrCurve == 1)
                {
                    byPathAndAttribute ??= [];
                    byPathAndAttribute.TryAdd((binding.path, binding.attribute), binding);
                    byPath ??= [];
                    byPath.TryAdd(binding.path, binding);
                }
            }
        }
        foreach (var pointer in pointers)
        {
            uint pathHash = UnityBindingHash.Compute(pointer.path);
            uint attrHash = UnityBindingHash.Compute(pointer.attribute);
            if (byPathAndAttribute != null && byPathAndAttribute.TryGetValue((pathHash, attrHash), out var exactMatch))
                yaml.Binding(pathHash, exactMatch.attribute, (int)exactMatch.typeID, exactMatch.customType, pointer: true);
            else if (byPath != null && byPath.TryGetValue(pathHash, out var pathMatch))
                yaml.Binding(pathHash, pathMatch.attribute, (int)pathMatch.typeID, pathMatch.customType, pointer: true);
            else
                yaml.Binding(pathHash, attrHash, pointer.classID, 0, pointer: true);
        }
    }

    private void WriteEvents(AnimationEvent[]? events)
    {
        if (events is not { Length: > 0 })
        {
            writer.WriteLine("  m_Events: []");
            return;
        }
        writer.WriteLine("  m_Events:");
        foreach (var ev in events)
        {
            yaml.Number("  - time: ", ev.time);
            writer.Write("    functionName: ");
            writer.WriteLine(YamlString(ev.functionName));
            writer.Write("    data: ");
            writer.WriteLine(YamlString(ev.data));
            writer.WriteLine("    objectReferenceParameter: {fileID: 0}");
            yaml.Number("    floatParameter: ", ev.floatParameter);
            writer.Write("    intParameter: ");
            writer.WriteLine(ev.intParameter);
            writer.Write("    messageOptions: ");
            writer.WriteLine(ev.messageOptions);
        }
    }
}
