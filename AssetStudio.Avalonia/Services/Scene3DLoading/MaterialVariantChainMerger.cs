#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal static class MaterialVariantChainMerger
{
    public static void MergeMaterialVariantInheritanceEphemeral(
        Material child,
        EphemeralObjectMaterializer materializer,
        ref SerializedFile shaderOwnerFile,
        out Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken) =>
        MergeMaterialVariantInheritanceEphemeral(
            child,
            materializer,
            ref shaderOwnerFile,
            out texEnvOwners,
            parentMaterialCache: null,
            cancellationToken);

    public static void MergeMaterialVariantInheritanceEphemeral(
        Material child,
        EphemeralObjectMaterializer materializer,
        ref SerializedFile shaderOwnerFile,
        out Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        ConcurrentDictionary<(string FileKey, long PathId), Material>? parentMaterialCache,
        CancellationToken cancellationToken)
    {
        texEnvOwners = null;
        if (child.assetsFile == null || child.m_Parent == null || child.m_Parent.IsNull)
        {
            return;
        }

        var chain = new List<Material>(4) { child };
        var visited = new HashSet<(string FileKey, long PathId)>
        {
            (ShaderPreviewSceneCache.BuildSerializedFileKey(child.assetsFile), child.m_PathID)
        };

        Material cursor = child;
        while (cursor.assetsFile != null && cursor.m_Parent != null && !cursor.m_Parent.IsNull)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Material? parent = null;
            SerializedFile? targetFile = null;
            bool hasTargetFile = cursor.m_Parent.m_FileID == 0
                ? (targetFile = cursor.assetsFile) != null
                : cursor.m_Parent.TryGetAssetsFile(out targetFile) && targetFile != null;
            if (hasTargetFile && targetFile != null && parentMaterialCache != null && targetFile.reader != null)
            {
                var cacheKey = (ShaderPreviewSceneCache.BuildSerializedFileKey(targetFile), cursor.m_Parent.m_PathID);
                if (parentMaterialCache.TryGetValue(cacheKey, out var cachedParent)
                    && ReferenceEquals(cachedParent.assetsFile, targetFile))
                {
                    parent = cachedParent;
                }
            }

            if (parent == null)
            {
                parent = materializer.ResolvePPtrEphemerally<Material>(
                    cursor.assetsFile,
                    cursor.m_Parent,
                    ClassIDType.Material,
                    cacheInFile: false,
                    cancellationToken);
                if (parent?.assetsFile != null && parentMaterialCache != null)
                {
                    var cacheKey = (ShaderPreviewSceneCache.BuildSerializedFileKey(parent.assetsFile), parent.m_PathID);
                    parentMaterialCache[cacheKey] = parent;
                }
            }

            if (parent == null || parent.assetsFile == null)
            {
                break;
            }

            if (!visited.Add((ShaderPreviewSceneCache.BuildSerializedFileKey(parent.assetsFile), parent.m_PathID)))
            {
                break;
            }

            chain.Add(parent);
            cursor = parent;
        }

        if (chain.Count <= 1)
        {
            return;
        }

        texEnvOwners = MergeMaterialVariantChain(chain, ref shaderOwnerFile);
    }

    /// <summary>
    /// Merges inherited shader, keywords, render queue, string tags, and saved properties from
    /// ancestor materials into <c>chain[0]</c>. Callers must pass only ephemeral material copies
    /// so main <see cref="AssetsManager"/> materials are never mutated in place.
    /// </summary>
    public static Dictionary<UnityTexEnv, SerializedFile> MergeMaterialVariantChain(
        IReadOnlyList<Material> chain,
        ref SerializedFile shaderOwnerFile)
    {
        var owners = new Dictionary<UnityTexEnv, SerializedFile>(ReferenceEqualityComparer.Instance);
        if (chain == null || chain.Count <= 1)
        {
            return owners;
        }

        var child = chain[0];
        var floats = new Dictionary<string, float>(StringComparer.Ordinal);
        var ints = new Dictionary<string, int>(StringComparer.Ordinal);
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        var stringTags = new Dictionary<string, string>(StringComparer.Ordinal);
        var mergedKeywords = new List<string>();
        var seenKeywords = new HashSet<string>(StringComparer.Ordinal);
        var disabledKeywords = new HashSet<string>(StringComparer.Ordinal);
        bool sawAnyKeywords = false;

        bool childHasShader = child.m_Shader != null && !child.m_Shader.IsNull;
        bool childHasQueue = child.m_CustomRenderQueue >= 0;

        // Walk child -> root parent using TryAdd so child overrides parent.
        // Respect m_InvalidKeywords so child Material Variants can disable inherited parent keywords
        // while allowing closer descendants to re-enable a keyword disabled by an ancestor.
        for (int i = 0; i < chain.Count; i++)
        {
            var node = chain[i];
            if (!childHasShader && node.m_Shader != null && !node.m_Shader.IsNull)
            {
                // Clone inherited PPtr instances so cached parent Material snapshots stay immutable and thread-safe.
                child.m_Shader = node.assetsFile != null
                    ? new PPtr<Shader>(node.m_Shader.m_FileID, node.m_Shader.m_PathID, node.assetsFile)
                    : node.m_Shader;
                if (node.assetsFile != null)
                {
                    shaderOwnerFile = node.assetsFile;
                }
                childHasShader = true;
            }

            if (node.m_ValidKeywords is { Length: > 0 } nodeKeywords)
            {
                sawAnyKeywords = true;
                for (int k = 0; k < nodeKeywords.Length; k++)
                {
                    var kw = nodeKeywords[k];
                    if (!string.IsNullOrWhiteSpace(kw) && !disabledKeywords.Contains(kw) && seenKeywords.Add(kw))
                    {
                        mergedKeywords.Add(kw);
                    }
                }
            }

            if (node.m_InvalidKeywords is { Length: > 0 } nodeInvalidKeywords)
            {
                sawAnyKeywords = true;
                for (int k = 0; k < nodeInvalidKeywords.Length; k++)
                {
                    var kw = nodeInvalidKeywords[k];
                    if (!string.IsNullOrWhiteSpace(kw) && !seenKeywords.Contains(kw))
                    {
                        disabledKeywords.Add(kw);
                    }
                }
            }

            if (!childHasQueue && node.m_CustomRenderQueue >= 0)
            {
                child.m_CustomRenderQueue = node.m_CustomRenderQueue;
                childHasQueue = true;
            }

            if (node.stringTagMap is { Length: > 0 } nodeTags)
            {
                for (int s = 0; s < nodeTags.Length; s++)
                {
                    var kv = nodeTags[s];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        stringTags.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            var props = node.m_SavedProperties;
            if (props == null)
            {
                continue;
            }

            if (props.m_Floats != null)
            {
                for (int f = 0; f < props.m_Floats.Length; f++)
                {
                    var kv = props.m_Floats[f];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        floats.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_Ints != null)
            {
                for (int n = 0; n < props.m_Ints.Length; n++)
                {
                    var kv = props.m_Ints[n];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        ints.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_Colors != null)
            {
                for (int c = 0; c < props.m_Colors.Length; c++)
                {
                    var kv = props.m_Colors[c];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        colors.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_TexEnvs != null)
            {
                for (int t = 0; t < props.m_TexEnvs.Length; t++)
                {
                    var kv = props.m_TexEnvs[t];
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null)
                    {
                        continue;
                    }

                    if (!texEnvs.TryGetValue(kv.Key, out var existingEnv))
                    {
                        var envToStore = i > 0 && kv.Value.m_Texture != null && node.assetsFile != null
                            ? new UnityTexEnv(
                                new PPtr<Texture>(kv.Value.m_Texture.m_FileID, kv.Value.m_Texture.m_PathID, node.assetsFile),
                                kv.Value.m_Scale,
                                kv.Value.m_Offset)
                            : kv.Value;
                        texEnvs[kv.Key] = envToStore;
                        if (node.assetsFile != null)
                        {
                            owners[envToStore] = node.assetsFile;
                        }
                    }
                    else if (existingEnv.m_Texture == null || existingEnv.m_Texture.IsNull)
                    {
                        bool parentHasTexture = kv.Value.m_Texture != null && !kv.Value.m_Texture.IsNull;
                        var mergedScale = HasExplicitNonDefaultTexScale(existingEnv.m_Scale)
                            ? existingEnv.m_Scale
                            : (IsNonZeroTexScale(kv.Value.m_Scale) ? kv.Value.m_Scale : existingEnv.m_Scale);
                        var mergedOffset = HasExplicitNonDefaultTexOffset(existingEnv.m_Offset)
                            ? existingEnv.m_Offset
                            : kv.Value.m_Offset;

                        bool transformChanged = !AreVector2Close(mergedScale, existingEnv.m_Scale)
                            || !AreVector2Close(mergedOffset, existingEnv.m_Offset);

                        if (parentHasTexture || transformChanged)
                        {
                            var mergedTexture = parentHasTexture
                                ? (node.assetsFile != null
                                    ? new PPtr<Texture>(kv.Value.m_Texture!.m_FileID, kv.Value.m_Texture.m_PathID, node.assetsFile)
                                    : kv.Value.m_Texture)
                                : existingEnv.m_Texture;
                            var mergedEnv = new UnityTexEnv(mergedTexture!, mergedScale, mergedOffset);
                            texEnvs[kv.Key] = mergedEnv;
                            if (parentHasTexture && node.assetsFile != null)
                            {
                                owners[mergedEnv] = node.assetsFile;
                            }
                            else if (owners.TryGetValue(existingEnv, out var prevOwner))
                            {
                                owners[mergedEnv] = prevOwner;
                            }
                            else if (node.assetsFile != null)
                            {
                                owners[mergedEnv] = node.assetsFile;
                            }
                        }
                    }
                }
            }
        }

        if (sawAnyKeywords)
        {
            child.m_ValidKeywords = mergedKeywords.Count > 0 ? mergedKeywords.ToArray() : Array.Empty<string>();
            if (disabledKeywords.Count > 0)
            {
                var disabledArray = new string[disabledKeywords.Count];
                disabledKeywords.CopyTo(disabledArray);
                child.m_InvalidKeywords = disabledArray;
            }
        }

        if (stringTags.Count > 0)
        {
            child.stringTagMap = ToArray(stringTags);
        }

        child.m_SavedProperties ??= new UnityPropertySheet();
        child.m_SavedProperties.m_Floats = ToArray(floats);
        child.m_SavedProperties.m_Ints = ToArray(ints);
        child.m_SavedProperties.m_Colors = ToArray(colors);
        child.m_SavedProperties.m_TexEnvs = ToArray(texEnvs);
        return owners;
    }

    private static bool HasExplicitNonDefaultTexScale(Vector2 scale)
    {
        if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y))
        {
            return false;
        }

        bool isZero = MathF.Abs(scale.X) <= 1e-6f && MathF.Abs(scale.Y) <= 1e-6f;
        bool isIdentity = MathF.Abs(scale.X - 1f) <= 1e-6f && MathF.Abs(scale.Y - 1f) <= 1e-6f;
        return !isZero && !isIdentity;
    }

    private static bool IsNonZeroTexScale(Vector2 scale) =>
        float.IsFinite(scale.X)
        && float.IsFinite(scale.Y)
        && (MathF.Abs(scale.X) > 1e-6f || MathF.Abs(scale.Y) > 1e-6f);

    private static bool HasExplicitNonDefaultTexOffset(Vector2 offset) =>
        float.IsFinite(offset.X)
        && float.IsFinite(offset.Y)
        && (MathF.Abs(offset.X) > 1e-6f || MathF.Abs(offset.Y) > 1e-6f);

    private static bool AreVector2Close(Vector2 a, Vector2 b) =>
        MathF.Abs(a.X - b.X) <= 1e-6f && MathF.Abs(a.Y - b.Y) <= 1e-6f;

    private static KeyValuePair<string, T>[] ToArray<T>(Dictionary<string, T> dict)
    {
        if (dict.Count == 0)
        {
            return Array.Empty<KeyValuePair<string, T>>();
        }

        var result = new KeyValuePair<string, T>[dict.Count];
        int i = 0;
        foreach (var kvp in dict)
        {
            result[i++] = kvp;
        }
        return result;
    }
}
