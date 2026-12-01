#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Editing;

namespace AssetStudio.UseCases;

public static class EditPatchFiles
{
    public static MaterialEditSpec ParseMaterialEditSpecFromJsonFile(string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath))
            throw new FileNotFoundException($"Material patch file not found: '{jsonPath}'.", jsonPath);

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Material patch JSON root must be an object.");

        var root = doc.RootElement;
        Dictionary<string, Color>? colors = null;
        Dictionary<string, float>? floats = null;
        Dictionary<string, int>? ints = null;
        List<MaterialTexturePatch>? textures = null;
        List<string>? removeProps = null;
        List<string>? addKeywords = null;
        List<string>? removeKeywords = null;
        (int FileId, long PathId)? shaderPPtr = null;
        int? renderQueue = null;
        bool? instancing = null;
        bool? doubleSidedGi = null;

        foreach (var prop in root.EnumerateObject())
        {
            switch (prop.Name.ToLowerInvariant())
            {
                case "colors":
                    colors = new Dictionary<string, Color>(StringComparer.Ordinal);
                    foreach (var c in prop.Value.EnumerateObject())
                    {
                        if (c.Value.ValueKind == JsonValueKind.Array)
                        {
                            var vals = c.Value.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                            if (vals.Length != 4) throw new InvalidDataException($"Color '{c.Name}' must have 4 components [r,g,b,a].");
                            colors[c.Name] = new Color(vals[0], vals[1], vals[2], vals[3]);
                        }
                        else if (c.Value.ValueKind == JsonValueKind.Object)
                        {
                            colors[c.Name] = new Color(
                                c.Value.GetProperty("r").GetSingle(),
                                c.Value.GetProperty("g").GetSingle(),
                                c.Value.GetProperty("b").GetSingle(),
                                c.Value.GetProperty("a").GetSingle());
                        }
                        else if (c.Value.ValueKind == JsonValueKind.String && TryParseColor(c.Value.GetString()!, out var parsedCol))
                        {
                            colors[c.Name] = parsedCol;
                        }
                        else throw new InvalidDataException($"Invalid color value for '{c.Name}'.");
                    }
                    break;
                case "floats":
                    floats = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (var f in prop.Value.EnumerateObject())
                        floats[f.Name] = f.Value.GetSingle();
                    break;
                case "ints":
                    ints = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var iv in prop.Value.EnumerateObject())
                        ints[iv.Name] = iv.Value.GetInt32();
                    break;
                case "textures":
                    textures = new List<MaterialTexturePatch>();
                    foreach (var t in prop.Value.EnumerateObject())
                    {
                        var o = t.Value;
                        int? fId = o.TryGetProperty("fileId", out var fe) ? fe.GetInt32() : null;
                        long? pId = o.TryGetProperty("pathId", out var pe) ? pe.GetInt64() : null;
                        Vector2? scale = o.TryGetProperty("scale", out var se) ? ReadJsonVec2(se) : null;
                        Vector2? offset = o.TryGetProperty("offset", out var oe) ? ReadJsonVec2(oe) : null;
                        textures.Add(new MaterialTexturePatch(t.Name, fId, pId, scale, offset));
                    }
                    break;
                case "removeproperties":
                    removeProps = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "addvalidkeywords":
                    addKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "removevalidkeywords":
                    removeKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "shader":
                    shaderPPtr = (prop.Value.GetProperty("fileId").GetInt32(), prop.Value.GetProperty("pathId").GetInt64());
                    break;
                case "customrenderqueue":
                    renderQueue = prop.Value.GetInt32();
                    break;
                case "enableinstancingvariants":
                    instancing = prop.Value.GetBoolean();
                    break;
                case "doublesidedgi":
                    doubleSidedGi = prop.Value.GetBoolean();
                    break;
            }
        }

        return new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            Ints = ints,
            Textures = textures,
            RemoveProperties = removeProps,
            ShaderPPtr = shaderPPtr,
            CustomRenderQueue = renderQueue,
            EnableInstancingVariants = instancing,
            DoubleSidedGI = doubleSidedGi,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    private static Vector2 ReadJsonVec2(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var vals = el.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            if (vals.Length != 2) throw new InvalidDataException("Vector2 JSON array must have 2 elements.");
            return new Vector2(vals[0], vals[1]);
        }
        return new Vector2(el.GetProperty("x").GetSingle(), el.GetProperty("y").GetSingle());
    }

    public static bool TryParseKeyValue(string raw, out string key, out string value)
    {
        int eq = raw.IndexOf('=');
        if (eq <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }
        key = raw[..eq].Trim();
        value = raw[(eq + 1)..].Trim();
        return key.Length > 0 && value.Length > 0;
    }

    public static bool TryParseColor(string raw, out Color color)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 4
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
            && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b)
            && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float a))
        {
            color = new Color(r, g, b, a);
            return true;
        }
        color = default;
        return false;
    }

    public static bool TryParsePPtr(string raw, out int fileId, out long pathId)
    {
        int colon = raw.IndexOf(':');
        if (colon > 0
            && int.TryParse(raw[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId)
            && long.TryParse(raw[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId))
        {
            return true;
        }
        fileId = 0;
        pathId = 0;
        return false;
    }

    public static bool TryParseTexturePatch(string prop, string raw, out MaterialTexturePatch patch)
    {
        patch = null!;
        string pptrPart = raw;
        Vector2? scale = null;
        Vector2? offset = null;

        int atIdx = raw.IndexOf('@');
        if (atIdx >= 0)
        {
            pptrPart = raw[..atIdx].Trim();
            string stPart = raw[(atIdx + 1)..].Trim();
            int plusIdx = stPart.IndexOf('+');
            string scaleStr = plusIdx >= 0 ? stPart[..plusIdx] : stPart;
            string? offsetStr = plusIdx >= 0 ? stPart[(plusIdx + 1)..] : null;
            if (!TryParseVec2(scaleStr, out var s)) return false;
            scale = s;
            if (!string.IsNullOrEmpty(offsetStr))
            {
                if (!TryParseVec2(offsetStr, out var o)) return false;
                offset = o;
            }
        }

        int? fId = null;
        long? pId = null;
        if (!string.IsNullOrEmpty(pptrPart))
        {
            if (!TryParsePPtr(pptrPart, out int f, out long p)) return false;
            fId = f;
            pId = p;
        }

        patch = new MaterialTexturePatch(prop, fId, pId, scale, offset);
        return true;
    }

    public static bool TryParseVec2(string raw, out Vector2 vec)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
        {
            vec = new Vector2(x, y);
            return true;
        }
        vec = default;
        return false;
    }

    public static IReadOnlyList<MonoBehaviourFieldPatch> ParseMonoBehaviourPatchesFromFile(string patchFilePath)
    {
        if (string.IsNullOrWhiteSpace(patchFilePath) || !File.Exists(patchFilePath))
        {
            throw new FileNotFoundException($"Field patch file not found: '{patchFilePath}'.", patchFilePath);
        }

        string text = File.ReadAllText(patchFilePath).Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new InvalidDataException("Field patch file is empty.");
        }

        var result = new List<MonoBehaviourFieldPatch>();
        if (text.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("JSON patch file must be an object mapping field paths to scalar values.");
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string valueText = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    _ => throw new NotSupportedException($"Unsupported JSON patch value kind '{prop.Value.ValueKind}' for '{prop.Name}'.")
                };
                result.Add(new MonoBehaviourFieldPatch(prop.Name, valueText));
            }
        }
        else
        {
            foreach (var rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    throw new InvalidDataException($"Invalid patch line '{line}'. Expected 'fieldPath=value'.");
                }
                result.Add(new MonoBehaviourFieldPatch(line[..eq].Trim(), line[(eq + 1)..]));
            }
        }

        if (result.Count == 0)
        {
            throw new InvalidDataException("No field patches were found in the selected file.");
        }
        return result;
    }

    public static MaterialEditSpec MergeMaterialSpecs(MaterialEditSpec baseSpec, MaterialEditSpec overrides)
    {
        Dictionary<string, Color>? colors = null;
        if (baseSpec.Colors != null || overrides.Colors != null)
        {
            colors = new Dictionary<string, Color>(StringComparer.Ordinal);
            if (baseSpec.Colors != null) foreach (var kv in baseSpec.Colors) colors[kv.Key] = kv.Value;
            if (overrides.Colors != null) foreach (var kv in overrides.Colors) colors[kv.Key] = kv.Value;
        }

        Dictionary<string, float>? floats = null;
        if (baseSpec.Floats != null || overrides.Floats != null)
        {
            floats = new Dictionary<string, float>(StringComparer.Ordinal);
            if (baseSpec.Floats != null) foreach (var kv in baseSpec.Floats) floats[kv.Key] = kv.Value;
            if (overrides.Floats != null) foreach (var kv in overrides.Floats) floats[kv.Key] = kv.Value;
        }

        Dictionary<string, int>? ints = null;
        if (baseSpec.Ints != null || overrides.Ints != null)
        {
            ints = new Dictionary<string, int>(StringComparer.Ordinal);
            if (baseSpec.Ints != null) foreach (var kv in baseSpec.Ints) ints[kv.Key] = kv.Value;
            if (overrides.Ints != null) foreach (var kv in overrides.Ints) ints[kv.Key] = kv.Value;
        }

        List<MaterialTexturePatch>? textures = null;
        if (baseSpec.Textures != null || overrides.Textures != null)
        {
            textures = new List<MaterialTexturePatch>();
            var overrideNames = overrides.Textures != null
                ? new HashSet<string>(overrides.Textures.Select(static t => t.PropertyName), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (baseSpec.Textures != null)
            {
                foreach (var t in baseSpec.Textures)
                {
                    if (!overrideNames.Contains(t.PropertyName))
                    {
                        textures.Add(t);
                    }
                }
            }
            if (overrides.Textures != null)
            {
                textures.AddRange(overrides.Textures);
            }
        }

        List<string>? removeProps = CombineStringLists(baseSpec.RemoveProperties, overrides.RemoveProperties);
        List<string>? addKeywords = CombineStringLists(baseSpec.AddValidKeywords, overrides.AddValidKeywords);
        List<string>? removeKeywords = CombineStringLists(baseSpec.RemoveValidKeywords, overrides.RemoveValidKeywords);

        return new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            Ints = ints,
            Textures = textures,
            RemoveProperties = removeProps,
            ShaderPPtr = overrides.ShaderPPtr ?? baseSpec.ShaderPPtr,
            CustomRenderQueue = overrides.CustomRenderQueue ?? baseSpec.CustomRenderQueue,
            EnableInstancingVariants = overrides.EnableInstancingVariants ?? baseSpec.EnableInstancingVariants,
            DoubleSidedGI = overrides.DoubleSidedGI ?? baseSpec.DoubleSidedGI,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    private static List<string>? CombineStringLists(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        if (first == null && second == null) return null;
        var list = new List<string>();
        if (first != null) list.AddRange(first);
        if (second != null) list.AddRange(second);
        return list;
    }
}
