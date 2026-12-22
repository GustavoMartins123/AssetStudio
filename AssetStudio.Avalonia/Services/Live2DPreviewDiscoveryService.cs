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
        EnsureLazyLive2DObjectsMaterialized(assetsFiles, containers);
        var allObjects = assetsFiles.SelectMany(static f => f.SnapshotObjects()).ToList();
        var pathHashLookup = BuildTransformPathHashLookup(allObjects);
        var results = new List<Live2DLoadedModelBundle>();

        try
        {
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

            var textures = new List<SKBitmap>();
            bool bundleAdded = false;
            try
            {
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
                bundleAdded = true;
            }
            catch
            {
                if (!bundleAdded)
                {
                    for (int i = 0; i < textures.Count; i++)
                    {
                        textures[i]?.Dispose();
                    }
                }

                throw;
            }
            }

            return results;
        }
        catch
        {
            for (int i = 0; i < results.Count; i++)
            {
                results[i].Dispose();
            }

            throw;
        }
    }

    private static Dictionary<Object, string> BuildContainerMap(IReadOnlyList<SerializedFile> assetsFiles)
    {
        var map = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
        foreach (var sf in assetsFiles)
        {
            if (sf == null) continue;
            MaterializeAssetBundlesIfNeeded(sf);

            // Snapshot before calling TryGet: under LazyLoading, TryGet materializes targets
            // and mutates sf.Objects, which would throw InvalidOperationException if enumerated live.
            var assetBundles = sf.SnapshotObjects().OfType<AssetBundle>().ToArray();
            foreach (var ab in assetBundles)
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

    private static void MaterializeAssetBundlesIfNeeded(SerializedFile sf)
    {
        if (sf.m_Objects == null || sf.reader == null || sf.Objects.Count >= sf.m_Objects.Count)
        {
            return;
        }

        FileReader? cloned = null;
        try
        {
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (ClassIDTypeHelper.FromClassId(info.classID) != ClassIDType.AssetBundle)
                {
                    continue;
                }

                if (sf.TryGetObject(info.m_PathID, out _))
                {
                    continue;
                }

                cloned ??= sf.reader.Clone();
                try
                {
                    var obj = AssetsManager.CreateObjectFromReader(new ObjectReader(cloned, sf, info));
                    obj.DetachTemporaryReader();
                    sf.AddObject(obj);
                }
                catch
                {
                    // Skip unreadable AssetBundle metadata entries
                }
            }
        }
        finally
        {
            cloned?.Dispose();
        }
    }

    private static void EnsureLazyLive2DObjectsMaterialized(
        IReadOnlyList<SerializedFile> assetsFiles,
        Dictionary<Object, string> containers)
    {
        foreach (var sf in assetsFiles)
        {
            if (sf?.m_Objects == null || sf.reader == null || sf.Objects.Count >= sf.m_Objects.Count)
            {
                continue;
            }

            bool hasMoc3InFile = false;
            var existingSnapshot = sf.SnapshotObjects();
            for (int i = 0; i < existingSnapshot.Length; i++)
            {
                var existing = existingSnapshot[i];
                if ((existing is TextAsset ta && ta.m_Script != null && CubismMoc3Parser.IsMoc3(ta.m_Script))
                    || (existing is MonoBehaviour mb && TryExtractMocBytesFromMonoBehaviour(mb) is { } raw && CubismMoc3Parser.IsMoc3(raw)))
                {
                    hasMoc3InFile = true;
                    break;
                }
            }

            FileReader? cloned = null;
            try
            {
                if (!hasMoc3InFile)
                {
                    for (int i = 0; i < sf.m_Objects.Count; i++)
                    {
                        var info = sf.m_Objects[i];
                        var cid = ClassIDTypeHelper.FromClassId(info.classID);
                        if (cid is not (ClassIDType.TextAsset or ClassIDType.MonoBehaviour))
                        {
                            continue;
                        }

                        if (info.byteSize < CubismMoc3Parser.MinimumHeaderSize || sf.TryGetObject(info.m_PathID, out _))
                        {
                            continue;
                        }

                        cloned ??= sf.reader.Clone();
                        if (!ObjectContainsMoc3Magic(cloned, info))
                        {
                            continue;
                        }

                        try
                        {
                            var obj = AssetsManager.CreateObjectFromReader(new ObjectReader(cloned, sf, info));
                            obj.DetachTemporaryReader();
                            sf.AddObject(obj);
                            hasMoc3InFile = true;
                        }
                        catch
                        {
                            // Skip unreadable candidate object
                        }
                    }
                }

                if (!hasMoc3InFile)
                {
                    continue;
                }

                // Materialize companion Live2D assets in the same SerializedFile (textures, expressions, motions, transforms).
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    var cid = ClassIDTypeHelper.FromClassId(info.classID);
                    if (cid is not (ClassIDType.Texture2D or ClassIDType.TextAsset or ClassIDType.MonoBehaviour or ClassIDType.AnimationClip or ClassIDType.GameObject))
                    {
                        continue;
                    }

                    if (sf.TryGetObject(info.m_PathID, out _))
                    {
                        continue;
                    }

                    cloned ??= sf.reader.Clone();
                    try
                    {
                        var obj = AssetsManager.CreateObjectFromReader(new ObjectReader(cloned, sf, info));
                        obj.DetachTemporaryReader();
                        sf.AddObject(obj);
                    }
                    catch
                    {
                        // Skip unreadable companion object
                    }
                }

                // Refresh container links for newly materialized companions in this file.
                var bundles = sf.SnapshotObjects().OfType<AssetBundle>().ToArray();
                foreach (var ab in bundles)
                {
                    if (ab.m_Container == null) continue;
                    foreach (var kv in ab.m_Container)
                    {
                        if (kv.Value.asset.TryGet(out var target) && target != null && !containers.ContainsKey(target))
                        {
                            containers[target] = kv.Key;
                        }
                    }
                }
            }
            finally
            {
                cloned?.Dispose();
            }
        }
    }

    private static bool ObjectContainsMoc3Magic(FileReader reader, ObjectInfo info)
    {
        if (info.byteStart < 0 || !reader.BaseStream.CanSeek || info.byteStart >= reader.BaseStream.Length)
        {
            return false;
        }

        int peekLen = (int)Math.Min(512L, Math.Min(info.byteSize, reader.BaseStream.Length - info.byteStart));
        if (peekLen < 4)
        {
            return false;
        }

        reader.Position = info.byteStart;
        var peek = reader.ReadBytes(peekLen);
        return FindMoc3Magic(peek) >= 0;
    }

    private static int FindMoc3Magic(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> magic = "MOC3"u8;
        return data.IndexOf(magic);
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
            if (dict != null)
            {
                foreach (var key in new[] { "_bytes", "bytes", "m_Bytes", "_mocBytes", "mocBytes" })
                {
                    if (dict.Contains(key) && dict[key] is byte[] b && b.Length >= CubismMoc3Parser.MinimumHeaderSize)
                    {
                        return b;
                    }
                }
            }
        }
        catch
        {
            // Fall through to raw payload scan when TypeTree is stripped or unreadable.
        }

        return TryExtractRawMoc3FromObjectPayload(mb);
    }

    private static byte[]? TryExtractRawMoc3FromObjectPayload(MonoBehaviour mb)
    {
        if (mb.byteSize < CubismMoc3Parser.MinimumHeaderSize || mb.byteSize > int.MaxValue)
        {
            return null;
        }

        FileReader? cloned = null;
        try
        {
            var sourceReader = mb.assetsFile?.reader;
            if (sourceReader == null || !sourceReader.BaseStream.CanSeek)
            {
                return null;
            }

            long byteStart = mb.reader?.byteStart ?? -1;
            if (byteStart < 0 && mb.assetsFile?.m_Objects != null)
            {
                for (int i = 0; i < mb.assetsFile.m_Objects.Count; i++)
                {
                    if (mb.assetsFile.m_Objects[i].m_PathID == mb.m_PathID)
                    {
                        byteStart = mb.assetsFile.m_Objects[i].byteStart;
                        break;
                    }
                }
            }

            cloned = sourceReader.Clone();
            if (byteStart < 0 || byteStart > cloned.BaseStream.Length - mb.byteSize)
            {
                return null;
            }

            int peekLen = (int)Math.Min(512L, mb.byteSize);
            cloned.Position = byteStart;
            var peek = cloned.ReadBytes(peekLen);
            int magicIdx = FindMoc3Magic(peek);
            if (magicIdx < 0)
            {
                return null;
            }

            cloned.Position = byteStart;
            var full = cloned.ReadBytes((int)mb.byteSize);
            int remaining = full.Length - magicIdx;
            if (remaining < CubismMoc3Parser.MinimumHeaderSize)
            {
                return null;
            }

            int sliceLen = remaining;
            if (magicIdx >= 4)
            {
                int prefixedLen = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(full.AsSpan(magicIdx - 4, 4));
                if (prefixedLen >= CubismMoc3Parser.MinimumHeaderSize && prefixedLen <= remaining)
                {
                    sliceLen = prefixedLen;
                }
            }

            var slice = full.AsSpan(magicIdx, sliceLen).ToArray();
            return CubismMoc3Parser.IsMoc3(slice) ? slice : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            cloned?.Dispose();
        }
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
