#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SkiaSharp;

namespace AssetStudio.Live2D;

public readonly record struct CubismColorRgba(float R, float G, float B, float A)
{
    public static readonly CubismColorRgba White = new(1f, 1f, 1f, 1f);
    public static readonly CubismColorRgba TransparentBlack = new(0f, 0f, 0f, 0f);

    public bool IsDefaultMultiply =>
        MathF.Abs(R - 1f) < 1e-4f
        && MathF.Abs(G - 1f) < 1e-4f
        && MathF.Abs(B - 1f) < 1e-4f
        && MathF.Abs(A - 1f) < 1e-4f;

    public bool IsDefaultScreen =>
        MathF.Abs(R) < 1e-4f
        && MathF.Abs(G) < 1e-4f
        && MathF.Abs(B) < 1e-4f;
}

public sealed record CubismDrawableColorOverride(
    CubismColorRgba MultiplyColor,
    CubismColorRgba ScreenColor);

public sealed record CubismMoc3Capabilities(
    byte FormatVersion,
    string CubismGeneration,
    bool IsVerifiedVersion,
    bool SupportsInvertedMasks,
    bool SupportsMultiplyScreenColor,
    bool SupportsBlendShapes,
    bool HasSectionTable,
    bool HasDecodedGeometry,
    int ParameterCount,
    int PartCount,
    int DrawableCount,
    int MaxReferencedTextureIndex,
    int BlendShapeParameterBindingCount,
    int BlendShapeKeyformBindingCount,
    int BlendShapeDrawableCount,
    int MultiplyColorEntryCount,
    int ScreenColorEntryCount,
    IReadOnlyList<string> Diagnostics);

public sealed record Live2DExpressionParam(string Id, float Value, string Blend);

public sealed class Live2DExpressionData
{
    public string Name { get; init; } = string.Empty;
    public float FadeInTime { get; init; } = 0.5f;
    public float FadeOutTime { get; init; } = 0.5f;
    public IReadOnlyList<Live2DExpressionParam> Parameters { get; init; } = Array.Empty<Live2DExpressionParam>();
}

public sealed class Live2DMotionCurveData
{
    public string Target { get; init; } = "Parameter";
    public string Id { get; init; } = string.Empty;
    public double[] Segments { get; init; } = Array.Empty<double>();
    public double? FadeInTime { get; init; }
    public double? FadeOutTime { get; init; }
}

public sealed class Live2DMotionData
{
    public string Name { get; init; } = string.Empty;
    public double Duration { get; init; }
    public double Fps { get; init; } = 30.0;
    public bool Loop { get; init; } = true;
    public bool AreBeziersRestricted { get; init; } = true;
    public double? FadeInTime { get; init; }
    public double? FadeOutTime { get; init; }
    public IReadOnlyList<Live2DMotionCurveData> Curves { get; init; } = Array.Empty<Live2DMotionCurveData>();
    public IReadOnlyList<CubismMotionUserData> UserData { get; init; } = Array.Empty<CubismMotionUserData>();
}

public sealed class Live2DEvaluatedPose
{
    public IReadOnlyDictionary<string, float> ParameterValues { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, float> PartOpacities { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, float> BlendShapeWeights { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);
    public float ModelOpacity { get; init; } = 1f;
}

/// <summary>
/// Pure-C# interactive Live2D Cubism 3/4/5.x evaluator and SkiaSharp 2D mesh renderer (zero native Cubism SDK DLLs,
/// cross-platform across Windows/Linux/macOS). Evaluates .motion3.json curves (Linear, Cubic Bezier, Stepped,
/// InverseStepped), .exp3.json expressions (Add/Multiply/Overwrite), Cubism 4.2/5.x Multiply/Screen colors and
/// BlendShape weights, interactive pointer gaze, and parameter overrides, then composites sorted ArtMesh drawables
/// via SkiaSharp textured triangle meshes.
/// </summary>
public static class Live2DInteractiveEvaluator
{
    private const int SectionTableOffset = 64;

    public static bool TryInspectMoc3Capabilities(
        ReadOnlySpan<byte> data,
        out CubismMoc3Capabilities? capabilities,
        out string? error)
    {
        capabilities = null;
        if (!CubismMoc3Parser.TryParse(data, out var header, out error) || header == null)
        {
            return false;
        }

        var diagnostics = new List<string>();
        if (!string.IsNullOrWhiteSpace(header.Warning))
        {
            diagnostics.Add(header.Warning!);
        }

        string generation = header.FormatVersion switch
        {
            1 or 2 => "Cubism 3",
            3 or 4 => "Cubism 4",
            5 => "Cubism 5",
            _ => "Unverified"
        };

        bool supportsInvertedMasks = header.FormatVersion >= 3;
        bool supportsMultiplyScreenColor = header.FormatVersion >= 4;
        bool supportsBlendShapes = header.FormatVersion >= 5;
        bool hasSectionTable = data.Length >= SectionTableOffset + 21 * 4;

        CubismMoc3ModelReader.TryReadModel(data, out var model, out _);
        if (model != null)
        {
            foreach (var d in model.Diagnostics)
            {
                if (!diagnostics.Contains(d, StringComparer.Ordinal))
                {
                    diagnostics.Add(d);
                }
            }
        }

        int paramCount = model?.Parameters.Count ?? 0;
        int partCount = model?.Parts.Count ?? 0;
        int drawableCount = model?.Drawables.Count ?? 0;
        int maxTexIndex = drawableCount > 0 ? model!.Drawables.Max(static d => d.TextureIndex) : -1;

        int blendShapeKeyformBindingCount = 0;
        int blendShapeParamBindingCount = 0;
        int blendShapeDrawableCount = 0;
        int multiplyColorEntryCount = 0;
        int screenColorEntryCount = 0;

        if (hasSectionTable && header.IsVerifiedVersion)
        {
            bool be = header.IsBigEndian;
            uint countInfoOff = ReadUInt32(data, SectionTableOffset + 0 * 4, be);
            if (TryGetSectionLayout(data, be, countInfoOff, out int sectionSlotCount, out int countInfoSlots))
            {
                int artMeshKeyformCount = countInfoSlots >= 10
                    ? ClampCount(ReadUInt32(data, (int)countInfoOff + 9 * 4, be), 262144)
                    : 0;

                if (supportsMultiplyScreenColor && sectionSlotCount >= 27 && artMeshKeyformCount > 0)
                {
                    uint mulSecOff = ReadUInt32(data, SectionTableOffset + 25 * 4, be);
                    if (HasValidRgbColorSection(data, mulSecOff, artMeshKeyformCount, be))
                    {
                        multiplyColorEntryCount = artMeshKeyformCount;
                    }

                    uint scrSecOff = ReadUInt32(data, SectionTableOffset + 26 * 4, be);
                    if (HasValidRgbColorSection(data, scrSecOff, artMeshKeyformCount, be))
                    {
                        screenColorEntryCount = artMeshKeyformCount;
                    }
                }

                if (supportsBlendShapes && countInfoSlots >= 27)
                {
                    blendShapeKeyformBindingCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 23 * 4, be), 262144);
                    blendShapeParamBindingCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 24 * 4, be), 65536);
                    int bsWarp = ClampCount(ReadUInt32(data, (int)countInfoOff + 25 * 4, be), 65536);
                    int bsArtMesh = ClampCount(ReadUInt32(data, (int)countInfoOff + 26 * 4, be), 65536);
                    int bsParts = countInfoSlots >= 31
                        ? ClampCount(ReadUInt32(data, (int)countInfoOff + 30 * 4, be), 65536)
                        : 0;
                    blendShapeDrawableCount = bsWarp + bsArtMesh + bsParts;
                }
            }
        }

        capabilities = new CubismMoc3Capabilities(
            FormatVersion: header.FormatVersion,
            CubismGeneration: generation,
            IsVerifiedVersion: header.IsVerifiedVersion,
            SupportsInvertedMasks: supportsInvertedMasks,
            SupportsMultiplyScreenColor: supportsMultiplyScreenColor,
            SupportsBlendShapes: supportsBlendShapes,
            HasSectionTable: hasSectionTable,
            HasDecodedGeometry: model?.HasDecodedGeometry ?? false,
            ParameterCount: paramCount,
            PartCount: partCount,
            DrawableCount: drawableCount,
            MaxReferencedTextureIndex: maxTexIndex,
            BlendShapeParameterBindingCount: blendShapeParamBindingCount,
            BlendShapeKeyformBindingCount: blendShapeKeyformBindingCount,
            BlendShapeDrawableCount: blendShapeDrawableCount,
            MultiplyColorEntryCount: multiplyColorEntryCount,
            ScreenColorEntryCount: screenColorEntryCount,
            Diagnostics: diagnostics);
        return true;
    }

    public static bool TryExtractDrawableColors(
        ReadOnlySpan<byte> data,
        CubismMoc3ModelData model,
        out IReadOnlyDictionary<string, CubismDrawableColorOverride> overrides)
    {
        var result = new Dictionary<string, CubismDrawableColorOverride>(StringComparer.Ordinal);
        overrides = result;

        if (model == null || !model.Header.IsVerifiedVersion || model.Header.FormatVersion < 4 || !model.HasDecodedGeometry)
        {
            return false;
        }

        if (data.Length < SectionTableOffset + 27 * 4)
        {
            return false;
        }

        bool be = model.Header.IsBigEndian;
        uint countInfoOff = ReadUInt32(data, SectionTableOffset + 0 * 4, be);
        if (!TryGetSectionLayout(data, be, countInfoOff, out int sectionSlotCount, out int countInfoSlots)
            || sectionSlotCount < 27
            || countInfoSlots < 10)
        {
            return false;
        }

        int artMeshCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 4 * 4, be), 8192);
        int artMeshKeyformCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 9 * 4, be), 262144);
        if (artMeshCount <= 0 || artMeshKeyformCount <= 0)
        {
            return false;
        }

        uint artMeshesOff = ReadUInt32(data, SectionTableOffset + 8 * 4, be);
        uint mulSecOff = ReadUInt32(data, SectionTableOffset + 25 * 4, be);
        uint scrSecOff = ReadUInt32(data, SectionTableOffset + 26 * 4, be);

        bool hasMul = TryReadRgbColorSection(data, mulSecOff, artMeshKeyformCount, be, out var mulR, out var mulG, out var mulB);
        bool hasScr = TryReadRgbColorSection(data, scrSecOff, artMeshKeyformCount, be, out var scrR, out var scrG, out var scrB);
        if (!hasMul && !hasScr)
        {
            return false;
        }

        uint kfBeginOff = artMeshesOff > 0 && artMeshesOff <= (uint)data.Length - 4 * 4
            ? ReadUInt32(data, (int)artMeshesOff + 3 * 4, be)
            : 0;
        bool hasKfBegins = IsRangeValid(data, kfBeginOff, (long)artMeshCount * 4);

        int limit = Math.Min(model.Drawables.Count, artMeshCount);
        for (int i = 0; i < limit; i++)
        {
            int kfIdx = hasKfBegins ? ReadInt32(data, (int)kfBeginOff + i * 4, be) : i;
            if ((uint)kfIdx >= (uint)artMeshKeyformCount)
            {
                continue;
            }

            var mul = hasMul
                ? new CubismColorRgba(
                    ClampFinite(mulR[kfIdx], 0f, 4f, 1f),
                    ClampFinite(mulG[kfIdx], 0f, 4f, 1f),
                    ClampFinite(mulB[kfIdx], 0f, 4f, 1f),
                    1f)
                : CubismColorRgba.White;

            var scr = hasScr
                ? new CubismColorRgba(
                    ClampFinite(scrR[kfIdx], 0f, 1f, 0f),
                    ClampFinite(scrG[kfIdx], 0f, 1f, 0f),
                    ClampFinite(scrB[kfIdx], 0f, 1f, 0f),
                    1f)
                : CubismColorRgba.TransparentBlack;

            if (!mul.IsDefaultMultiply || !scr.IsDefaultScreen)
            {
                result[model.Drawables[i].Id] = new CubismDrawableColorOverride(mul, scr);
            }
        }

        return result.Count > 0;
    }

    public static bool TryParseExpressionJson(string name, string json, out Live2DExpressionData? expression)
    {
        expression = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            float fadeIn = root.TryGetProperty("FadeInTime", out var fi) && fi.ValueKind == JsonValueKind.Number ? fi.GetSingle() : 0.5f;
            float fadeOut = root.TryGetProperty("FadeOutTime", out var fo) && fo.ValueKind == JsonValueKind.Number ? fo.GetSingle() : 0.5f;

            var list = new List<Live2DExpressionParam>();
            if (root.TryGetProperty("Parameters", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pArr.EnumerateArray())
                {
                    if (!item.TryGetProperty("Id", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                    string id = idEl.GetString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    float val = item.TryGetProperty("Value", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetSingle() : 0f;
                    string blend = item.TryGetProperty("Blend", out var bEl) && bEl.ValueKind == JsonValueKind.String ? (bEl.GetString() ?? "Add") : "Add";
                    list.Add(new Live2DExpressionParam(id, val, blend));
                }
            }

            expression = new Live2DExpressionData
            {
                Name = name,
                FadeInTime = fadeIn,
                FadeOutTime = fadeOut,
                Parameters = list
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseMotionJson(string name, string json, out Live2DMotionData? motion)
    {
        motion = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            double duration = 0.0;
            double fps = 30.0;
            bool loop = true;
            bool areBeziersRestricted = true;
            double? metaFadeIn = null;
            double? metaFadeOut = null;
            if (root.TryGetProperty("Meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                if (meta.TryGetProperty("Duration", out var d) && d.ValueKind == JsonValueKind.Number) duration = d.GetDouble();
                if (meta.TryGetProperty("Fps", out var f) && f.ValueKind == JsonValueKind.Number) fps = f.GetDouble();
                if (meta.TryGetProperty("Loop", out var l) && (l.ValueKind == JsonValueKind.True || l.ValueKind == JsonValueKind.False)) loop = l.GetBoolean();
                if (meta.TryGetProperty("AreBeziersRestricted", out var abr) && (abr.ValueKind == JsonValueKind.True || abr.ValueKind == JsonValueKind.False)) areBeziersRestricted = abr.GetBoolean();
                if (meta.TryGetProperty("FadeInTime", out var fi) && fi.ValueKind == JsonValueKind.Number) metaFadeIn = fi.GetDouble();
                if (meta.TryGetProperty("FadeOutTime", out var fo) && fo.ValueKind == JsonValueKind.Number) metaFadeOut = fo.GetDouble();
            }

            var curves = new List<Live2DMotionCurveData>();
            if (root.TryGetProperty("Curves", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cArr.EnumerateArray())
                {
                    string target = c.TryGetProperty("Target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "Parameter") : "Parameter";
                    string id = c.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? string.Empty) : string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (!c.TryGetProperty("Segments", out var sEl) || sEl.ValueKind != JsonValueKind.Array) continue;
                    double? curveFadeIn = c.TryGetProperty("FadeInTime", out var cfi) && cfi.ValueKind == JsonValueKind.Number ? cfi.GetDouble() : null;
                    double? curveFadeOut = c.TryGetProperty("FadeOutTime", out var cfo) && cfo.ValueKind == JsonValueKind.Number ? cfo.GetDouble() : null;
                    var segs = new List<double>();
                    foreach (var n in sEl.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.Number) segs.Add(n.GetDouble());
                    }
                    if (segs.Count >= 2)
                    {
                        curves.Add(new Live2DMotionCurveData
                        {
                            Target = target,
                            Id = id,
                            Segments = segs.ToArray(),
                            FadeInTime = curveFadeIn,
                            FadeOutTime = curveFadeOut
                        });
                    }
                }
            }

            var userData = new List<CubismMotionUserData>();
            if (root.TryGetProperty("UserData", out var udArr) && udArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in udArr.EnumerateArray())
                {
                    if (u.ValueKind != JsonValueKind.Object) continue;
                    double t = u.TryGetProperty("Time", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetDouble() : 0.0;
                    string val = u.TryGetProperty("Value", out var vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrEmpty(val))
                    {
                        userData.Add(new CubismMotionUserData(t, val));
                    }
                }
            }

            motion = new Live2DMotionData
            {
                Name = name,
                Duration = Math.Max(0.0, duration),
                Fps = fps > 0.0 ? fps : 30.0,
                Loop = loop,
                AreBeziersRestricted = areBeziersRestricted,
                FadeInTime = metaFadeIn,
                FadeOutTime = metaFadeOut,
                Curves = curves,
                UserData = userData
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static double EvaluateMotionCurve(double[] segments, double time)
    {
        if (segments.Length < 2) return 0.0;

        double t0 = segments[0];
        double v0 = segments[1];
        if (time <= t0 || segments.Length < 5)
        {
            return v0;
        }

        int i = 2;
        while (i < segments.Length)
        {
            int segType = (int)Math.Round(segments[i]);
            switch (segType)
            {
                case 0: // Linear: [0, t1, v1]
                    if (i + 2 >= segments.Length) return v0;
                    double linT1 = segments[i + 1];
                    double linV1 = segments[i + 2];
                    if (time <= linT1)
                    {
                        double u = linT1 > t0 ? (time - t0) / (linT1 - t0) : 1.0;
                        return v0 + (linV1 - v0) * Math.Clamp(u, 0.0, 1.0);
                    }
                    t0 = linT1;
                    v0 = linV1;
                    i += 3;
                    break;

                case 1: // Cubic Bezier: [1, c1t, c1v, c2t, c2v, t1, v1]
                    if (i + 6 >= segments.Length) return v0;
                    double c1t = segments[i + 1], c1v = segments[i + 2];
                    double c2t = segments[i + 3], c2v = segments[i + 4];
                    double bezT1 = segments[i + 5], bezV1 = segments[i + 6];
                    if (time <= bezT1)
                    {
                        double u = SolveCubicBezierTime(t0, c1t, c2t, bezT1, time);
                        return EvalCubicBezier(v0, c1v, c2v, bezV1, u);
                    }
                    t0 = bezT1;
                    v0 = bezV1;
                    i += 7;
                    break;

                case 2: // Stepped: [2, t1, v1]
                    if (i + 2 >= segments.Length) return v0;
                    double stT1 = segments[i + 1];
                    double stV1 = segments[i + 2];
                    if (time < stT1) return v0;
                    t0 = stT1;
                    v0 = stV1;
                    i += 3;
                    break;

                case 3: // InverseStepped: [3, t1, v1]
                    if (i + 2 >= segments.Length) return v0;
                    double invT1 = segments[i + 1];
                    double invV1 = segments[i + 2];
                    if (time <= invT1) return invV1;
                    t0 = invT1;
                    v0 = invV1;
                    i += 3;
                    break;

                default:
                    return v0;
            }
        }

        return v0;
    }

    public static Live2DEvaluatedPose EvaluatePose(
        CubismMoc3ModelData model,
        Live2DMotionData? motion,
        double timeSeconds,
        Live2DExpressionData? expression,
        IReadOnlyDictionary<string, float>? manualOverrides = null,
        bool enableGaze = false,
        float gazeX = 0f,
        float gazeY = 0f)
    {
        var paramVals = new Dictionary<string, float>(StringComparer.Ordinal);
        var paramSpecs = new Dictionary<string, CubismParameterSpec>(StringComparer.Ordinal);
        foreach (var p in model.Parameters)
        {
            paramVals[p.Id] = p.DefaultValue;
            paramSpecs[p.Id] = p;
        }

        var partOpacities = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var part in model.Parts)
        {
            partOpacities[part.Id] = part.DefaultOpacity;
        }

        float modelOpacity = 1f;
        float? modelEyeBlink = null;
        float? modelLipSync = null;

        // 1. Evaluate active motion curves
        if (motion != null)
        {
            double sampleTime;
            if (motion.Duration > 0.0 && motion.Loop)
            {
                sampleTime = ((timeSeconds % motion.Duration) + motion.Duration) % motion.Duration;
            }
            else
            {
                sampleTime = Math.Clamp(timeSeconds, 0.0, motion.Duration);
            }

            foreach (var curve in motion.Curves)
            {
                float val = (float)EvaluateMotionCurve(curve.Segments, sampleTime);
                if (string.Equals(curve.Target, "PartOpacity", StringComparison.OrdinalIgnoreCase))
                {
                    partOpacities[curve.Id] = Math.Clamp(val, 0f, 1f);
                }
                else if (string.Equals(curve.Target, "Model", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(curve.Id, "Opacity", StringComparison.OrdinalIgnoreCase))
                    {
                        modelOpacity = Math.Clamp(val, 0f, 1f);
                    }
                    else if (string.Equals(curve.Id, "EyeBlink", StringComparison.OrdinalIgnoreCase))
                    {
                        modelEyeBlink = val;
                    }
                    else if (string.Equals(curve.Id, "LipSync", StringComparison.OrdinalIgnoreCase))
                    {
                        modelLipSync = val;
                    }
                    else
                    {
                        paramVals[curve.Id] = val;
                    }
                }
                else
                {
                    paramVals[curve.Id] = val;
                }
            }
        }

        if (modelEyeBlink.HasValue)
        {
            MultiplyIfPresent(paramVals, "ParamEyeLOpen", modelEyeBlink.Value);
            MultiplyIfPresent(paramVals, "ParamEyeROpen", modelEyeBlink.Value);
        }

        if (modelLipSync.HasValue)
        {
            AddIfPresent(paramVals, "ParamMouthOpenY", modelLipSync.Value);
        }

        // 2. Blend active expression (.exp3.json)
        if (expression != null)
        {
            foreach (var ep in expression.Parameters)
            {
                float cur = paramVals.GetValueOrDefault(ep.Id, 0f);
                paramVals[ep.Id] = ep.Blend.Trim().ToLowerInvariant() switch
                {
                    "multiply" => cur * ep.Value,
                    "overwrite" => ep.Value,
                    _ => cur + ep.Value // Add
                };
            }
        }

        // 3. Apply interactive gaze pointer offsets ([-1..+1])
        if (enableGaze)
        {
            float gx = Math.Clamp(gazeX, -1f, 1f);
            float gy = Math.Clamp(gazeY, -1f, 1f);
            AddIfPresent(paramVals, "ParamAngleX", gx * 30f);
            AddIfPresent(paramVals, "ParamAngleY", gy * 30f);
            AddIfPresent(paramVals, "ParamBodyAngleX", gx * 10f);
            AddIfPresent(paramVals, "ParamEyeBallX", gx);
            AddIfPresent(paramVals, "ParamEyeBallY", gy);
        }

        // 4. Apply manual parameter slider overrides
        if (manualOverrides != null)
        {
            foreach (var kv in manualOverrides)
            {
                paramVals[kv.Key] = kv.Value;
            }
        }

        // 5. Clamp to declared parameter ranges & capture Cubism 5.x blendshape weights
        var blendShapeWeights = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var kv in paramSpecs)
        {
            if (paramVals.TryGetValue(kv.Key, out float v))
            {
                float clamped = Math.Clamp(v, kv.Value.MinValue, kv.Value.MaxValue);
                paramVals[kv.Key] = clamped;
                if (IsBlendShapeParameterId(kv.Key))
                {
                    blendShapeWeights[kv.Key] = clamped;
                }
            }
        }

        foreach (var kv in paramVals)
        {
            if (!blendShapeWeights.ContainsKey(kv.Key) && IsBlendShapeParameterId(kv.Key))
            {
                blendShapeWeights[kv.Key] = Math.Clamp(kv.Value, 0f, 1f);
            }
        }

        return new Live2DEvaluatedPose
        {
            ParameterValues = paramVals,
            PartOpacities = partOpacities,
            BlendShapeWeights = blendShapeWeights,
            ModelOpacity = modelOpacity
        };
    }

    public static SKBitmap RenderFrame(
        CubismMoc3ModelData model,
        IReadOnlyList<SKBitmap> textures,
        Live2DEvaluatedPose pose,
        int width,
        int height,
        float zoom = 1f,
        float panX = 0f,
        float panY = 0f)
        => RenderFrame(model, textures, pose, width, height, zoom, panX, panY, drawableColorOverrides: null);

    public static SKBitmap RenderFrame(
        CubismMoc3ModelData model,
        IReadOnlyList<SKBitmap> textures,
        Live2DEvaluatedPose pose,
        int width,
        int height,
        float zoom,
        float panX,
        float panY,
        IReadOnlyDictionary<string, CubismDrawableColorOverride>? drawableColorOverrides)
    {
        width = Math.Clamp(width, 64, 4096);
        height = Math.Clamp(height, 64, 4096);

        SkiaGraphicsLifecycle.MarkUsed();
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(28, 31, 38, 255));

        DrawSubtleGrid(canvas, width, height);

        // Extract high-level interactive pose transforms for responsive preview deformation
        float angleX = pose.ParameterValues.GetValueOrDefault("ParamAngleX", 0f);
        float angleY = pose.ParameterValues.GetValueOrDefault("ParamAngleY", 0f);
        float angleZ = pose.ParameterValues.GetValueOrDefault("ParamAngleZ", 0f);
        float breath = pose.ParameterValues.GetValueOrDefault("ParamBreath", 0f);

        float safeZoom = Math.Clamp(zoom, 0.2f, 8f);
        float centerX = width * 0.5f + panX;
        float centerY = height * 0.5f + panY;

        if (model.HasDecodedGeometry && textures.Count > 0)
        {
            float modelWidthUnits = MathF.Max(0.1f, model.Canvas.Width);
            float modelHeightUnits = MathF.Max(0.1f, model.Canvas.Height);
            float fitScale = MathF.Min((width * 0.85f) / modelWidthUnits, (height * 0.85f) / modelHeightUnits) * safeZoom;

            // Sort drawables ascending by RenderOrder -> DrawOrder
            var ordered = model.Drawables
                .OrderBy(static d => d.RenderOrder)
                .ThenBy(static d => d.DrawOrder)
                .ToList();

            float rotRad = -angleZ * (MathF.PI / 180f) * 0.5f;
            float cosR = MathF.Cos(rotRad);
            float sinR = MathF.Sin(rotRad);
            float breathScaleY = 1f + breath * 0.015f;
            float shiftX = angleX * 0.008f;
            float shiftY = angleY * 0.008f;

            // Build shaders once per texture atlas
            var shaders = new SKShader?[textures.Count];
            try
            {
                for (int t = 0; t < textures.Count; t++)
                {
                    if (textures[t] != null)
                    {
                        shaders[t] = SKShader.CreateBitmap(textures[t], SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                    }
                }

                foreach (var drawable in ordered)
                {
                    float opacity = drawable.DefaultOpacity * Math.Clamp(pose.ModelOpacity, 0f, 1f);
                    if (drawable.ParentPartIndex >= 0 && drawable.ParentPartIndex < model.Parts.Count)
                    {
                        var partId = model.Parts[drawable.ParentPartIndex].Id;
                        opacity *= pose.PartOpacities.GetValueOrDefault(partId, 1f);
                    }
                    if (opacity <= 0.002f || drawable.VertexCount < 3 || drawable.Indices.Length < 3 || !AreIndicesInRange(drawable.Indices, drawable.VertexCount))
                    {
                        continue;
                    }

                    int texIdx = Math.Clamp(drawable.TextureIndex, 0, textures.Count - 1);
                    var texBmp = textures[texIdx];
                    var shader = shaders[texIdx];
                    if (texBmp == null || shader == null) continue;

                    var screenPts = new SKPoint[drawable.VertexCount];
                    var texPts = new SKPoint[drawable.VertexCount];
                    for (int v = 0; v < drawable.VertexCount; v++)
                    {
                        float x = drawable.Positions[v * 2 + 0] + shiftX;
                        float y = drawable.Positions[v * 2 + 1] * breathScaleY + shiftY;
                        float rx = x * cosR - y * sinR;
                        float ry = x * sinR + y * cosR;
                        screenPts[v] = new SKPoint(centerX + rx * fitScale, centerY - ry * fitScale);
                        texPts[v] = new SKPoint(
                            drawable.Uvs[v * 2 + 0] * texBmp.Width,
                            (1f - drawable.Uvs[v * 2 + 1]) * texBmp.Height);
                    }

                    SKColorFilter? colorFilter = null;
                    if (drawableColorOverrides != null
                        && drawableColorOverrides.TryGetValue(drawable.Id, out var colorOverride)
                        && (!colorOverride.MultiplyColor.IsDefaultMultiply || !colorOverride.ScreenColor.IsDefaultScreen))
                    {
                        colorFilter = CreateCubismMultiplyScreenColorFilter(colorOverride.MultiplyColor, colorOverride.ScreenColor);
                    }

                    using (colorFilter)
                    using (var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, texPts, null, drawable.Indices))
                    using (var paint = new SKPaint
                    {
                        IsAntialias = true,
                        Shader = shader,
                        ColorFilter = colorFilter,
                        Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255)),
                        BlendMode = drawable.BlendMode switch
                        {
                            CubismBlendMode.Additive => SKBlendMode.Plus,
                            CubismBlendMode.Multiply => SKBlendMode.Multiply,
                            _ => SKBlendMode.SrcOver
                        }
                    })
                    {
                        canvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
                    }
                }
            }
            finally
            {
                for (int t = 0; t < shaders.Length; t++) shaders[t]?.Dispose();
            }
        }
        else if (textures.Count > 0 && textures[0] != null)
        {
            // Fallback when .moc3 is header-only or unverified future version: display primary texture atlas cleanly
            var tex = textures[0];
            float scale = MathF.Min((width * 0.85f) / MathF.Max(1, tex.Width), (height * 0.85f) / MathF.Max(1, tex.Height)) * safeZoom;
            float drawW = tex.Width * scale;
            float drawH = tex.Height * scale;
            canvas.Save();
            canvas.Translate(centerX + angleX * 1.5f, centerY - angleY * 1.5f);
            canvas.RotateDegrees(-angleZ * 0.5f);
            canvas.Scale(1f, 1f + breath * 0.015f);
            var dst = new SKRect(-drawW * 0.5f, -drawH * 0.5f, drawW * 0.5f, drawH * 0.5f);
            canvas.DrawBitmap(tex, dst);
            canvas.Restore();
        }

        return bitmap;
    }

    private static SKColorFilter CreateCubismMultiplyScreenColorFilter(CubismColorRgba mul, CubismColorRgba scr)
    {
        float sr = Math.Clamp(scr.R, 0f, 1f);
        float sg = Math.Clamp(scr.G, 0f, 1f);
        float sb = Math.Clamp(scr.B, 0f, 1f);
        float mr = Math.Clamp(mul.R, 0f, 4f);
        float mg = Math.Clamp(mul.G, 0f, 4f);
        float mb = Math.Clamp(mul.B, 0f, 4f);
        float ma = Math.Clamp(mul.A, 0f, 1f);

        // Cubism 4.2/5.x shader formula: out = src * mul + scr - src * mul * scr = src * (mul * (1 - scr)) + scr
        float[] matrix =
        {
            mr * (1f - sr), 0f,             0f,             0f, sr,
            0f,             mg * (1f - sg), 0f,             0f, sg,
            0f,             0f,             mb * (1f - sb), 0f, sb,
            0f,             0f,             0f,             ma, 0f
        };
        return SKColorFilter.CreateColorMatrix(matrix);
    }

    private static bool AreIndicesInRange(ushort[] indices, int vertexCount)
    {
        for (int i = 0; i < indices.Length; i++)
        {
            if (indices[i] >= vertexCount)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsBlendShapeParameterId(string id)
        => id.StartsWith("ParamBlendShape", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("BlendShape", StringComparison.OrdinalIgnoreCase);

    private static void DrawSubtleGrid(SKCanvas canvas, int width, int height)
    {
        using var paint = new SKPaint { Color = new SKColor(45, 50, 62, 255), StrokeWidth = 1f, IsAntialias = false };
        const int step = 32;
        for (int x = 0; x < width; x += step) canvas.DrawLine(x, 0, x, height, paint);
        for (int y = 0; y < height; y += step) canvas.DrawLine(0, y, width, y, paint);
    }

    private static void AddIfPresent(Dictionary<string, float> dict, string key, float delta)
    {
        if (dict.TryGetValue(key, out float cur))
        {
            dict[key] = cur + delta;
        }
    }

    private static void MultiplyIfPresent(Dictionary<string, float> dict, string key, float factor)
    {
        if (dict.TryGetValue(key, out float cur))
        {
            dict[key] = cur * factor;
        }
    }

    private static double EvalCubicBezier(double p0, double p1, double p2, double p3, double u)
    {
        double inv = 1.0 - u;
        return inv * inv * inv * p0
            + 3.0 * inv * inv * u * p1
            + 3.0 * inv * u * u * p2
            + u * u * u * p3;
    }

    private static double SolveCubicBezierTime(double t0, double c1t, double c2t, double t1, double targetTime)
    {
        if (t1 <= t0) return 1.0;
        double u = Math.Clamp((targetTime - t0) / (t1 - t0), 0.0, 1.0);
        // 8 Newton-Raphson iterations suffice to < 1e-7 accuracy on monotonic Cubism time curves
        for (int iter = 0; iter < 8; iter++)
        {
            double x = EvalCubicBezier(t0, c1t, c2t, t1, u) - targetTime;
            if (Math.Abs(x) < 1e-7) return u;
            double inv = 1.0 - u;
            double dx = 3.0 * inv * inv * (c1t - t0) + 6.0 * inv * u * (c2t - c1t) + 3.0 * u * u * (t1 - c2t);
            if (Math.Abs(dx) < 1e-9) break;
            u = Math.Clamp(u - x / dx, 0.0, 1.0);
        }

        // Bisection fallback for flat-tangent ease curves
        double lo = 0.0, hi = 1.0;
        for (int iter = 0; iter < 24; iter++)
        {
            double mid = 0.5 * (lo + hi);
            double x = EvalCubicBezier(t0, c1t, c2t, t1, mid);
            if (Math.Abs(x - targetTime) < 1e-7) return mid;
            if (x < targetTime) lo = mid;
            else hi = mid;
        }
        return 0.5 * (lo + hi);
    }

    private static bool TryGetSectionLayout(
        ReadOnlySpan<byte> data,
        bool be,
        uint countInfoOff,
        out int sectionSlotCount,
        out int countInfoSlots)
    {
        sectionSlotCount = 0;
        countInfoSlots = 0;
        if (countInfoOff < SectionTableOffset + 21 * 4 || countInfoOff > (uint)data.Length - 21 * 4)
        {
            return false;
        }

        uint minSectionOff = countInfoOff;
        for (int s = 0; s < 21; s++)
        {
            uint off = ReadUInt32(data, SectionTableOffset + s * 4, be);
            if (off >= SectionTableOffset + 21 * 4 && off < minSectionOff)
            {
                minSectionOff = off;
            }
        }

        sectionSlotCount = (int)((minSectionOff - SectionTableOffset) / 4);
        int inspectSlots = Math.Min(sectionSlotCount, 48);

        uint nextSectionOff = (uint)data.Length;
        for (int s = 0; s < inspectSlots; s++)
        {
            uint off = ReadUInt32(data, SectionTableOffset + s * 4, be);
            if (off > countInfoOff && off < nextSectionOff)
            {
                nextSectionOff = off;
            }
        }

        countInfoSlots = (int)((nextSectionOff - countInfoOff) / 4);
        return countInfoSlots >= 21;
    }

    private static bool HasValidRgbColorSection(ReadOnlySpan<byte> data, uint sectionOff, int count, bool be)
    {
        if (sectionOff == 0 || count <= 0 || sectionOff > (uint)data.Length - 12)
        {
            return false;
        }

        uint rOff = ReadUInt32(data, (int)sectionOff + 0 * 4, be);
        uint gOff = ReadUInt32(data, (int)sectionOff + 1 * 4, be);
        uint bOff = ReadUInt32(data, (int)sectionOff + 2 * 4, be);
        long bytesNeeded = (long)count * 4;
        return IsRangeValid(data, rOff, bytesNeeded)
            && IsRangeValid(data, gOff, bytesNeeded)
            && IsRangeValid(data, bOff, bytesNeeded);
    }

    private static bool TryReadRgbColorSection(
        ReadOnlySpan<byte> data,
        uint sectionOff,
        int count,
        bool be,
        out float[] r,
        out float[] g,
        out float[] b)
    {
        r = Array.Empty<float>();
        g = Array.Empty<float>();
        b = Array.Empty<float>();
        if (!HasValidRgbColorSection(data, sectionOff, count, be))
        {
            return false;
        }

        uint rOff = ReadUInt32(data, (int)sectionOff + 0 * 4, be);
        uint gOff = ReadUInt32(data, (int)sectionOff + 1 * 4, be);
        uint bOff = ReadUInt32(data, (int)sectionOff + 2 * 4, be);
        r = new float[count];
        g = new float[count];
        b = new float[count];
        for (int i = 0; i < count; i++)
        {
            r[i] = ReadFloat(data, (int)rOff + i * 4, be);
            g[i] = ReadFloat(data, (int)gOff + i * 4, be);
            b[i] = ReadFloat(data, (int)bOff + i * 4, be);
        }
        return true;
    }

    private static float ClampFinite(float v, float min, float max, float fallback)
        => float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    private static bool IsRangeValid(ReadOnlySpan<byte> data, uint offset, long length)
        => offset > 0 && length >= 0 && (long)offset + length <= data.Length;

    private static int ClampCount(uint raw, int max) => raw <= (uint)max ? (int)raw : 0;

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));

    private static float ReadFloat(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadSingleBigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
}
