using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static class AtmosphericHeightFog
{
    private static readonly string[] Scalars =
    [
        "FogIntensity", "FogColorDuo", "FogDistanceStart", "FogDistanceEnd", "FogDistanceFalloff",
        "FogHeightStart", "FogHeightEnd", "FogHeightFalloff", "FarDistanceHeight", "FarDistanceOffset",
        "SkyboxFogIntensity", "SkyboxFogHeight", "SkyboxFogFalloff", "SkyboxFogOffset", "SkyboxFogBottom", "SkyboxFogFill",
        "DirectionalIntensity", "DirectionalFalloff", "NoiseIntensity", "NoiseMin", "NoiseMax", "NoiseScale",
        "NoiseDistanceEnd", "JitterIntensity"
    ];

    internal static void ReadGlobals(IDictionary fields, Vec3 lightDirection, Func<object?, Material> resolve,
        Dictionary<string, Vec4> globals)
    {
        var values = fields["fogMode"] switch
        {
            10 => ScriptValues(fields),
            15 => PresetValues(resolve(fields["presetMaterial"])),
            20 => Blend(PresetValues(resolve(fields["presetDay"])), PresetValues(resolve(fields["presetNight"])),
                EffectPreviewAssets.Float(fields, "timeOfDay")),
            _ => throw new InvalidDataException("Unknown atmospheric height fog mode.")
        };
        values["DirectionalDir"] = new(lightDirection, 0);
        if (fields["overrideCamToVolumeDistance"] is float distance && float.IsFinite(distance))
        {
            float fade = EffectPreviewAssets.Float(fields, "overrideVolumeDistanceFade");
            if (distance <= 0 || distance < fade)
            {
                var volume = PresetValues(resolve(fields["overrideMaterial"]));
                Blend(values, volume, distance <= 0 ? 1 : 1 - distance / fade);
            }
        }
        foreach (var (name, value) in values)
            if (Array.IndexOf(Scalars, name) >= 0 || name is "FogColorStart" or "FogColorEnd" or "DirectionalColor" or
                "DirectionalDir" or "NoiseSpeed" or "FogAxisOption" or "FogLayersMode")
                globals.Add("AHF_" + name, value);
    }

    private static Dictionary<string, Vec4> ScriptValues(IDictionary fields)
    {
        var values = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        foreach (string name in Scalars)
            values.Add(name, new(EffectPreviewAssets.Float(fields, char.ToLowerInvariant(name[0]) + name[1..]), 0, 0, 0));
        values.Add("FogColorStart", Color("fogColorStart"));
        values.Add("FogColorEnd", Color("fogColorEnd"));
        values.Add("DirectionalColor", Color("directionalColor"));
        var speed = EffectPreviewAssets.Fields(fields, "noiseSpeed");
        values.Add("NoiseSpeed", new(EffectPreviewAssets.Float(speed, "x"), EffectPreviewAssets.Float(speed, "y"),
            EffectPreviewAssets.Float(speed, "z"), 0));
        values.Add("FogAxisOption", fields["fogAxisMode"] switch
        {
            0 => Vec4.UnitX, 1 => Vec4.UnitY, 2 => Vec4.UnitZ,
            _ => throw new InvalidDataException("Invalid atmospheric height fog axis.")
        });
        values.Add("FogLayersMode", fields["fogLayersMode"] switch
        {
            10 => Vec4.Zero, 20 => Vec4.UnitX,
            _ => throw new InvalidDataException("Invalid atmospheric height fog layer mode.")
        });
        return values;

        Vec4 Color(string name)
        {
            var color = EffectPreviewAssets.Fields(fields, name);
            return new(EffectPreviewAssets.Float(color, "r"), EffectPreviewAssets.Float(color, "g"),
                EffectPreviewAssets.Float(color, "b"), EffectPreviewAssets.Float(color, "a"));
        }
    }

    private static Dictionary<string, Vec4> PresetValues(Material material)
    {
        var values = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        foreach (var (name, value) in material.m_SavedProperties.m_Floats)
            if (name.StartsWith('_')) values[name[1..]] = new(value, 0, 0, 0);
        foreach (var (name, value) in material.m_SavedProperties.m_Colors)
            if (name.StartsWith('_')) values[name[1..]] = new(value.R, value.G, value.B, value.A);
        if (values.GetValueOrDefault("IsHeightFogPreset").X != 1)
            throw new InvalidDataException($"'{material.m_Name}' is not an atmospheric height fog preset.");
        return values;
    }

    private static Dictionary<string, Vec4> Blend(Dictionary<string, Vec4> from, Dictionary<string, Vec4> to, float weight)
    {
        weight = Math.Clamp(weight, 0, 1);
        foreach (var (name, value) in to)
            if (from.TryGetValue(name, out var start)) from[name] = Vec4.Lerp(start, value, weight);
        return from;
    }
}
