#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio.Editing;

public sealed record AnimationKeyframe<T>(float Time, T Value, T InSlope, T OutSlope) where T : struct
{
    public AnimationKeyframe(float time, T value)
        : this(time, value, default, default)
    {
    }
}

public sealed record AnimationVector3Curve(
    string Path,
    IReadOnlyList<AnimationKeyframe<Vector3>> Keyframes);

public sealed record AnimationQuaternionCurve(
    string Path,
    IReadOnlyList<AnimationKeyframe<Quaternion>> Keyframes);

public sealed record AnimationFloatCurve(
    string Path,
    string Attribute,
    ClassIDType ClassId,
    IReadOnlyList<AnimationKeyframe<float>> Keyframes);

/// <summary>
/// Replacement specification for Unity <see cref="AnimationClip"/> editing.
/// Can be built programmatically or parsed from Unity <c>.anim</c> YAML exported by
/// <c>AssetExportHelper.ExportAnimationClipToFile</c>.
/// </summary>
public sealed class AnimationClipReplacementSpec
{
    public AnimationClipReplacementSpec(
        string? clipName = null,
        float? sampleRate = null,
        int? wrapMode = null,
        bool? legacy = null,
        bool? loopTime = null,
        IReadOnlyList<AnimationVector3Curve>? positionCurves = null,
        IReadOnlyList<AnimationQuaternionCurve>? rotationCurves = null,
        IReadOnlyList<AnimationVector3Curve>? eulerCurves = null,
        IReadOnlyList<AnimationVector3Curve>? scaleCurves = null,
        IReadOnlyList<AnimationFloatCurve>? floatCurves = null)
    {
        if (sampleRate.HasValue && (!float.IsFinite(sampleRate.Value) || sampleRate.Value <= 0f))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate must be a finite positive number.");
        }

        ClipName = clipName;
        SampleRate = sampleRate;
        WrapMode = wrapMode;
        Legacy = legacy;
        LoopTime = loopTime;
        HasExplicitRotationCurves = rotationCurves != null || eulerCurves != null;
        PositionCurves = ValidateVector3Curves(positionCurves, nameof(positionCurves));
        RotationCurves = ValidateQuaternionCurves(rotationCurves, nameof(rotationCurves));
        EulerCurves = ValidateVector3Curves(eulerCurves, nameof(eulerCurves));
        ScaleCurves = ValidateVector3Curves(scaleCurves, nameof(scaleCurves));
        FloatCurves = ValidateFloatCurves(floatCurves, nameof(floatCurves));
    }

    public string? ClipName { get; }
    public float? SampleRate { get; }
    public int? WrapMode { get; }
    public bool? Legacy { get; }
    public bool? LoopTime { get; }
    internal bool HasExplicitRotationCurves { get; }
    public IReadOnlyList<AnimationVector3Curve> PositionCurves { get; }
    public IReadOnlyList<AnimationQuaternionCurve> RotationCurves { get; }
    public IReadOnlyList<AnimationVector3Curve> EulerCurves { get; }
    public IReadOnlyList<AnimationVector3Curve> ScaleCurves { get; }
    public IReadOnlyList<AnimationFloatCurve> FloatCurves { get; }

    public int TotalCurveCount =>
        PositionCurves.Count + RotationCurves.Count + EulerCurves.Count + ScaleCurves.Count + FloatCurves.Count;

    public static AnimationClipReplacementSpec FromUnityAnimFile(string animFilePath)
    {
        if (string.IsNullOrWhiteSpace(animFilePath))
        {
            throw new ArgumentException("Animation file path is required.", nameof(animFilePath));
        }

        string fullPath = Path.GetFullPath(animFilePath);
        byte[] bytes = AudioClipEditor.ReadBoundedFile(fullPath);
        string yamlText = Encoding.UTF8.GetString(bytes);
        return FromUnityAnimYaml(yamlText);
    }

    /// <summary>
    /// Parses Unity <c>.anim</c> YAML (including output from <c>AssetExportHelper.ExportAnimationClipToFile</c>)
    /// into an <see cref="AnimationClipReplacementSpec"/>.
    /// </summary>
    public static AnimationClipReplacementSpec FromUnityAnimYaml(string yamlText)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
        {
            throw new InvalidDataException("Unity .anim YAML text is empty.");
        }

        var lines = SplitLines(yamlText);
        int clipStart = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed == "AnimationClip:")
            {
                clipStart = i + 1;
                break;
            }
        }

        if (clipStart < 0)
        {
            throw new InvalidDataException("YAML document does not contain an 'AnimationClip:' section.");
        }

        string? clipName = null;
        float? sampleRate = null;
        int? wrapMode = null;
        bool? legacy = null;
        bool? loopTime = null;

        var posCurves = new List<AnimationVector3Curve>();
        var rotCurves = new List<AnimationQuaternionCurve>();
        var eulerCurves = new List<AnimationVector3Curve>();
        var scaleCurves = new List<AnimationVector3Curve>();
        var floatCurves = new List<AnimationFloatCurve>();

        int propIndent = -1;
        for (int i = clipStart; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                break;
            }

            int indent = CountLeadingSpaces(line);
            if (indent == 0 && !line.TrimStart().StartsWith('#'))
            {
                break;
            }
            if (propIndent < 0)
            {
                propIndent = indent;
            }
            if (indent != propIndent)
            {
                continue;
            }

            string content = line.Substring(indent);
            if (content.StartsWith('#') || !TrySplitKeyValue(content, out string key, out string rawVal))
            {
                continue;
            }

            switch (key)
            {
                case "m_Name":
                    {
                        string parsedName = UnquoteYamlScalar(rawVal);
                        if (!string.IsNullOrEmpty(parsedName))
                        {
                            clipName = parsedName;
                        }
                        break;
                    }
                case "m_Legacy":
                    legacy = ParseYamlBool(rawVal);
                    break;
                case "m_SampleRate":
                    sampleRate = ParseYamlFloat(rawVal);
                    break;
                case "m_WrapMode":
                    wrapMode = ParseYamlInt(rawVal);
                    break;
                case "m_PositionCurves":
                    if (rawVal != "[]")
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        ParseVector3CurveSection(lines, i + 1, end, posCurves);
                        i = end - 1;
                    }
                    break;
                case "m_EulerCurves":
                    if (rawVal != "[]")
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        ParseVector3CurveSection(lines, i + 1, end, eulerCurves);
                        i = end - 1;
                    }
                    break;
                case "m_ScaleCurves":
                    if (rawVal != "[]")
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        ParseVector3CurveSection(lines, i + 1, end, scaleCurves);
                        i = end - 1;
                    }
                    break;
                case "m_RotationCurves":
                    if (rawVal != "[]")
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        ParseQuaternionCurveSection(lines, i + 1, end, rotCurves);
                        i = end - 1;
                    }
                    break;
                case "m_FloatCurves":
                    if (rawVal != "[]")
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        ParseFloatCurveSection(lines, i + 1, end, floatCurves);
                        i = end - 1;
                    }
                    break;
                case "m_AnimationClipSettings":
                    {
                        int end = FindSectionEnd(lines, i + 1, propIndent);
                        for (int j = i + 1; j < end; j++)
                        {
                            string sTrim = lines[j].Trim();
                            if (TrySplitKeyValue(sTrim, out string sKey, out string sVal) && sKey == "m_LoopTime")
                            {
                                loopTime = ParseYamlBool(sVal);
                            }
                        }
                        i = end - 1;
                        break;
                    }
            }
        }

        return new AnimationClipReplacementSpec(
            clipName: clipName,
            sampleRate: sampleRate,
            wrapMode: wrapMode,
            legacy: legacy,
            loopTime: loopTime,
            positionCurves: posCurves,
            rotationCurves: rotCurves,
            eulerCurves: eulerCurves,
            scaleCurves: scaleCurves,
            floatCurves: floatCurves);
    }

    private static void ParseVector3CurveSection(string[] lines, int start, int end, List<AnimationVector3Curve> output)
    {
        foreach (var (itemStart, itemEnd) in EnumerateSequenceItems(lines, start, end))
        {
            string path = string.Empty;
            var keyframes = new List<AnimationKeyframe<Vector3>>();
            ParseCurveItem(
                lines,
                itemStart,
                itemEnd,
                onProperty: (k, v) =>
                {
                    if (k == "path") path = UnquoteYamlScalar(v);
                },
                onKeyframe: (time, val, inSlope, outSlope) =>
                {
                    keyframes.Add(new AnimationKeyframe<Vector3>(
                        time,
                        ParseVector3Flow(val),
                        string.IsNullOrEmpty(inSlope) ? Vector3.Zero : ParseVector3Flow(inSlope),
                        string.IsNullOrEmpty(outSlope) ? Vector3.Zero : ParseVector3Flow(outSlope)));
                });

            output.Add(new AnimationVector3Curve(path, keyframes));
        }
    }

    private static void ParseQuaternionCurveSection(string[] lines, int start, int end, List<AnimationQuaternionCurve> output)
    {
        foreach (var (itemStart, itemEnd) in EnumerateSequenceItems(lines, start, end))
        {
            string path = string.Empty;
            var keyframes = new List<AnimationKeyframe<Quaternion>>();
            ParseCurveItem(
                lines,
                itemStart,
                itemEnd,
                onProperty: (k, v) =>
                {
                    if (k == "path") path = UnquoteYamlScalar(v);
                },
                onKeyframe: (time, val, inSlope, outSlope) =>
                {
                    keyframes.Add(new AnimationKeyframe<Quaternion>(
                        time,
                        ParseQuaternionFlow(val),
                        string.IsNullOrEmpty(inSlope) ? default : ParseQuaternionFlow(inSlope),
                        string.IsNullOrEmpty(outSlope) ? default : ParseQuaternionFlow(outSlope)));
                });

            output.Add(new AnimationQuaternionCurve(path, keyframes));
        }
    }

    private static void ParseFloatCurveSection(string[] lines, int start, int end, List<AnimationFloatCurve> output)
    {
        foreach (var (itemStart, itemEnd) in EnumerateSequenceItems(lines, start, end))
        {
            string path = string.Empty;
            string attribute = string.Empty;
            ClassIDType classId = ClassIDType.SkinnedMeshRenderer;
            var keyframes = new List<AnimationKeyframe<float>>();

            ParseCurveItem(
                lines,
                itemStart,
                itemEnd,
                onProperty: (k, v) =>
                {
                    switch (k)
                    {
                        case "path":
                            path = UnquoteYamlScalar(v);
                            break;
                        case "attribute":
                            attribute = UnquoteYamlScalar(v);
                            break;
                        case "classID":
                            classId = (ClassIDType)ParseYamlInt(v);
                            break;
                    }
                },
                onKeyframe: (time, val, inSlope, outSlope) =>
                {
                    keyframes.Add(new AnimationKeyframe<float>(
                        time,
                        ParseYamlFloat(val),
                        string.IsNullOrEmpty(inSlope) ? 0f : ParseYamlFloat(inSlope),
                        string.IsNullOrEmpty(outSlope) ? 0f : ParseYamlFloat(outSlope)));
                });

            output.Add(new AnimationFloatCurve(path, attribute, classId, keyframes));
        }
    }

    private static void ParseCurveItem(
        string[] lines,
        int itemStart,
        int itemEnd,
        Action<string, string> onProperty,
        Action<float, string, string, string> onKeyframe)
    {
        int itemDashIndent = CountLeadingSpaces(lines[itemStart]);
        int itemPropIndent = itemDashIndent + 2;

        int i = itemStart;
        while (i < itemEnd)
        {
            string rawLine = lines[i];
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                i++;
                continue;
            }

            int indent = CountLeadingSpaces(rawLine);
            string trimmed = rawLine.Substring(indent);
            if (i == itemStart && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                trimmed = trimmed.Substring(2).TrimStart();
                indent = itemPropIndent;
            }

            if (indent == itemPropIndent && TrySplitKeyValue(trimmed, out string key, out string val))
            {
                if (key == "curve")
                {
                    int curveBlockEnd = FindBlockEnd(lines, i + 1, itemEnd, itemPropIndent);
                    ParseAnimationCurveBlock(lines, i + 1, curveBlockEnd, onKeyframe);
                    i = curveBlockEnd;
                    continue;
                }

                onProperty(key, val);
            }

            i++;
        }
    }

    private static void ParseAnimationCurveBlock(
        string[] lines,
        int start,
        int end,
        Action<float, string, string, string> onKeyframe)
    {
        for (int i = start; i < end; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int indent = CountLeadingSpaces(line);
            string trimmed = line.Substring(indent);
            if (TrySplitKeyValue(trimmed, out string key, out string val) && key == "m_Curve")
            {
                if (val == "[]")
                {
                    return;
                }

                int keysEnd = FindBlockEnd(lines, i + 1, end, indent);
                foreach (var (kfStart, kfEnd) in EnumerateSequenceItems(lines, i + 1, keysEnd))
                {
                    float time = 0f;
                    bool hasTime = false;
                    string valueRaw = string.Empty;
                    string inSlopeRaw = string.Empty;
                    string outSlopeRaw = string.Empty;

                    for (int k = kfStart; k < kfEnd; k++)
                    {
                        string kLine = lines[k].Trim();
                        if (k == kfStart && kLine.StartsWith("- ", StringComparison.Ordinal))
                        {
                            kLine = kLine.Substring(2).TrimStart();
                        }
                        if (TrySplitKeyValue(kLine, out string kfKey, out string kfVal))
                        {
                            switch (kfKey)
                            {
                                case "time":
                                    time = ParseYamlFloat(kfVal);
                                    hasTime = true;
                                    break;
                                case "value":
                                    valueRaw = kfVal;
                                    break;
                                case "inSlope":
                                    inSlopeRaw = kfVal;
                                    break;
                                case "outSlope":
                                    outSlopeRaw = kfVal;
                                    break;
                            }
                        }
                    }

                    if (!hasTime || string.IsNullOrEmpty(valueRaw))
                    {
                        throw new InvalidDataException("Animation keyframe in YAML is missing 'time' or 'value'.");
                    }
                    onKeyframe(time, valueRaw, inSlopeRaw, outSlopeRaw);
                }

                return;
            }
        }
    }

    private static List<(int Start, int End)> EnumerateSequenceItems(string[] lines, int start, int end)
    {
        var items = new List<(int Start, int End)>();
        int dashIndent = -1;
        int currentStart = -1;

        for (int i = start; i < end; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int indent = CountLeadingSpaces(line);
            string trimmed = line.Substring(indent);
            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            if (dashIndent < 0)
            {
                if (!trimmed.StartsWith("- ", StringComparison.Ordinal) && trimmed != "-")
                {
                    break;
                }
                dashIndent = indent;
            }

            if (indent < dashIndent)
            {
                break;
            }

            if (indent == dashIndent && (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-"))
            {
                if (currentStart >= 0)
                {
                    items.Add((currentStart, i));
                }
                currentStart = i;
            }
        }

        if (currentStart >= 0)
        {
            items.Add((currentStart, end));
        }

        return items;
    }

    private static int FindSectionEnd(string[] lines, int start, int parentIndent)
    {
        for (int i = start; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                return i;
            }

            int indent = CountLeadingSpaces(line);
            string trimmed = line.Substring(indent);
            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            // In Unity YAML, sequence dashes ("- ...") can appear at the same indent as the parent key!
            if (indent < parentIndent)
            {
                return i;
            }
            if (indent == parentIndent && !(trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-"))
            {
                return i;
            }
        }

        return lines.Length;
    }

    private static int FindBlockEnd(string[] lines, int start, int limit, int parentIndent)
    {
        for (int i = start; i < limit; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int indent = CountLeadingSpaces(line);
            string trimmed = line.Substring(indent);
            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            if (indent < parentIndent)
            {
                return i;
            }
            if (indent == parentIndent && !(trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-"))
            {
                return i;
            }
        }

        return limit;
    }

    private static string[] SplitLines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }
        return count;
    }

    private static bool TrySplitKeyValue(string trimmed, out string key, out string value)
    {
        int colon = trimmed.IndexOf(':');
        if (colon <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = trimmed.Substring(0, colon).Trim();
        value = colon + 1 < trimmed.Length ? trimmed.Substring(colon + 1).Trim() : string.Empty;
        return key.Length > 0;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var sb = new StringBuilder(raw.Length - 2);
            for (int i = 1; i < raw.Length - 1; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length - 1)
                {
                    char next = raw[++i];
                    sb.Append(next switch
                    {
                        '\\' => '\\',
                        '"' => '"',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => next
                    });
                }
                else
                {
                    sb.Append(raw[i]);
                }
            }
            return sb.ToString();
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw.Substring(1, raw.Length - 2).Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }

    private static bool ParseYamlBool(string raw)
    {
        string s = UnquoteYamlScalar(raw).Trim();
        if (s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        throw new InvalidDataException($"Invalid YAML boolean value '{raw}'.");
    }

    private static int ParseYamlInt(string raw)
    {
        string s = UnquoteYamlScalar(raw).Trim();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
        {
            return v;
        }
        throw new InvalidDataException($"Invalid YAML integer value '{raw}'.");
    }

    private static float ParseYamlFloat(string raw)
    {
        string s = UnquoteYamlScalar(raw).Trim();
        if (s.Equals("Infinity", StringComparison.OrdinalIgnoreCase) || s.Equals(".inf", StringComparison.OrdinalIgnoreCase))
        {
            return float.PositiveInfinity;
        }
        if (s.Equals("-Infinity", StringComparison.OrdinalIgnoreCase) || s.Equals("-.inf", StringComparison.OrdinalIgnoreCase))
        {
            return float.NegativeInfinity;
        }
        if (float.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float v))
        {
            return v;
        }
        throw new InvalidDataException($"Invalid YAML float value '{raw}'.");
    }

    private static Vector3 ParseVector3Flow(string raw)
    {
        var map = ParseInlineFlowMap(raw);
        return new Vector3(
            map.TryGetValue("x", out var x) ? x : 0f,
            map.TryGetValue("y", out var y) ? y : 0f,
            map.TryGetValue("z", out var z) ? z : 0f);
    }

    private static Quaternion ParseQuaternionFlow(string raw)
    {
        var map = ParseInlineFlowMap(raw);
        return new Quaternion(
            map.TryGetValue("x", out var x) ? x : 0f,
            map.TryGetValue("y", out var y) ? y : 0f,
            map.TryGetValue("z", out var z) ? z : 0f,
            map.TryGetValue("w", out var w) ? w : 1f);
    }

    private static Dictionary<string, float> ParseInlineFlowMap(string raw)
    {
        string s = raw.Trim();
        if (s.Length < 2 || s[0] != '{' || s[^1] != '}')
        {
            throw new InvalidDataException($"Expected inline YAML map '{{...}}', got '{raw}'.");
        }

        var result = new Dictionary<string, float>(4, StringComparer.OrdinalIgnoreCase);
        string inner = s.Substring(1, s.Length - 2);
        foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (TrySplitKeyValue(part.Trim(), out string k, out string v))
            {
                result[k] = ParseYamlFloat(v);
            }
        }
        return result;
    }

    private static IReadOnlyList<AnimationVector3Curve> ValidateVector3Curves(
        IReadOnlyList<AnimationVector3Curve>? curves,
        string paramName)
    {
        if (curves == null || curves.Count == 0)
        {
            return Array.Empty<AnimationVector3Curve>();
        }
        var copy = new AnimationVector3Curve[curves.Count];
        for (int i = 0; i < curves.Count; i++)
        {
            var c = curves[i] ?? throw new ArgumentException("Curve entry cannot be null.", paramName);
            if (c.Keyframes == null) throw new ArgumentException("Curve keyframes cannot be null.", paramName);
            foreach (var k in c.Keyframes)
            {
                if (k == null || !float.IsFinite(k.Time))
                {
                    throw new ArgumentException("Keyframe time must be finite.", paramName);
                }
            }
            copy[i] = new AnimationVector3Curve(c.Path ?? string.Empty, c.Keyframes.ToArray());
        }
        return copy;
    }

    private static IReadOnlyList<AnimationQuaternionCurve> ValidateQuaternionCurves(
        IReadOnlyList<AnimationQuaternionCurve>? curves,
        string paramName)
    {
        if (curves == null || curves.Count == 0)
        {
            return Array.Empty<AnimationQuaternionCurve>();
        }
        var copy = new AnimationQuaternionCurve[curves.Count];
        for (int i = 0; i < curves.Count; i++)
        {
            var c = curves[i] ?? throw new ArgumentException("Curve entry cannot be null.", paramName);
            if (c.Keyframes == null) throw new ArgumentException("Curve keyframes cannot be null.", paramName);
            foreach (var k in c.Keyframes)
            {
                if (k == null || !float.IsFinite(k.Time))
                {
                    throw new ArgumentException("Keyframe time must be finite.", paramName);
                }
            }
            copy[i] = new AnimationQuaternionCurve(c.Path ?? string.Empty, c.Keyframes.ToArray());
        }
        return copy;
    }

    private static IReadOnlyList<AnimationFloatCurve> ValidateFloatCurves(
        IReadOnlyList<AnimationFloatCurve>? curves,
        string paramName)
    {
        if (curves == null || curves.Count == 0)
        {
            return Array.Empty<AnimationFloatCurve>();
        }
        var copy = new AnimationFloatCurve[curves.Count];
        for (int i = 0; i < curves.Count; i++)
        {
            var c = curves[i] ?? throw new ArgumentException("Curve entry cannot be null.", paramName);
            if (c.Keyframes == null) throw new ArgumentException("Curve keyframes cannot be null.", paramName);
            if (string.IsNullOrEmpty(c.Attribute)) throw new ArgumentException("Float curve attribute cannot be empty.", paramName);
            foreach (var k in c.Keyframes)
            {
                if (k == null || !float.IsFinite(k.Time))
                {
                    throw new ArgumentException("Keyframe time must be finite.", paramName);
                }
            }
            copy[i] = new AnimationFloatCurve(c.Path ?? string.Empty, c.Attribute, c.ClassId, c.Keyframes.ToArray());
        }
        return copy;
    }
}

public sealed record AnimationClipEditResult(
    string OutputFilePath,
    long PathId,
    string ClipName,
    float SampleRate,
    float DurationSeconds,
    int CurveCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// Creates verified edited copies of legacy (Unity 3.x/4.x) and modern (Unity 5.x-7000.x) SerializedFiles
/// and UnityFS/UnityWeb/UnityRaw bundles with replaced <see cref="AnimationClip"/> curves, sample rate,
/// wrap mode, and loop settings, clearing stale compressed muscle clip tracks while keeping TypeTree
/// and binary byte consumption exact.
/// </summary>
public static class AnimationClipEditor
{
    private const float DefaultTangentWeight = 1f / 3f;

    public static AnimationClipEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        AnimationClipReplacementSpec replacement,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);

        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        PatchSerializedFileCore(
            sourcePath,
            outputPath,
            pathId,
            replacement,
            overwriteOutput: false,
            out ResolvedClipSettings resolved,
            CancellationToken.None);

        try
        {
            VerifyAnimationClipOnDisk(outputPath, pathId, replacement, resolved);
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw;
        }

        return new AnimationClipEditResult(
            OutputFilePath: outputPath,
            PathId: pathId,
            ClipName: resolved.ClipName,
            SampleRate: resolved.SampleRate,
            DurationSeconds: resolved.DurationSeconds,
            CurveCount: replacement.TotalCurveCount);
    }

    public static AnimationClipEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        AnimationClipReplacementSpec replacement,
        string outputBundlePath) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression: null);

    public static AnimationClipEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        AnimationClipReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode compression) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression);

    public static AnimationClipEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        AnimationClipReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode? compression) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression);

    private static AnimationClipEditResult WriteBundleEditedCopyCore(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        AnimationClipReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode? compression)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        ResolvedClipSettings? resolved = null;

        var staging = Directory.CreateTempSubdirectory("AssetStudioAnim-");
        try
        {
            var repack = UnityFsEditEntries.RepackStreaming(
                sourceBundlePath,
                outputBundlePath,
                bundle =>
                {
                    string runDir = Path.Combine(staging.FullName, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(runDir);

                    var target = UnityFsEditEntries.SerializedNode(bundle, serializedEntryName);
                    string stagedOriginalCab = Path.Combine(runDir, "original.assets");
                    string stagedEditedCab = Path.Combine(runDir, "edited.assets");
                    UnityFsEditEntries.ExtractEntryToFile(bundle, target, stagedOriginalCab);

                    PatchSerializedFileCore(
                        stagedOriginalCab,
                        stagedEditedCab,
                        pathId,
                        replacement,
                        overwriteOutput: true,
                        out var localResolved,
                        CancellationToken.None);
                    resolved = localResolved;

                    return new[] { UnityFsStreamEntryMutation.FromFile(serializedEntryName, stagedEditedCab) };
                },
                compression);

            try
            {
                VerifyAnimationClipOnDisk(outputBundlePath, pathId, replacement, resolved!);
            }
            catch
            {
                try { if (File.Exists(outputBundlePath)) File.Delete(outputBundlePath); } catch { }
                throw;
            }

            return new AnimationClipEditResult(
                OutputFilePath: outputBundlePath,
                PathId: pathId,
                ClipName: resolved!.ClipName,
                SampleRate: resolved.SampleRate,
                DurationSeconds: resolved.DurationSeconds,
                CurveCount: replacement.TotalCurveCount,
                BundleRepackResult: repack);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    private sealed record ResolvedClipSettings(
        string ClipName,
        float SampleRate,
        int WrapMode,
        bool Legacy,
        AnimationType AnimationType,
        bool LoopTime,
        float StartTime,
        float StopTime,
        float DurationSeconds,
        bool HasGenericRootTransform,
        bool PreserveCompressedRotations,
        bool ExpectedCompressed,
        int ExpectedCompressedRotationCurveCount,
        IReadOnlyList<GenericBindingSpec> GenericBindings);

    private readonly record struct GenericBindingSpec(
        uint PathHash,
        uint Attribute,
        ClassIDType TypeId,
        byte CustomType,
        byte IsPPtrCurve,
        byte IsIntCurve,
        byte IsSerializeReferenceCurve);

    internal static void PatchSerializedFile(
        string sourcePath,
        string outputPath,
        long pathId,
        AnimationClipReplacementSpec replacement,
        out string resolvedClipName,
        out float resolvedSampleRate,
        out float resolvedDurationSeconds,
        CancellationToken cancellationToken = default)
    {
        PatchSerializedFileCore(sourcePath, outputPath, pathId, replacement, overwriteOutput: true, out var resolved, cancellationToken);
        resolvedClipName = resolved.ClipName;
        resolvedSampleRate = resolved.SampleRate;
        resolvedDurationSeconds = resolved.DurationSeconds;
    }

    private static void PatchSerializedFileCore(
        string sourcePath,
        string outputPath,
        long pathId,
        AnimationClipReplacementSpec replacement,
        bool overwriteOutput,
        out ResolvedClipSettings resolved,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ResolvedClipSettings? localResolved = null;

        SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.AnimationClip,
            ctx =>
            {
                byte[] objBytes = ctx.ReadTargetObjectBytes();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                return RewriteAnimationClipObject(ctx.SerializedFile, localInfo, objBytes, replacement, out localResolved);
            },
            overwriteOutput: overwriteOutput,
            cancellationToken: cancellationToken,
            allowBigEndian: AllowBigEndianForFile(sourcePath));

        resolved = localResolved!;
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        AnimationClipReplacementSpec replacement,
        out string resolvedClipName,
        out float resolvedSampleRate,
        out float resolvedDurationSeconds)
    {
        byte[] edited = PatchSerializedFileBytes(originalSerializedBytes, pathId, replacement, out var resolved);
        resolvedClipName = resolved.ClipName;
        resolvedSampleRate = resolved.SampleRate;
        resolvedDurationSeconds = resolved.DurationSeconds;
        return edited;
    }

    private static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        AnimationClipReplacementSpec replacement,
        out ResolvedClipSettings resolved)
    {
        ResolvedClipSettings? localResolved = null;

        byte[] edited = SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.AnimationClip,
            ctx =>
            {
                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                return RewriteAnimationClipObject(ctx.SerializedFile, localInfo, objBytes, replacement, out localResolved);
            },
            allowBigEndian: AllowBigEndianForHeader(originalSerializedBytes));

        resolved = localResolved!;
        return edited;
    }

    private static byte[] RewriteAnimationClipObject(
        SerializedFile file,
        ObjectInfo localInfo,
        byte[] objBytes,
        AnimationClipReplacementSpec replacement,
        out ResolvedClipSettings settings)
    {
        var profile = UnityFormatProfile.FromSerializedFile(file);
        if (profile.IsTuanjie)
        {
            throw new NotSupportedException("Tuanjie custom AnimationClip layouts are not supported by the binary rewriter.");
        }

        bool isBigEndian = profile.IsBigEndian;
        if (isBigEndian && !EditFormatCapabilities.SupportsBigEndianSerializedFile(profile.Format))
        {
            throw new NotSupportedException($"Unsupported big-endian serialized file format {(uint)profile.Format} for AnimationClip editing.");
        }

        var typeTree = localInfo.serializedType?.m_Type;
        bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;
        bool supportsEulerCurves = profile.HasAnimationClipEulerCurves
            && (!hasTypeTree || HasTopLevelNode(typeTree!, "m_EulerCurves"));
        if (!supportsEulerCurves && replacement.EulerCurves.Count > 0)
        {
            throw new NotSupportedException(
                $"AnimationClip m_EulerCurves requires Unity 5.3 or newer (file is Unity {file.unityVersion}); convert Euler curves to Quaternion rotation curves for Unity < 5.3.");
        }

        AnimationClip currentClip;
        using (var objMs = new ReadOnlyMemoryStream(objBytes))
        using (var objFr = FileReader.OpenPlain("inspect.assets", objMs))
        {
            objFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
            var objReader = new ObjectReader(objFr, file, localInfo);
            currentClip = new AnimationClip(objReader);
        }

        settings = ResolveClipSettings(profile, file.unityVersion, currentClip, replacement);

        return hasTypeTree
            ? RewriteAnimationClipByTypeTree(file, profile, localInfo, objBytes, typeTree!, replacement, settings)
            : RewriteAnimationClipBinary(file, profile, localInfo, objBytes, replacement, settings);
    }

    private static bool HasTopLevelNode(TypeTree typeTree, string nodeName)
    {
        var nodes = typeTree.m_Nodes;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (nodes[i].m_Level == 1 && nodes[i].m_Name == nodeName)
            {
                return true;
            }
        }
        return false;
    }

    private static ObjectInfo CreateLocalObjectInfo(ObjectInfo target) => new()
    {
        byteStart = 0,
        byteSize = target.byteSize,
        typeID = target.typeID,
        classID = target.classID,
        isDestroyed = target.isDestroyed,
        stripped = target.stripped,
        m_PathID = target.m_PathID,
        serializedType = target.serializedType
    };

    private static ResolvedClipSettings ResolveClipSettings(
        UnityFormatProfile profile,
        string unityVersion,
        AnimationClip currentClip,
        AnimationClipReplacementSpec spec)
    {
        string clipName = spec.ClipName ?? currentClip.m_Name ?? string.Empty;
        float sampleRate = spec.SampleRate ?? (currentClip.m_SampleRate > 0f && float.IsFinite(currentClip.m_SampleRate) ? currentClip.m_SampleRate : 60f);
        int wrapMode = spec.WrapMode ?? currentClip.m_WrapMode;

        AnimationType animationType;
        bool legacy;
        if (profile.HasAnimationClipV5LegacyFlag)
        {
            legacy = spec.Legacy ?? currentClip.m_Legacy;
            animationType = currentClip.m_AnimationType;
        }
        else if (profile.HasAnimationClipV4AnimationType)
        {
            if (!spec.Legacy.HasValue)
            {
                animationType = currentClip.m_AnimationType;
                legacy = animationType == AnimationType.Legacy;
            }
            else if (spec.Legacy.Value)
            {
                animationType = AnimationType.Legacy;
                legacy = true;
            }
            else
            {
                animationType = currentClip.m_AnimationType is AnimationType.Generic or AnimationType.Humanoid
                    ? currentClip.m_AnimationType
                    : AnimationType.Generic;
                legacy = false;
            }
        }
        else
        {
            if (spec.Legacy == false)
            {
                throw new NotSupportedException(
                    $"Unity < 4.0 AnimationClip only supports Legacy clips (file is Unity {unityVersion}).");
            }
            legacy = true;
            animationType = AnimationType.Legacy;
        }

        bool hasLoopTime = profile.HasAnimationClipUseHighQualityCurve;
        if (!hasLoopTime && spec.LoopTime == true)
        {
            throw new NotSupportedException(
                $"AnimationClip m_LoopTime requires Unity 4.3 or newer (file is Unity {unityVersion}); use m_WrapMode for Unity < 4.3 looping.");
        }
        bool loopTime = hasLoopTime && (spec.LoopTime ?? (currentClip.m_MuscleClip?.m_LoopTime ?? false));

        bool preserveCompressedRotations = !spec.HasExplicitRotationCurves
            && (currentClip.m_Compressed || currentClip.m_CompressedRotationCurves.Length > 0);
        bool expectedCompressed = preserveCompressedRotations && currentClip.m_Compressed;
        int expectedCompressedRotationCurveCount = preserveCompressedRotations
            ? currentClip.m_CompressedRotationCurves.Length
            : 0;

        ComputeTimeBounds(spec, out float startTime, out float stopTime);
        if (spec.TotalCurveCount == 0 && preserveCompressedRotations && currentClip.m_MuscleClip != null)
        {
            startTime = currentClip.m_MuscleClip.m_StartTime;
            stopTime = currentClip.m_MuscleClip.m_StopTime;
        }
        float duration = MathF.Max(0f, stopTime - startTime);

        bool hasGenericRootTransform =
            spec.PositionCurves.Any(c => string.IsNullOrEmpty(c.Path))
            || spec.RotationCurves.Any(c => string.IsNullOrEmpty(c.Path))
            || spec.EulerCurves.Any(c => string.IsNullOrEmpty(c.Path))
            || spec.ScaleCurves.Any(c => string.IsNullOrEmpty(c.Path));

        var bindings = BuildGenericBindings(spec, currentClip);

        return new ResolvedClipSettings(
            ClipName: clipName,
            SampleRate: sampleRate,
            WrapMode: wrapMode,
            Legacy: legacy,
            AnimationType: animationType,
            LoopTime: loopTime,
            StartTime: startTime,
            StopTime: stopTime,
            DurationSeconds: duration,
            HasGenericRootTransform: hasGenericRootTransform,
            PreserveCompressedRotations: preserveCompressedRotations,
            ExpectedCompressed: expectedCompressed,
            ExpectedCompressedRotationCurveCount: expectedCompressedRotationCurveCount,
            GenericBindings: bindings);
    }

    private static void ComputeTimeBounds(AnimationClipReplacementSpec spec, out float startTime, out float stopTime)
    {
        float minTime = float.PositiveInfinity;
        float maxTime = float.NegativeInfinity;

        void Consider(float t)
        {
            if (t < minTime) minTime = t;
            if (t > maxTime) maxTime = t;
        }

        foreach (var c in spec.PositionCurves) foreach (var k in c.Keyframes) Consider(k.Time);
        foreach (var c in spec.RotationCurves) foreach (var k in c.Keyframes) Consider(k.Time);
        foreach (var c in spec.EulerCurves) foreach (var k in c.Keyframes) Consider(k.Time);
        foreach (var c in spec.ScaleCurves) foreach (var k in c.Keyframes) Consider(k.Time);
        foreach (var c in spec.FloatCurves) foreach (var k in c.Keyframes) Consider(k.Time);

        if (float.IsInfinity(minTime) || float.IsInfinity(maxTime))
        {
            startTime = 0f;
            stopTime = 0f;
            return;
        }

        startTime = minTime < 0f ? minTime : 0f;
        stopTime = maxTime;
    }

    private static List<GenericBindingSpec> BuildGenericBindings(AnimationClipReplacementSpec spec, AnimationClip currentClip)
    {
        var list = new List<GenericBindingSpec>(spec.TotalCurveCount + (currentClip.m_PPtrCurves?.Length ?? 0));

        foreach (var c in spec.PositionCurves)
        {
            list.Add(new GenericBindingSpec(ComputeUnityCrc32(c.Path), 1u, ClassIDType.Transform, 0, 0, 0, 0));
        }
        foreach (var c in spec.RotationCurves)
        {
            list.Add(new GenericBindingSpec(ComputeUnityCrc32(c.Path), 2u, ClassIDType.Transform, 0, 0, 0, 0));
        }
        foreach (var c in spec.EulerCurves)
        {
            list.Add(new GenericBindingSpec(ComputeUnityCrc32(c.Path), 4u, ClassIDType.Transform, 4, 0, 0, 0));
        }
        foreach (var c in spec.ScaleCurves)
        {
            list.Add(new GenericBindingSpec(ComputeUnityCrc32(c.Path), 3u, ClassIDType.Transform, 0, 0, 0, 0));
        }
        foreach (var c in spec.FloatCurves)
        {
            uint attrHash;
            byte customType = 0;
            if (c.ClassId == ClassIDType.SkinnedMeshRenderer
                && c.Attribute.StartsWith("blendShape.", StringComparison.OrdinalIgnoreCase))
            {
                attrHash = ComputeUnityCrc32(c.Attribute.Substring("blendShape.".Length));
                customType = 20;
            }
            else
            {
                attrHash = ComputeUnityCrc32(c.Attribute);
            }
            list.Add(new GenericBindingSpec(ComputeUnityCrc32(c.Path), attrHash, c.ClassId, customType, 0, 0, 0));
        }

        if (currentClip.m_PPtrCurves != null && currentClip.m_PPtrCurves.Length > 0)
        {
            foreach (var p in currentClip.m_PPtrCurves)
            {
                list.Add(new GenericBindingSpec(
                    ComputeUnityCrc32(p.path),
                    ComputeUnityCrc32(p.attribute),
                    (ClassIDType)p.classID,
                    0,
                    IsPPtrCurve: 1,
                    IsIntCurve: 0,
                    IsSerializeReferenceCurve: 0));
            }
        }

        return list;
    }

    private static byte[] RewriteAnimationClipByTypeTree(
        SerializedFile file,
        UnityFormatProfile profile,
        ObjectInfo localInfo,
        byte[] objBytes,
        TypeTree typeTree,
        AnimationClipReplacementSpec replacement,
        ResolvedClipSettings settings)
    {
        bool isBigEndian = profile.IsBigEndian;
        bool defaultPathId64 = profile.HasPPtr64BitPathId;
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new ReadOnlyMemoryStream(objBytes);
        using var inFr = FileReader.OpenPlain("anim.assets", inMs);
        inFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, file, localInfo);
        reader.Reset();

        using var outMs = new MemoryStream(objBytes.Length + 512);

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_Name":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteAlignedString(outMs, settings.ClipName, isBigEndian);
                    break;

                case "m_Legacy":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(settings.Legacy ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_AnimationType":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, (int)settings.AnimationType, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_Compressed":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(settings.ExpectedCompressed ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_UseHighQualityCurve":
                    {
                        bool existing = reader.ReadBoolean();
                        if ((node.m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        outMs.WriteByte(existing ? (byte)1 : (byte)0);
                        AlignOutputIfNeeded(outMs, node);
                        break;
                    }

                case "m_RotationCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteQuaternionCurveVectorByTypeTree(nodes, nextSibling, curveRoot, outMs, replacement.RotationCurves, isBigEndian);
                        break;
                    }

                case "m_CompressedRotationCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        if (settings.PreserveCompressedRotations)
                        {
                            long compressedFieldEnd = reader.Position;
                            outMs.Write(objBytes, checked((int)fieldStart), checked((int)(compressedFieldEnd - fieldStart)));
                        }
                        else
                        {
                            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                            AlignVectorOutputIfNeeded(nodes, curveRoot, outMs);
                        }
                        break;
                    }

                case "m_EulerCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteVector3CurveVectorByTypeTree(nodes, nextSibling, curveRoot, outMs, replacement.EulerCurves, isBigEndian);
                        break;
                    }

                case "m_PositionCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteVector3CurveVectorByTypeTree(nodes, nextSibling, curveRoot, outMs, replacement.PositionCurves, isBigEndian);
                        break;
                    }

                case "m_ScaleCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteVector3CurveVectorByTypeTree(nodes, nextSibling, curveRoot, outMs, replacement.ScaleCurves, isBigEndian);
                        break;
                    }

                case "m_FloatCurves":
                    {
                        int curveRoot = i;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteFloatCurveVectorByTypeTree(nodes, nextSibling, curveRoot, outMs, replacement.FloatCurves, defaultPathId64, isBigEndian);
                        break;
                    }

                case "m_SampleRate":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteSingle(outMs, settings.SampleRate, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_WrapMode":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, settings.WrapMode, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_MuscleClip":
                    RewriteMuscleClipByTypeTree(nodes, nextSibling, reader, ref i, outMs, objBytes, settings, isBigEndian);
                    break;

                case "m_ClipBindingConstant":
                    RewriteClipBindingConstantByTypeTree(nodes, nextSibling, reader, ref i, outMs, objBytes, settings, defaultPathId64, isBigEndian);
                    break;

                case "m_HasGenericRootTransform":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(settings.HasGenericRootTransform ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                case "m_HasMotionFloatCurves":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(0);
                    AlignOutputIfNeeded(outMs, node);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    outMs.Write(objBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    break;
            }
        }

        if (reader.Position != localInfo.byteSize)
        {
            throw new InvalidDataException($"AnimationClip TypeTree consumed {reader.Position} of {localInfo.byteSize} bytes.");
        }

        return outMs.ToArray();
    }

    private static void WriteQuaternionCurveVectorByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int vectorNodeIndex,
        MemoryStream outMs,
        IReadOnlyList<AnimationQuaternionCurve> curves,
        bool isBigEndian)
    {
        bool hasWeightedMode = HasDescendantNamed(nodes, vectorNodeIndex, nextSibling[vectorNodeIndex], "weightedMode");
        bool hasRotationOrder = HasDescendantNamed(nodes, vectorNodeIndex, nextSibling[vectorNodeIndex], "m_RotationOrder");

        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                WriteQuaternion(outMs, k.Value, isBigEndian);
                WriteQuaternion(outMs, k.InSlope, isBigEndian);
                WriteQuaternion(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // weightedMode
                    WriteQuaternion(outMs, new Quaternion(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                    WriteQuaternion(outMs, new Quaternion(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PreInfinity = PostWrapMode.ClampForever
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PostInfinity
            if (hasRotationOrder)
            {
                EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian); // m_RotationOrder = OrderZXY
            }
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
        }

        AlignVectorOutputIfNeeded(nodes, vectorNodeIndex, outMs);
    }

    private static void WriteVector3CurveVectorByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int vectorNodeIndex,
        MemoryStream outMs,
        IReadOnlyList<AnimationVector3Curve> curves,
        bool isBigEndian)
    {
        bool hasWeightedMode = HasDescendantNamed(nodes, vectorNodeIndex, nextSibling[vectorNodeIndex], "weightedMode");
        bool hasRotationOrder = HasDescendantNamed(nodes, vectorNodeIndex, nextSibling[vectorNodeIndex], "m_RotationOrder");

        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                WriteVector3(outMs, k.Value, isBigEndian);
                WriteVector3(outMs, k.InSlope, isBigEndian);
                WriteVector3(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // weightedMode
                    WriteVector3(outMs, new Vector3(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                    WriteVector3(outMs, new Vector3(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PreInfinity
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PostInfinity
            if (hasRotationOrder)
            {
                EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian); // m_RotationOrder
            }
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
        }

        AlignVectorOutputIfNeeded(nodes, vectorNodeIndex, outMs);
    }

    private static void WriteFloatCurveVectorByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int vectorNodeIndex,
        MemoryStream outMs,
        IReadOnlyList<AnimationFloatCurve> curves,
        bool defaultPathId64,
        bool isBigEndian)
    {
        int subtreeEnd = nextSibling[vectorNodeIndex];
        bool hasWeightedMode = HasDescendantNamed(nodes, vectorNodeIndex, subtreeEnd, "weightedMode");
        bool hasRotationOrder = HasDescendantNamed(nodes, vectorNodeIndex, subtreeEnd, "m_RotationOrder");
        bool hasFlags = HasDescendantNamed(nodes, vectorNodeIndex, subtreeEnd, "flags");
        bool pathIdIs64 = IsPathId64Bit(nodes, vectorNodeIndex, subtreeEnd, defaultPathId64);

        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.Value, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.InSlope, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // weightedMode
                    EndianWriteHelper.WriteSingle(outMs, DefaultTangentWeight, isBigEndian);
                    EndianWriteHelper.WriteSingle(outMs, DefaultTangentWeight, isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PreInfinity
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian); // m_PostInfinity
            if (hasRotationOrder)
            {
                EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian); // m_RotationOrder
            }
            EndianWriteHelper.WriteAlignedString(outMs, c.Attribute, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, (int)c.ClassId, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // script.m_FileID
            if (pathIdIs64)
            {
                EndianWriteHelper.WriteInt64(outMs, 0L, isBigEndian); // script.m_PathID
            }
            else
            {
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
            }
            if (hasFlags)
            {
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // flags
            }
        }

        AlignVectorOutputIfNeeded(nodes, vectorNodeIndex, outMs);
    }

    private static void RewriteMuscleClipByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        byte[] sourceBytes,
        ResolvedClipSettings settings,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];

        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            long childStart = reader.Position;

            switch (child.m_Name)
            {
                case "m_Clip":
                    RewriteClipOffsetPtrByTypeTree(nodes, nextSibling, reader, ref c, outMs, settings, isBigEndian);
                    break;

                case "m_StartTime":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteSingle(outMs, settings.StartTime, isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;

                case "m_StopTime":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteSingle(outMs, settings.StopTime, isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;

                case "m_ValueArrayDelta":
                case "m_ValueArrayReferencePose":
                    {
                        int vecIdx = c;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                        AlignVectorOutputIfNeeded(nodes, vecIdx, outMs);
                        break;
                    }

                case "m_LoopTime":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    outMs.WriteByte(settings.LoopTime ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, child);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    long childEnd = reader.Position;
                    outMs.Write(sourceBytes, checked((int)childStart), checked((int)(childEnd - childStart)));
                    break;
            }
        }

        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }

        nodeIndex = end - 1;
    }

    private static void RewriteClipOffsetPtrByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        ResolvedClipSettings settings,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];

        // OffsetPtr m_Clip wraps Clip data (or direct children on older layouts)
        int clipContainerIdx = nodeIndex;
        int clipContainerEnd = end;
        if (nodeIndex + 1 < end && nodes[nodeIndex + 1].m_Type == "Clip")
        {
            clipContainerIdx = nodeIndex + 1;
            clipContainerEnd = nextSibling[clipContainerIdx];
        }

        for (int c = clipContainerIdx + 1; c < clipContainerEnd; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_StreamedClip":
                    {
                        int scStart = c;
                        int scEnd = nextSibling[c];
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        for (int sc = scStart + 1; sc < scEnd; sc++)
                        {
                            var scNode = nodes[sc];
                            switch (scNode.m_Name)
                            {
                                case "data":
                                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                                    AlignVectorOutputIfNeeded(nodes, sc, outMs);
                                    sc = nextSibling[sc] - 1;
                                    break;
                                case "curveCount":
                                case "discreteCurveCount":
                                    WriteZeroPrimitive(outMs, scNode, isBigEndian);
                                    AlignOutputIfNeeded(outMs, scNode);
                                    break;
                            }
                        }
                        AlignOutputIfNeeded(outMs, child);
                        break;
                    }

                case "m_DenseClip":
                    {
                        int dcStart = c;
                        int dcEnd = nextSibling[c];
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        for (int dc = dcStart + 1; dc < dcEnd; dc++)
                        {
                            var dcNode = nodes[dc];
                            switch (dcNode.m_Name)
                            {
                                case "m_FrameCount":
                                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                                    AlignOutputIfNeeded(outMs, dcNode);
                                    break;
                                case "m_CurveCount":
                                    EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian);
                                    AlignOutputIfNeeded(outMs, dcNode);
                                    break;
                                case "m_SampleRate":
                                    EndianWriteHelper.WriteSingle(outMs, settings.SampleRate, isBigEndian);
                                    AlignOutputIfNeeded(outMs, dcNode);
                                    break;
                                case "m_BeginTime":
                                    EndianWriteHelper.WriteSingle(outMs, settings.StartTime, isBigEndian);
                                    AlignOutputIfNeeded(outMs, dcNode);
                                    break;
                                case "m_SampleArray":
                                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                                    AlignVectorOutputIfNeeded(nodes, dc, outMs);
                                    dc = nextSibling[dc] - 1;
                                    break;
                            }
                        }
                        AlignOutputIfNeeded(outMs, child);
                        break;
                    }

                case "m_ConstantClip":
                    {
                        int ccStart = c;
                        int ccEnd = nextSibling[c];
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        for (int cc = ccStart + 1; cc < ccEnd; cc++)
                        {
                            if (nodes[cc].m_Name == "data")
                            {
                                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                                AlignVectorOutputIfNeeded(nodes, cc, outMs);
                                cc = nextSibling[cc] - 1;
                            }
                        }
                        AlignOutputIfNeeded(outMs, child);
                        break;
                    }

                case "m_Binding":
                    {
                        int bStart = c;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // empty ValueArrayConstant.m_ValueArray
                        AlignOutputIfNeeded(outMs, nodes[bStart]);
                        break;
                    }

                default:
                    {
                        long fieldStart = reader.Position;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        int len = checked((int)(reader.Position - fieldStart));
                        reader.Position = fieldStart;
                        outMs.Write(reader.ReadBytes(len));
                        break;
                    }
            }
        }

        if (clipContainerIdx != nodeIndex && (nodes[clipContainerIdx].m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }
        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }

        nodeIndex = end - 1;
    }

    private static void RewriteClipBindingConstantByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        byte[] sourceBytes,
        ResolvedClipSettings settings,
        bool defaultPathId64,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];

        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            long childStart = reader.Position;

            if (child.m_Name == "genericBindings")
            {
                int gbVectorIdx = c;
                int gbVectorEnd = nextSibling[c];
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);

                int arrayIdx = nodes[gbVectorIdx].m_Type == "Array" ? gbVectorIdx : gbVectorIdx + 1;
                int elemIdx = arrayIdx + 2; // Array -> size -> GenericBinding data
                int elemEnd = elemIdx < gbVectorEnd ? nextSibling[elemIdx] : gbVectorEnd;

                EndianWriteHelper.WriteInt32(outMs, settings.GenericBindings.Count, isBigEndian);
                foreach (var b in settings.GenericBindings)
                {
                    for (int f = elemIdx + 1; f < elemEnd; f++)
                    {
                        var fNode = nodes[f];
                        switch (fNode.m_Name)
                        {
                            case "path":
                                EndianWriteHelper.WriteUInt32(outMs, b.PathHash, isBigEndian);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "attribute":
                                EndianWriteHelper.WriteUInt32(outMs, b.Attribute, isBigEndian);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "script":
                                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_FileID
                                if (IsPathId64Bit(nodes, f, nextSibling[f], defaultPathId64))
                                {
                                    EndianWriteHelper.WriteInt64(outMs, 0L, isBigEndian);
                                }
                                else
                                {
                                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                                }
                                AlignOutputIfNeeded(outMs, fNode);
                                f = nextSibling[f] - 1;
                                break;
                            case "typeID":
                            case "classID":
                                if (fNode.m_Type is "UInt16" or "unsigned short" or "SInt16" or "short")
                                {
                                    EndianWriteHelper.WriteUInt16(outMs, checked((ushort)(int)b.TypeId), isBigEndian);
                                }
                                else
                                {
                                    EndianWriteHelper.WriteInt32(outMs, (int)b.TypeId, isBigEndian);
                                }
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "customType":
                                outMs.WriteByte(b.CustomType);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "isPPtrCurve":
                                outMs.WriteByte(b.IsPPtrCurve);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "isIntCurve":
                                outMs.WriteByte(b.IsIntCurve);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            case "isSerializeReferenceCurve":
                                outMs.WriteByte(b.IsSerializeReferenceCurve);
                                AlignOutputIfNeeded(outMs, fNode);
                                break;
                            default:
                                // e.g., Unity 6000.5+ UInt16 metaData (meta=0x4000) or future scalar fields
                                WriteZeroPrimitive(outMs, fNode, isBigEndian);
                                AlignOutputIfNeeded(outMs, fNode);
                                f = nextSibling[f] - 1;
                                break;
                        }
                    }

                    if (elemIdx < gbVectorEnd && (nodes[elemIdx].m_MetaFlag & 0x4000) != 0)
                    {
                        EndianWriteHelper.WriteAlign4(outMs);
                    }
                }

                AlignVectorOutputIfNeeded(nodes, gbVectorIdx, outMs);
            }
            else
            {
                // Preserve pptrCurveMapping (and any extra fields) verbatim
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                long childEnd = reader.Position;
                outMs.Write(sourceBytes, checked((int)childStart), checked((int)(childEnd - childStart)));
            }
        }

        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }

        nodeIndex = end - 1;
    }

    private static byte[] RewriteAnimationClipBinary(
        SerializedFile file,
        UnityFormatProfile profile,
        ObjectInfo localInfo,
        byte[] objBytes,
        AnimationClipReplacementSpec replacement,
        ResolvedClipSettings settings)
    {
        bool isBigEndian = profile.IsBigEndian;
        using var inMs = new ReadOnlyMemoryStream(objBytes);
        using var inFr = FileReader.OpenPlain("anim_bin.assets", inMs);
        inFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, file, localInfo);
        reader.Reset();

        using var outMs = new MemoryStream(objBytes.Length + 512);

        bool hasWeightedMode = profile.HasAnimationClipWeightedMode;
        bool hasRotationOrder = profile.HasAnimationClipCurveRotationOrder;
        bool hasEulerCurves = profile.HasAnimationClipEulerCurves;
        bool hasCurveFlags = profile.HasAnimationClipCurveFlags;
        bool hasPPtr64BitPathId = profile.HasPPtr64BitPathId;
        bool hasStopX = profile.VersionAtLeast(5, 5);
        bool hasRefPose = profile.VersionAtLeast(5, 3);
        bool hasStartAtOrigin = hasStopX;
        bool hasGenericRootFlags = profile.HasAnimationClipGenericRootTransform;
        bool bindingHasOldBinding = profile.VersionLessThan(2018, 3);
        bool bindingTypeIsInt = profile.HasAnimationClipGenericBindingInt32TypeId;
        bool bindingHasIsIntCurve = profile.VersionAtLeast(2022, 1);
        bool bindingHasIsSerRefCurve = hasCurveFlags;
        bool bindingHasMetaData = profile.VersionAtLeast(6000, 5);
        bool hasConstantClip = profile.VersionAtLeast(4, 3);
        bool hasLoopTime = profile.VersionAtLeast(4, 3);
        bool hasAdditionalCurveIndexArray = profile.VersionLessThan(4, 3);
        bool hasMotionStartStopX = profile.Major < 5;

        int editorPrefixSize = profile.GetEditorExtensionPrefixByteSize();
        if (editorPrefixSize > 0)
        {
            if (objBytes.Length < editorPrefixSize)
            {
                throw new InvalidDataException($"AnimationClip payload ({objBytes.Length} bytes) is shorter than EditorExtension prefix ({editorPrefixSize} bytes).");
            }
            outMs.Write(objBytes, 0, editorPrefixSize);
            reader.Position = editorPrefixSize;
        }

        // m_Name
        _ = reader.ReadAlignedString();
        EndianWriteHelper.WriteAlignedString(outMs, settings.ClipName, isBigEndian);

        // m_Legacy (5.0+) / m_AnimationType (4.x) / implicit legacy (< 4.0) + m_Compressed + m_UseHighQualityCurve (4.3+) + Align4
        if (profile.HasAnimationClipV5LegacyFlag)
        {
            _ = reader.ReadBoolean();
            outMs.WriteByte(settings.Legacy ? (byte)1 : (byte)0);
        }
        else if (profile.HasAnimationClipV4AnimationType)
        {
            _ = reader.ReadInt32();
            EndianWriteHelper.WriteInt32(outMs, (int)settings.AnimationType, isBigEndian);
        }

        _ = reader.ReadBoolean();
        outMs.WriteByte(settings.ExpectedCompressed ? (byte)1 : (byte)0);

        if (profile.HasAnimationClipUseHighQualityCurve)
        {
            bool useHighQuality = reader.ReadBoolean();
            outMs.WriteByte(useHighQuality ? (byte)1 : (byte)0);
        }

        reader.AlignStream();
        EndianWriteHelper.WriteAlign4(outMs);

        // m_RotationCurves
        int oldRotCount = reader.ReadInt32();
        reader.CheckArrayLength(oldRotCount);
        for (int i = 0; i < oldRotCount; i++) _ = new QuaternionCurve(reader);
        WriteQuaternionCurvesBinary(outMs, replacement.RotationCurves, hasWeightedMode, hasRotationOrder, isBigEndian);

        // m_CompressedRotationCurves
        long compStart = reader.Position;
        int oldCompCount = reader.ReadInt32();
        reader.CheckArrayLength(oldCompCount);
        for (int i = 0; i < oldCompCount; i++) _ = new CompressedAnimationCurve(reader);
        if (settings.PreserveCompressedRotations)
        {
            outMs.Write(objBytes, checked((int)compStart), checked((int)(reader.Position - compStart)));
        }
        else
        {
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
        }

        // m_EulerCurves (5.3+)
        if (hasEulerCurves)
        {
            int oldEulerCount = reader.ReadInt32();
            reader.CheckArrayLength(oldEulerCount);
            for (int i = 0; i < oldEulerCount; i++) _ = new Vector3Curve(reader);
            WriteVector3CurvesBinary(outMs, replacement.EulerCurves, hasWeightedMode, hasRotationOrder, isBigEndian);
        }

        // m_PositionCurves
        int oldPosCount = reader.ReadInt32();
        reader.CheckArrayLength(oldPosCount);
        for (int i = 0; i < oldPosCount; i++) _ = new Vector3Curve(reader);
        WriteVector3CurvesBinary(outMs, replacement.PositionCurves, hasWeightedMode, hasRotationOrder, isBigEndian);

        // m_ScaleCurves
        int oldScaleCount = reader.ReadInt32();
        reader.CheckArrayLength(oldScaleCount);
        for (int i = 0; i < oldScaleCount; i++) _ = new Vector3Curve(reader);
        WriteVector3CurvesBinary(outMs, replacement.ScaleCurves, hasWeightedMode, hasRotationOrder, isBigEndian);

        // m_FloatCurves
        int oldFloatCount = reader.ReadInt32();
        reader.CheckArrayLength(oldFloatCount);
        for (int i = 0; i < oldFloatCount; i++) _ = new FloatCurve(reader);
        WriteFloatCurvesBinary(outMs, replacement.FloatCurves, hasWeightedMode, hasRotationOrder, hasCurveFlags, hasPPtr64BitPathId, isBigEndian);

        // m_PPtrCurves (4.3+, preserve verbatim)
        if (profile.HasAnimationClipPPtrCurves)
        {
            long pptrStart = reader.Position;
            int oldPptrCount = reader.ReadInt32();
            reader.CheckArrayLength(oldPptrCount);
            for (int i = 0; i < oldPptrCount; i++) _ = new PPtrCurve(reader);
            outMs.Write(objBytes, checked((int)pptrStart), checked((int)(reader.Position - pptrStart)));
        }

        // m_SampleRate, m_WrapMode
        _ = reader.ReadSingle();
        _ = reader.ReadInt32();
        EndianWriteHelper.WriteSingle(outMs, settings.SampleRate, isBigEndian);
        EndianWriteHelper.WriteInt32(outMs, settings.WrapMode, isBigEndian);

        // m_Bounds (3.4+, preserve verbatim)
        if (profile.HasAnimationClipBounds)
        {
            long boundsStart = reader.Position;
            _ = new AABB(reader);
            outMs.Write(objBytes, checked((int)boundsStart), checked((int)(reader.Position - boundsStart)));
        }

        // m_MuscleClipSize + m_MuscleClip (4.0+)
        if (profile.HasAnimationClipMuscleClip)
        {
            EndianWriteHelper.WriteUInt32(outMs, reader.ReadUInt32(), isBigEndian);

            // Copy m_DeltaPose, m_StartX, optional m_StopX (5.5+), m_LeftFootStartX, m_RightFootStartX,
            // optional m_MotionStartX/m_MotionStopX (< 5.0), and m_AverageSpeed verbatim
            long musclePrefixStart = reader.Position;
            _ = new HumanPose(reader);
            _ = new XForm(reader);
            if (hasStopX) _ = new XForm(reader);
            _ = new XForm(reader);
            _ = new XForm(reader);
            if (hasMotionStartStopX)
            {
                _ = new XForm(reader);
                _ = new XForm(reader);
            }
            _ = profile.VersionAtLeast(5, 4) ? reader.ReadVector3() : (Vector3)reader.ReadVector4();
            outMs.Write(objBytes, checked((int)musclePrefixStart), checked((int)(reader.Position - musclePrefixStart)));

            // Skip old m_Clip and write empty m_Clip
            _ = new Clip(reader);
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_StreamedClip.data (empty)
            EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian); // m_StreamedClip.curveCount
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_DenseClip.m_FrameCount
            EndianWriteHelper.WriteUInt32(outMs, 0u, isBigEndian); // m_DenseClip.m_CurveCount
            EndianWriteHelper.WriteSingle(outMs, settings.SampleRate, isBigEndian); // m_DenseClip.m_SampleRate
            EndianWriteHelper.WriteSingle(outMs, settings.StartTime, isBigEndian); // m_DenseClip.m_BeginTime
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_DenseClip.m_SampleArray (empty)
            if (hasConstantClip)
            {
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_ConstantClip.data (empty)
            }
            if (bindingHasOldBinding)
            {
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // m_Binding.m_ValueArray (empty)
            }

            // m_StartTime, m_StopTime
            _ = reader.ReadSingle();
            _ = reader.ReadSingle();
            EndianWriteHelper.WriteSingle(outMs, settings.StartTime, isBigEndian);
            EndianWriteHelper.WriteSingle(outMs, settings.StopTime, isBigEndian);

            // m_OrientationOffsetY, m_Level, m_CycleOffset, m_AverageAngularSpeed, m_IndexArray,
            // and optional m_AdditionalCurveIndexArray (< 4.3) - preserve verbatim
            long muscleMidStart = reader.Position;
            _ = reader.ReadSingle();
            _ = reader.ReadSingle();
            _ = reader.ReadSingle();
            _ = reader.ReadSingle();
            _ = reader.ReadInt32Array();
            if (hasAdditionalCurveIndexArray)
            {
                _ = reader.ReadInt32Array();
            }
            outMs.Write(objBytes, checked((int)muscleMidStart), checked((int)(reader.Position - muscleMidStart)));

            // Skip old m_ValueArrayDelta + optional m_ValueArrayReferencePose (5.3+) and write empty
            int oldDeltaCount = reader.ReadInt32();
            reader.CheckArrayLength(oldDeltaCount);
            for (int i = 0; i < oldDeltaCount; i++) _ = new ValueDelta(reader);
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
            if (hasRefPose)
            {
                _ = reader.ReadSingleArray();
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
            }

            // MuscleClip boolean flags (update m_LoopTime when >= 4.3, preserve all others)
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_Mirror
            if (hasLoopTime)
            {
                _ = reader.ReadBoolean();
                outMs.WriteByte(settings.LoopTime ? (byte)1 : (byte)0); // m_LoopTime
            }
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_LoopBlend
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_LoopBlendOrientation
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_LoopBlendPositionY
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_LoopBlendPositionXZ
            if (hasStartAtOrigin) outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_StartAtOrigin
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_KeepOriginalOrientation
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_KeepOriginalPositionY
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_KeepOriginalPositionXZ
            outMs.WriteByte(reader.ReadBoolean() ? (byte)1 : (byte)0); // m_HeightFromFeet
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }

        // m_ClipBindingConstant (4.3+)
        if (profile.HasAnimationClipClipBindingConstant)
        {
            int oldBindingCount = reader.ReadInt32();
            reader.CheckArrayLength(oldBindingCount);
            for (int i = 0; i < oldBindingCount; i++) _ = new GenericBinding(reader);

            EndianWriteHelper.WriteInt32(outMs, settings.GenericBindings.Count, isBigEndian);
            foreach (var b in settings.GenericBindings)
            {
                EndianWriteHelper.WriteUInt32(outMs, b.PathHash, isBigEndian);
                EndianWriteHelper.WriteUInt32(outMs, b.Attribute, isBigEndian);
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian); // script.m_FileID
                if (hasPPtr64BitPathId) EndianWriteHelper.WriteInt64(outMs, 0L, isBigEndian); // script.m_PathID
                else EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                if (bindingTypeIsInt) EndianWriteHelper.WriteInt32(outMs, (int)b.TypeId, isBigEndian);
                else EndianWriteHelper.WriteUInt16(outMs, checked((ushort)(int)b.TypeId), isBigEndian);
                outMs.WriteByte(b.CustomType);
                outMs.WriteByte(b.IsPPtrCurve);
                if (bindingHasIsIntCurve) outMs.WriteByte(b.IsIntCurve);
                if (bindingHasIsSerRefCurve) outMs.WriteByte(b.IsSerializeReferenceCurve);
                if (bindingHasMetaData) EndianWriteHelper.WriteUInt16(outMs, 0, isBigEndian);
                EndianWriteHelper.WriteAlign4(outMs);
            }

            // Preserve pptrCurveMapping verbatim
            long pptrMapStart = reader.Position;
            int oldPptrMapCount = reader.ReadInt32();
            reader.CheckArrayLength(oldPptrMapCount);
            for (int i = 0; i < oldPptrMapCount; i++) _ = new PPtr<Object>(reader);
            outMs.Write(objBytes, checked((int)pptrMapStart), checked((int)(reader.Position - pptrMapStart)));
        }

        // m_HasGenericRootTransform, m_HasMotionFloatCurves (2018.3+)
        if (hasGenericRootFlags)
        {
            _ = reader.ReadBoolean();
            _ = reader.ReadBoolean();
            reader.AlignStream();
            outMs.WriteByte(settings.HasGenericRootTransform ? (byte)1 : (byte)0);
            outMs.WriteByte(0);
            EndianWriteHelper.WriteAlign4(outMs);
        }

        // m_Events (preserve verbatim)
        long eventsStart = reader.Position;
        int oldEventCount = reader.ReadInt32();
        reader.CheckArrayLength(oldEventCount);
        for (int i = 0; i < oldEventCount; i++) _ = new AnimationEvent(reader);
        if (profile.Major >= 2017) reader.AlignStream();
        outMs.Write(objBytes, checked((int)eventsStart), checked((int)(reader.Position - eventsStart)));
        if (profile.Major >= 2017) EndianWriteHelper.WriteAlign4(outMs);

        if (reader.Position != localInfo.byteSize)
        {
            throw new InvalidDataException($"AnimationClip binary serializer consumed {reader.Position} of {localInfo.byteSize} bytes.");
        }

        return outMs.ToArray();
    }

    private static void WriteQuaternionCurvesBinary(
        MemoryStream outMs,
        IReadOnlyList<AnimationQuaternionCurve> curves,
        bool hasWeightedMode,
        bool hasRotationOrder,
        bool isBigEndian)
    {
        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                WriteQuaternion(outMs, k.Value, isBigEndian);
                WriteQuaternion(outMs, k.InSlope, isBigEndian);
                WriteQuaternion(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                    WriteQuaternion(outMs, new Quaternion(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                    WriteQuaternion(outMs, new Quaternion(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            if (hasRotationOrder) EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
        }
    }

    private static void WriteVector3CurvesBinary(
        MemoryStream outMs,
        IReadOnlyList<AnimationVector3Curve> curves,
        bool hasWeightedMode,
        bool hasRotationOrder,
        bool isBigEndian)
    {
        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                WriteVector3(outMs, k.Value, isBigEndian);
                WriteVector3(outMs, k.InSlope, isBigEndian);
                WriteVector3(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                    WriteVector3(outMs, new Vector3(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                    WriteVector3(outMs, new Vector3(DefaultTangentWeight, DefaultTangentWeight, DefaultTangentWeight), isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            if (hasRotationOrder) EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
        }
    }

    private static void WriteFloatCurvesBinary(
        MemoryStream outMs,
        IReadOnlyList<AnimationFloatCurve> curves,
        bool hasWeightedMode,
        bool hasRotationOrder,
        bool hasCurveFlags,
        bool hasPPtr64BitPathId,
        bool isBigEndian)
    {
        EndianWriteHelper.WriteInt32(outMs, curves.Count, isBigEndian);
        foreach (var c in curves)
        {
            EndianWriteHelper.WriteInt32(outMs, c.Keyframes.Count, isBigEndian);
            foreach (var k in c.Keyframes)
            {
                EndianWriteHelper.WriteSingle(outMs, k.Time, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.Value, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.InSlope, isBigEndian);
                EndianWriteHelper.WriteSingle(outMs, k.OutSlope, isBigEndian);
                if (hasWeightedMode)
                {
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                    EndianWriteHelper.WriteSingle(outMs, DefaultTangentWeight, isBigEndian);
                    EndianWriteHelper.WriteSingle(outMs, DefaultTangentWeight, isBigEndian);
                }
            }
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, 2, isBigEndian);
            if (hasRotationOrder) EndianWriteHelper.WriteInt32(outMs, 4, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, c.Attribute, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, c.Path, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, (int)c.ClassId, isBigEndian);
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
            if (hasPPtr64BitPathId) EndianWriteHelper.WriteInt64(outMs, 0L, isBigEndian);
            else EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
            if (hasCurveFlags) EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
        }
    }

    private static void VerifyAnimationClipOnDisk(
        string path,
        long pathId,
        AnimationClipReplacementSpec expected,
        ResolvedClipSettings settings)
    {
        using var am = new AssetsManager { InstanceLogger = new DummyLogger() };
        am.LoadFiles(path);

        SerializedFile? ownerFile = null;
        AnimationClip? clip = null;
        foreach (var sf in am.assetsFileList)
        {
            var found = sf.Objects.OfType<AnimationClip>().SingleOrDefault(a => a.m_PathID == pathId);
            if (found != null)
            {
                ownerFile = sf;
                clip = found;
                break;
            }
        }

        if (clip == null || ownerFile == null)
        {
            throw new InvalidDataException($"Edited AnimationClip PathID {pathId} not found during read-back verification.");
        }

        var profile = UnityFormatProfile.FromSerializedFile(ownerFile);

        if (!string.Equals(clip.m_Name, settings.ClipName, StringComparison.Ordinal)
            || MathF.Abs(clip.m_SampleRate - settings.SampleRate) > 1e-4f
            || clip.m_WrapMode != settings.WrapMode
            || clip.m_Legacy != settings.Legacy
            || (profile.HasAnimationClipV4AnimationType && clip.m_AnimationType != settings.AnimationType)
            || clip.m_Compressed != settings.ExpectedCompressed)
        {
            throw new InvalidDataException("Edited AnimationClip header metadata failed read-back verification.");
        }

        if (clip.m_MuscleClip != null)
        {
            bool loopTimeMismatch = profile.HasAnimationClipUseHighQualityCurve
                && clip.m_MuscleClip.m_LoopTime != settings.LoopTime;
            if (MathF.Abs(clip.m_MuscleClip.m_StopTime - settings.StopTime) > 1e-4f
                || loopTimeMismatch
                || clip.m_MuscleClip.m_Clip.m_StreamedClip.curveCount != 0
                || clip.m_MuscleClip.m_Clip.m_DenseClip.m_CurveCount != 0
                || (clip.m_MuscleClip.m_Clip.m_ConstantClip?.data.Length ?? 0) != 0)
            {
                throw new InvalidDataException("Edited AnimationClip m_MuscleClip state failed read-back verification.");
            }
        }

        if (clip.m_ClipBindingConstant != null)
        {
            var actualBindings = clip.m_ClipBindingConstant.genericBindings;
            if (actualBindings.Length != settings.GenericBindings.Count)
            {
                throw new InvalidDataException(
                    $"Edited AnimationClip GenericBinding count mismatch ({actualBindings.Length} vs {settings.GenericBindings.Count}).");
            }
            for (int i = 0; i < actualBindings.Length; i++)
            {
                var actual = actualBindings[i];
                var exp = settings.GenericBindings[i];
                if (actual.path != exp.PathHash
                    || actual.attribute != exp.Attribute
                    || actual.typeID != exp.TypeId
                    || actual.customType != exp.CustomType
                    || actual.isPPtrCurve != exp.IsPPtrCurve)
                {
                    throw new InvalidDataException(
                        $"Edited AnimationClip GenericBinding[{i}] failed read-back verification (typeID={actual.typeID} vs {exp.TypeId}).");
                }
            }
        }

        VerifyVector3Curves(clip.m_PositionCurves, expected.PositionCurves, "Position");
        VerifyQuaternionCurves(clip.m_RotationCurves, expected.RotationCurves);
        VerifyVector3Curves(clip.m_EulerCurves, expected.EulerCurves, "Euler");
        VerifyVector3Curves(clip.m_ScaleCurves, expected.ScaleCurves, "Scale");
        VerifyFloatCurves(clip.m_FloatCurves, expected.FloatCurves);

        if (clip.m_CompressedRotationCurves.Length != settings.ExpectedCompressedRotationCurveCount)
        {
            throw new InvalidDataException(
                $"Edited AnimationClip compressed rotation curve count mismatch ({clip.m_CompressedRotationCurves.Length} vs {settings.ExpectedCompressedRotationCurveCount}).");
        }

        // Verify exact byte consumption for both binary AnimationClip parser and TypeTree reader
        if (ownerFile.ObjectInfoDic.TryGetValue(pathId, out var info))
        {
            var reader = new ObjectReader(ownerFile.reader, ownerFile, info);
            reader.Reset();
            _ = new AnimationClip(reader);
            if (reader.Position - info.byteStart != info.byteSize)
            {
                throw new InvalidDataException(
                    $"Edited AnimationClip binary parser consumed {reader.Position - info.byteStart} of {info.byteSize} bytes.");
            }

            if (info.serializedType?.m_Type is { m_Nodes.Count: > 0 } typeTree)
            {
                reader.Reset();
                TypeTreeHelper.ReadType(typeTree, reader);
                if (reader.Position - info.byteStart != info.byteSize)
                {
                    throw new InvalidDataException(
                        $"Edited AnimationClip TypeTree consumed {reader.Position - info.byteStart} of {info.byteSize} bytes.");
                }
            }
        }
    }

    private static void VerifyVector3Curves(Vector3Curve[] actual, IReadOnlyList<AnimationVector3Curve> expected, string kind)
    {
        if (actual.Length != expected.Count)
        {
            throw new InvalidDataException($"Edited AnimationClip {kind} curve count mismatch ({actual.Length} vs {expected.Count}).");
        }
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(actual[i].path, expected[i].Path, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Edited AnimationClip {kind} curve[{i}] path mismatch.");
            }
            var actualKeys = actual[i].curve.m_Curve;
            var expectedKeys = expected[i].Keyframes;
            if (actualKeys.Length != expectedKeys.Count)
            {
                throw new InvalidDataException($"Edited AnimationClip {kind} curve[{i}] keyframe count mismatch.");
            }
            for (int k = 0; k < expectedKeys.Count; k++)
            {
                if (MathF.Abs(actualKeys[k].time - expectedKeys[k].Time) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.X - expectedKeys[k].Value.X) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.Y - expectedKeys[k].Value.Y) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.Z - expectedKeys[k].Value.Z) > 1e-5f)
                {
                    throw new InvalidDataException($"Edited AnimationClip {kind} curve[{i}] keyframe[{k}] failed read-back verification.");
                }
            }
        }
    }

    private static void VerifyQuaternionCurves(QuaternionCurve[] actual, IReadOnlyList<AnimationQuaternionCurve> expected)
    {
        if (actual.Length != expected.Count)
        {
            throw new InvalidDataException($"Edited AnimationClip Rotation curve count mismatch ({actual.Length} vs {expected.Count}).");
        }
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(actual[i].path, expected[i].Path, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Edited AnimationClip Rotation curve[{i}] path mismatch.");
            }
            var actualKeys = actual[i].curve.m_Curve;
            var expectedKeys = expected[i].Keyframes;
            if (actualKeys.Length != expectedKeys.Count)
            {
                throw new InvalidDataException($"Edited AnimationClip Rotation curve[{i}] keyframe count mismatch.");
            }
            for (int k = 0; k < expectedKeys.Count; k++)
            {
                if (MathF.Abs(actualKeys[k].time - expectedKeys[k].Time) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.X - expectedKeys[k].Value.X) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.Y - expectedKeys[k].Value.Y) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.Z - expectedKeys[k].Value.Z) > 1e-5f
                    || MathF.Abs(actualKeys[k].value.W - expectedKeys[k].Value.W) > 1e-5f)
                {
                    throw new InvalidDataException($"Edited AnimationClip Rotation curve[{i}] keyframe[{k}] failed read-back verification.");
                }
            }
        }
    }

    private static void VerifyFloatCurves(FloatCurve[] actual, IReadOnlyList<AnimationFloatCurve> expected)
    {
        if (actual.Length != expected.Count)
        {
            throw new InvalidDataException($"Edited AnimationClip Float curve count mismatch ({actual.Length} vs {expected.Count}).");
        }
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(actual[i].path, expected[i].Path, StringComparison.Ordinal)
                || !string.Equals(actual[i].attribute, expected[i].Attribute, StringComparison.Ordinal)
                || actual[i].classID != expected[i].ClassId)
            {
                throw new InvalidDataException($"Edited AnimationClip Float curve[{i}] metadata mismatch.");
            }
            var actualKeys = actual[i].curve.m_Curve;
            var expectedKeys = expected[i].Keyframes;
            if (actualKeys.Length != expectedKeys.Count)
            {
                throw new InvalidDataException($"Edited AnimationClip Float curve[{i}] keyframe count mismatch.");
            }
            for (int k = 0; k < expectedKeys.Count; k++)
            {
                if (MathF.Abs(actualKeys[k].time - expectedKeys[k].Time) > 1e-5f
                    || MathF.Abs(actualKeys[k].value - expectedKeys[k].Value) > 1e-5f)
                {
                    throw new InvalidDataException($"Edited AnimationClip Float curve[{i}] keyframe[{k}] failed read-back verification.");
                }
            }
        }
    }

    private static bool HasDescendantNamed(List<TypeTreeNode> nodes, int start, int end, string name)
    {
        for (int i = start + 1; i < end; i++)
        {
            if (nodes[i].m_Name == name)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPathId64Bit(List<TypeTreeNode> nodes, int start, int end, bool defaultValue = true)
    {
        for (int i = start + 1; i < end; i++)
        {
            if (nodes[i].m_Name == "m_PathID")
            {
                return nodes[i].m_Type is "SInt64" or "long long" or "UInt64" or "unsigned long long";
            }
        }
        return defaultValue;
    }

    private static void WriteZeroPrimitive(Stream outMs, TypeTreeNode node, bool isBigEndian)
    {
        switch (node.m_Type)
        {
            case "SInt8":
            case "UInt8":
            case "bool":
                outMs.WriteByte(0);
                break;
            case "SInt16":
            case "short":
            case "UInt16":
            case "unsigned short":
                EndianWriteHelper.WriteUInt16(outMs, 0, isBigEndian);
                break;
            case "SInt32":
            case "int":
            case "UInt32":
            case "unsigned int":
            case "Type*":
            case "float":
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                break;
            case "SInt64":
            case "long long":
            case "UInt64":
            case "unsigned long long":
            case "FileSize":
            case "double":
                EndianWriteHelper.WriteInt64(outMs, 0L, isBigEndian);
                break;
            default:
                if (node.m_ByteSize > 0)
                {
                    EndianWriteHelper.WriteZeroBytes(outMs, node.m_ByteSize);
                }
                break;
        }
    }

    private static uint ComputeUnityCrc32(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0u;
        }
        var crc = new SevenZip.CRC();
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        crc.Update(bytes, 0, (uint)bytes.Length);
        return crc.GetDigest();
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
            return false;
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
            return false;
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return AllowBigEndianForHeader(header);
    }

    private static void AlignOutputIfNeeded(Stream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0)
        {
            EndianWriteHelper.WriteAlign4(outMs);
        }
    }

    private static void AlignVectorOutputIfNeeded(List<TypeTreeNode> nodes, int vectorNodeIndex, Stream outMs)
    {
        bool align = (nodes[vectorNodeIndex].m_MetaFlag & 0x4000) != 0
            || (vectorNodeIndex + 1 < nodes.Count
                && nodes[vectorNodeIndex + 1].m_Type == "Array"
                && (nodes[vectorNodeIndex + 1].m_MetaFlag & 0x4000) != 0);
        if (align)
        {
            EndianWriteHelper.WriteAlign4(outMs);
        }
    }

    private static void WriteVector3(Stream s, Vector3 value, bool isBigEndian)
    {
        EndianWriteHelper.WriteSingle(s, value.X, isBigEndian);
        EndianWriteHelper.WriteSingle(s, value.Y, isBigEndian);
        EndianWriteHelper.WriteSingle(s, value.Z, isBigEndian);
    }

    private static void WriteQuaternion(Stream s, Quaternion value, bool isBigEndian)
    {
        EndianWriteHelper.WriteSingle(s, value.X, isBigEndian);
        EndianWriteHelper.WriteSingle(s, value.Y, isBigEndian);
        EndianWriteHelper.WriteSingle(s, value.Z, isBigEndian);
        EndianWriteHelper.WriteSingle(s, value.W, isBigEndian);
    }
}
