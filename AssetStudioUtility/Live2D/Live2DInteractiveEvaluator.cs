#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SkiaSharp;

namespace AssetStudio.Live2D;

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
}

public sealed class Live2DMotionData
{
    public string Name { get; init; } = string.Empty;
    public double Duration { get; init; }
    public double Fps { get; init; } = 30.0;
    public bool Loop { get; init; } = true;
    public IReadOnlyList<Live2DMotionCurveData> Curves { get; init; } = Array.Empty<Live2DMotionCurveData>();
}

public sealed class Live2DEvaluatedPose
{
    public IReadOnlyDictionary<string, float> ParameterValues { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, float> PartOpacities { get; init; } = new Dictionary<string, float>(StringComparer.Ordinal);
}

/// <summary>
/// Pure-C# interactive Live2D Cubism evaluator and SkiaSharp 2D mesh renderer (zero native Cubism SDK DLLs,
/// cross-platform across Windows/Linux/macOS). Evaluates .motion3.json curves (Linear, Cubic Bezier, Stepped,
/// InverseStepped), .exp3.json expressions (Add/Multiply/Overwrite), interactive pointer gaze, and parameter overrides,
/// then composites sorted ArtMesh drawables via SkiaSharp textured triangle meshes.
/// </summary>
public static class Live2DInteractiveEvaluator
{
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
            if (root.TryGetProperty("Meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                if (meta.TryGetProperty("Duration", out var d) && d.ValueKind == JsonValueKind.Number) duration = d.GetDouble();
                if (meta.TryGetProperty("Fps", out var f) && f.ValueKind == JsonValueKind.Number) fps = f.GetDouble();
                if (meta.TryGetProperty("Loop", out var l) && (l.ValueKind == JsonValueKind.True || l.ValueKind == JsonValueKind.False)) loop = l.GetBoolean();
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
                    var segs = new List<double>();
                    foreach (var n in sEl.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.Number) segs.Add(n.GetDouble());
                    }
                    if (segs.Count >= 2)
                    {
                        curves.Add(new Live2DMotionCurveData { Target = target, Id = id, Segments = segs.ToArray() });
                    }
                }
            }

            motion = new Live2DMotionData
            {
                Name = name,
                Duration = Math.Max(0.0, duration),
                Fps = fps > 0.0 ? fps : 30.0,
                Loop = loop,
                Curves = curves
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

        // 1. Evaluate active motion curves
        if (motion != null)
        {
            double sampleTime = motion.Duration > 0.0 && motion.Loop
                ? timeSeconds % motion.Duration
                : Math.Clamp(timeSeconds, 0.0, motion.Duration);

            foreach (var curve in motion.Curves)
            {
                float val = (float)EvaluateMotionCurve(curve.Segments, sampleTime);
                if (string.Equals(curve.Target, "PartOpacity", StringComparison.OrdinalIgnoreCase))
                {
                    partOpacities[curve.Id] = Math.Clamp(val, 0f, 1f);
                }
                else
                {
                    paramVals[curve.Id] = val;
                }
            }
        }

        // 2. Blend active expression (.exp3.json)
        if (expression != null)
        {
            foreach (var ep in expression.Parameters)
            {
                float cur = paramVals.GetValueOrDefault(ep.Id, 0f);
                paramVals[ep.Id] = ep.Blend switch
                {
                    "Multiply" => cur * ep.Value,
                    "Overwrite" => ep.Value,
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

        // 5. Clamp to declared parameter ranges
        foreach (var kv in paramSpecs)
        {
            if (paramVals.TryGetValue(kv.Key, out float v))
            {
                paramVals[kv.Key] = Math.Clamp(v, kv.Value.MinValue, kv.Value.MaxValue);
            }
        }

        return new Live2DEvaluatedPose
        {
            ParameterValues = paramVals,
            PartOpacities = partOpacities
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
    {
        width = Math.Clamp(width, 64, 4096);
        height = Math.Clamp(height, 64, 4096);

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
                    float opacity = drawable.DefaultOpacity;
                    if (drawable.ParentPartIndex >= 0 && drawable.ParentPartIndex < model.Parts.Count)
                    {
                        var partId = model.Parts[drawable.ParentPartIndex].Id;
                        opacity *= pose.PartOpacities.GetValueOrDefault(partId, 1f);
                    }
                    if (opacity <= 0.002f || drawable.VertexCount < 3 || drawable.Indices.Length < 3)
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

                    using var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, texPts, null, drawable.Indices);
                    using var paint = new SKPaint
                    {
                        IsAntialias = true,
                        Shader = shader,
                        Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255)),
                        BlendMode = drawable.BlendMode switch
                        {
                            CubismBlendMode.Additive => SKBlendMode.Plus,
                            CubismBlendMode.Multiply => SKBlendMode.Multiply,
                            _ => SKBlendMode.SrcOver
                        }
                    };
                    canvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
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
        // 6 Newton-Raphson iterations suffice to < 1e-7 accuracy on monotonic Cubism time curves
        for (int iter = 0; iter < 6; iter++)
        {
            double x = EvalCubicBezier(t0, c1t, c2t, t1, u) - targetTime;
            if (Math.Abs(x) < 1e-7) break;
            double inv = 1.0 - u;
            double dx = 3.0 * inv * inv * (c1t - t0) + 6.0 * inv * u * (c2t - c1t) + 3.0 * u * u * (t1 - c2t);
            if (Math.Abs(dx) < 1e-9) break;
            u = Math.Clamp(u - x / dx, 0.0, 1.0);
        }
        return u;
    }
}
