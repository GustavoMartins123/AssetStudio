using System;
using System.Collections.Generic;

namespace AssetStudio;

public partial class ModelConverter
{
    private sealed class MaterialInputs
    {
        internal Dictionary<string, Color> Colors { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, float> Numbers { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal HashSet<string> Keywords { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal List<(Material Owner, KeyValuePair<string, UnityTexEnv> Entry)> TextureSlots { get; } = new();
        internal int RenderQueue { get; }
        internal Shader? Shader { get; }
        internal string ShaderName { get; }
        internal ParsedShaderInspection Inspection { get; }
        internal ShaderPropertyMetadata? Metadata { get; }

        internal MaterialInputs(Material material)
        {
            // Visit the variant before its parent. Child ST overrides apply onto an inherited
            // texture binding, and closer invalid keywords suppress inherited ancestor keywords.
            var visited = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            var textureSlotIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pendingTextureOverrides = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
            var pendingInvalidKeywords = new HashSet<string>(StringComparer.Ordinal);
            var chain = new List<Material>();
            Material? current = material;
            while (current != null && visited.Add(current))
            {
                chain.Add(current);
                MergeProperties(current, textureSlotIndices, pendingTextureOverrides, pendingInvalidKeywords);
                if (RenderQueue == 0 && current.m_CustomRenderQueue > 0)
                    RenderQueue = current.m_CustomRenderQueue;

                var parent = current.m_Parent;
                if (parent == null || parent.IsNull || !parent.TryGet(out current))
                    break;
            }

            (Shader, ShaderName) = ResolveShader(chain);
            Inspection = InspectParsedShader(Shader);
            Metadata = ShaderPropertyMetadata.GetOrCreate(Shader);
            foreach (var tag in Inspection.SubShaderTags)
                Tags.TryAdd(tag.Key, tag.Value);
        }

        private void MergeProperties(
            Material current,
            Dictionary<string, int> textureSlotIndices,
            Dictionary<string, UnityTexEnv> pendingTextureOverrides,
            HashSet<string> pendingInvalidKeywords)
        {
            var properties = current.m_SavedProperties;
            if (properties?.m_Colors is { } colors)
                foreach (var pair in colors)
                    if (!string.IsNullOrEmpty(pair.Key))
                        Colors.TryAdd(pair.Key, pair.Value);
            if (properties?.m_Floats is { } floats)
                foreach (var pair in floats)
                    if (!string.IsNullOrEmpty(pair.Key))
                        Numbers.TryAdd(pair.Key, pair.Value);
            if (properties?.m_Ints is { } ints)
                foreach (var pair in ints)
                    if (!string.IsNullOrEmpty(pair.Key))
                        Numbers.TryAdd(pair.Key, pair.Value);
            if (properties?.m_TexEnvs is { } textures)
            {
                foreach (var pair in textures)
                {
                    if (string.IsNullOrEmpty(pair.Key) || pair.Value == null)
                        continue;

                    bool hasTexture = pair.Value.m_Texture != null && !pair.Value.m_Texture.IsNull;
                    if (!hasTexture)
                    {
                        if (!textureSlotIndices.ContainsKey(pair.Key))
                            pendingTextureOverrides.TryAdd(pair.Key, pair.Value);
                        continue;
                    }

                    if (!textureSlotIndices.ContainsKey(pair.Key))
                    {
                        var effective = pair.Value;
                        if (pendingTextureOverrides.Remove(pair.Key, out var childOverride))
                        {
                            effective = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(childOverride, pair.Value);
                        }
                        textureSlotIndices[pair.Key] = TextureSlots.Count;
                        TextureSlots.Add((current, new KeyValuePair<string, UnityTexEnv>(pair.Key, effective)));
                    }
                }
            }
            if (current.m_InvalidKeywords is { } invalidKeywords)
            {
                foreach (var key in invalidKeywords)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        var trimmed = key.Trim();
                        if (!Keywords.Contains(trimmed))
                            pendingInvalidKeywords.Add(trimmed);
                    }
                }
            }
            if (current.m_ValidKeywords is { } keywords)
            {
                foreach (var key in keywords)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        var trimmed = key.Trim();
                        if (!pendingInvalidKeywords.Contains(trimmed))
                            Keywords.Add(trimmed);
                    }
                }
            }
            if (current.stringTagMap is { } tags)
                foreach (var pair in tags)
                    if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                        Tags.TryAdd(pair.Key, pair.Value);
        }

        private static (Shader? Shader, string ShaderName) ResolveShader(List<Material> chain)
        {
            foreach (var current in chain)
            {
                var shaderRef = current.m_Shader;
                if (shaderRef != null && !shaderRef.IsNull)
                {
                    if (shaderRef.TryGet(out var shader) && shader != null)
                    {
                        var name = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                            ? shader.m_ParsedForm.m_Name
                            : (shader.m_Name ?? string.Empty);
                        return (shader, name);
                    }

                    if (TryFindShaderInMaterialScope(current, shaderRef, out var externalShader, out var indexedName))
                    {
                        var name = externalShader != null
                            ? (!string.IsNullOrWhiteSpace(externalShader.m_ParsedForm?.m_Name) ? externalShader.m_ParsedForm.m_Name : (externalShader.m_Name ?? string.Empty))
                            : (indexedName ?? string.Empty);
                        return (externalShader, name);
                    }
                }
            }
            return (null, string.Empty);
        }
    }
}
