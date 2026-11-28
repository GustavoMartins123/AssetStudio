#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AssetStudio.Live2D;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public sealed class Live2DLoadedModelBundle : IDisposable
{
    public string ModelName { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public long MocPathId { get; init; }
    public CubismMoc3ModelData Model { get; init; } = null!;
    public IReadOnlyList<SKBitmap> Textures { get; init; } = Array.Empty<SKBitmap>();
    public IReadOnlyList<Live2DExpressionData> Expressions { get; init; } = Array.Empty<Live2DExpressionData>();
    public IReadOnlyList<Live2DMotionData> Motions { get; init; } = Array.Empty<Live2DMotionData>();

    public string DisplayLabel => $"{ModelName} ({Model.Header.CubismVersionLabel})";

    public void Dispose()
    {
        for (int i = 0; i < Textures.Count; i++)
        {
            Textures[i]?.Dispose();
        }
    }
}

/// <summary>
/// Pure (non-Avalonia) discovery service that resolves Live2D Cubism 3/4/5 models, textures,
/// expressions (.exp3.json / MonoBehaviour), and motions (.motion3.json / AnimationClip)
/// directly from loaded SerializedFiles for real-time interactive GUI preview.
/// </summary>
public static class Live2DPreviewDiscoveryService
{
    public static IReadOnlyList<Live2DLoadedModelBundle> DiscoverModels(IReadOnlyList<SerializedFile> assetsFiles)
    {
        ArgumentNullException.ThrowIfNull(assetsFiles);
        if (assetsFiles.Count == 0)
        {
            return Array.Empty<Live2DLoadedModelBundle>();
        }

        var containers = BuildContainerMap(assetsFiles);
        var allObjects = assetsFiles.SelectMany(static f => f.Objects).ToList();
        var pathHashLookup = BuildTransformPathHashLookup(allObjects);
        var results = new List<Live2DLoadedModelBundle>();

        foreach (var obj in allObjects)
        {
            byte[]? mocBytes = null;
            string modelName = string.Empty;

            if (obj is TextAsset ta && ta.m_Script != null && CubismMoc3Parser.IsMoc3(ta.m_Script))
            {
                mocBytes = ta.m_Script;
                modelName = StripMoc3Suffix(ta.m_Name);
            }
            else if (obj is MonoBehaviour mb)
            {
                var raw = TryExtractMocBytesFromMonoBehaviour(mb);
                if (raw != null && CubismMoc3Parser.IsMoc3(raw))
                {
                    mocBytes = raw;
                    modelName = StripMoc3Suffix(mb.m_Name);
                }
            }

            if (mocBytes == null || !CubismMoc3ModelReader.TryReadModel(mocBytes, out var modelData, out _) || modelData == null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(modelName))
            {
                modelName = $"Live2D_{obj.m_PathID}";
            }

            string groupPrefix = string.Empty;
            if (containers.TryGetValue(obj, out var container) && !string.IsNullOrEmpty(container))
            {
                int lastSlash = container.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    groupPrefix = container[..(lastSlash + 1)];
                }
            }

            bool BelongsToModel(Object candidate)
            {
                if (string.IsNullOrEmpty(groupPrefix)) return true;
                return containers.TryGetValue(candidate, out var c)
                    && !string.IsNullOrEmpty(c)
                    && c.StartsWith(groupPrefix, StringComparison.OrdinalIgnoreCase);
            }

            // Decode textures
            var textures = new List<SKBitmap>();
            foreach (var tex in allObjects.OfType<Texture2D>().Where(BelongsToModel).OrderBy(t => t.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                var bmp = tex.ConvertToImage(flip: true);
                if (bmp != null)
                {
                    textures.Add(bmp);
                }
            }

            // Collect expressions
            var expressions = new List<Live2DExpressionData>();
            foreach (var expTa in allObjects.OfType<TextAsset>().Where(BelongsToModel))
            {
                string c = containers.GetValueOrDefault(expTa, expTa.m_Name);
                if (c.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase)
                    || expTa.m_Name.EndsWith(".exp3", StringComparison.OrdinalIgnoreCase)
                    || expTa.m_Name.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(expTa.m_Script, out var rawJson)
                        && Live2DInteractiveEvaluator.TryParseExpressionJson(StripSuffix(expTa.m_Name, ".exp3"), rawJson, out var exp)
                        && exp != null)
                    {
                        expressions.Add(exp);
                    }
                }
            }
            foreach (var expMb in allObjects.OfType<MonoBehaviour>().Where(BelongsToModel))
            {
                if (CubismPhysicsAndExpressionConverter.TryConvertExpression(expMb, out var expJson, out _)
                    && Live2DInteractiveEvaluator.TryParseExpressionJson(StripSuffix(expMb.m_Name, ".exp3"), expJson, out var exp)
                    && exp != null)
                {
                    expressions.Add(exp);
                }
            }

            // Collect motions
            var motions = new List<Live2DMotionData>();
            foreach (var motTa in allObjects.OfType<TextAsset>().Where(BelongsToModel))
            {
                string c = containers.GetValueOrDefault(motTa, motTa.m_Name);
                if (c.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase)
                    || motTa.m_Name.EndsWith(".motion3", StringComparison.OrdinalIgnoreCase)
                    || motTa.m_Name.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(motTa.m_Script, out var rawJson)
                        && Live2DInteractiveEvaluator.TryParseMotionJson(StripSuffix(motTa.m_Name, ".motion3"), rawJson, out var motion)
                        && motion != null)
                    {
                        motions.Add(motion);
                    }
                }
            }
            foreach (var clip in allObjects.OfType<AnimationClip>().Where(BelongsToModel))
            {
                if (CubismMotion3Converter.TryConvertAnimationClip(clip, pathHashLookup, out var motionJson, out _)
                    && Live2DInteractiveEvaluator.TryParseMotionJson(string.IsNullOrWhiteSpace(clip.m_Name) ? $"motion_{clip.m_PathID}" : clip.m_Name, motionJson, out var motion)
                    && motion != null)
                {
                    motions.Add(motion);
                }
            }

            results.Add(new Live2DLoadedModelBundle
            {
                ModelName = modelName,
                SourceFile = obj.assetsFile?.fileName ?? string.Empty,
                MocPathId = obj.m_PathID,
                Model = modelData,
                Textures = textures,
                Expressions = expressions,
                Motions = motions
            });
        }

        return results;
    }

    private static Dictionary<Object, string> BuildContainerMap(IReadOnlyList<SerializedFile> assetsFiles)
    {
        var map = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
        foreach (var sf in assetsFiles)
        {
            foreach (var ab in sf.Objects.OfType<AssetBundle>())
            {
                if (ab.m_Container == null) continue;
                foreach (var kv in ab.m_Container)
                {
                    if (kv.Value.asset.TryGet(out var target) && target != null && !map.ContainsKey(target))
                    {
                        map[target] = kv.Key;
                    }
                }
            }
        }
        return map;
    }

    private static Dictionary<uint, string> BuildTransformPathHashLookup(IReadOnlyList<Object> allObjects)
    {
        var lookup = new Dictionary<uint, string>();
        foreach (var go in allObjects.OfType<GameObject>())
        {
            if (string.IsNullOrEmpty(go.m_Name)) continue;
            AddCrc(lookup, go.m_Name);
            AddCrc(lookup, "Parameters/" + go.m_Name);
            AddCrc(lookup, "Parts/" + go.m_Name);
        }
        return lookup;

        static void AddCrc(Dictionary<uint, string> dict, string path)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(path);
            var crc = new SevenZip.CRC();
            crc.Update(bytes, 0, (uint)bytes.Length);
            dict.TryAdd(crc.GetDigest(), path);
        }
    }

    private static byte[]? TryExtractMocBytesFromMonoBehaviour(MonoBehaviour mb)
    {
        try
        {
            var dict = mb.ToType();
            if (dict == null) return null;
            foreach (var key in new[] { "_bytes", "bytes", "m_Bytes", "_mocBytes", "mocBytes" })
            {
                if (dict.Contains(key) && dict[key] is byte[] b && b.Length >= CubismMoc3Parser.MinimumHeaderSize)
                {
                    return b;
                }
            }
        }
        catch
        {
            // Ignore unreadable MonoBehaviours
        }
        return null;
    }

    private static string StripMoc3Suffix(string name) => StripSuffix(name, ".moc3");

    private static string StripSuffix(string name, string suffix)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^5];
        if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^suffix.Length];
        return trimmed;
    }
}
