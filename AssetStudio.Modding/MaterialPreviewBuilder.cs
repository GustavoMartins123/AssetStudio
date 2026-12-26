using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AssetStudio;

namespace AssetStudio.Modding;

internal sealed class MaterialPreviewData
{
    public MaterialPreviewData(
        string infoText,
        Texture2D? previewTexture,
        string? resolvedShaderName = null,
        MaterialPbrSurface? pbrSurface = null,
        Texture2D? normalTexture = null,
        Texture2D? maskOrMetallicRoughnessTexture = null,
        Texture2D? occlusionTexture = null,
        Texture2D? emissionTexture = null,
        Texture2D? specularTexture = null,
        Texture2D? detailAlbedoTexture = null,
        Texture2D? detailNormalTexture = null,
        Texture2D? heightTexture = null,
        ReconstructedMaterial? reconstructedMaterial = null)
    {
        InfoText = infoText;
        PreviewTexture = previewTexture;
        ResolvedShaderName = resolvedShaderName ?? string.Empty;
        PbrSurface = pbrSurface;
        NormalTexture = normalTexture;
        MaskOrMetallicRoughnessTexture = maskOrMetallicRoughnessTexture;
        OcclusionTexture = occlusionTexture;
        EmissionTexture = emissionTexture;
        SpecularTexture = specularTexture;
        DetailAlbedoTexture = detailAlbedoTexture;
        DetailNormalTexture = detailNormalTexture;
        HeightTexture = heightTexture;
        ReconstructedMaterial = reconstructedMaterial;
    }

    public string InfoText { get; }
    public Texture2D? PreviewTexture { get; }
    public string ResolvedShaderName { get; }
    public MaterialPbrSurface? PbrSurface { get; }
    public Texture2D? NormalTexture { get; }
    public Texture2D? MaskOrMetallicRoughnessTexture { get; }
    public Texture2D? OcclusionTexture { get; }
    public Texture2D? EmissionTexture { get; }
    public Texture2D? SpecularTexture { get; }
    public Texture2D? DetailAlbedoTexture { get; }
    public Texture2D? DetailNormalTexture { get; }
    public Texture2D? HeightTexture { get; }
    public ReconstructedMaterial? ReconstructedMaterial { get; }
}

internal sealed class MaterialPreviewBuilder
{
    public static readonly string[] PreferredTextureSlots =
    {
        "_BaseMap",
        "_MainTex",
        "texture",
        "Texture",
        "_Texture",
        "_BaseColorMap",
        "_BaseColorTexture",
        "_Diffuse",
        "_AlbedoMap",
        "_Albedo",
        "_MainTexture",
        "_BaseColorTex",
        "_AlbedoTex",
        "_DiffuseTex",
        "_DiffuseMap",
        "_FaceTex",
        "_BaseEyeIrisMap",
        "_EyeIrisMap",
        "_IrisMap",
        "_IrisTex",
        "_EyeTex",
        "_EyeMap",
        "_BaseEyeWhiteMap"
    };

    public static readonly HashSet<string> NonDiffuseTextureSlots = new(StringComparer.OrdinalIgnoreCase)
    {
        "_BumpMap",
        "_NormalMap",
        "_DetailNormalMap",
        "_DetailNormalMapScale",
        "_Normal",
        "Normal",
        "normal",
        "_MetallicGlossMap",
        "_SpecGlossMap",
        "_OcclusionMap",
        "_EmissionMap",
        "_ParallaxMap",
        "_DetailMask",
        "_Cubemap",
        "_ReflectionTex",
        "_ShadowMap",
        "_MaskTexture",
        "_MaskMap",
        "_Mask",
        "_WeatheringMask",
        "_EmissionMask",
        "_MatcapMap",
        "_Matcap",
        "_MatcapTex",
        "_MatcapMaskMap",
        "_WetTexture",
        "_BaseEyeHighlightMap",
        "_BaseEyeHighlightMapBackup",
        "_BaseEyePupilMap",
        "_BaseEyePupilMapBackup",
        "_UVScrollTexture1",
        "_UVScrollTexture2",
        "_RoughnessMap",
        "_MetallicMap",
        "_AOMap",
        "_AmbientOcclusionMap",
        "_SpecularMap",
        "_SpecMap",
        "_RampMap",
        "_RampTex",
        "_Ramp",
        "_ToonRamp",
        "_LUT",
        "_LutTex",
        "_OutlineTex",
        "_OutlineMap"
    };

    private readonly AssetsManager assetsManager;
    private readonly Func<Material, Material?> resolveMaterialForPreview;
    private readonly Func<Material, string, Texture2D?> getMaterialTextureSlot;
    private readonly Func<Material, Texture2D?> findTextureForMaterial;

    public MaterialPreviewBuilder(
        AssetsManager assetsManager,
        Func<Material, Material?> resolveMaterialForPreview,
        Func<Material, string, Texture2D?> getMaterialTextureSlot,
        Func<Material, Texture2D?> findTextureForMaterial)
    {
        this.assetsManager = assetsManager;
        this.resolveMaterialForPreview = resolveMaterialForPreview;
        this.getMaterialTextureSlot = getMaterialTextureSlot;
        this.findTextureForMaterial = findTextureForMaterial;
    }

    public MaterialPreviewData Build(Material material)
    {
        // Walk the full m_Parent variant chain so child ST overrides, m_InvalidKeywords,
        // m_ModifiedSerializedProperties, and m_LockedProperties are never lost.
        var chain = new List<Material>(4);
        var seen = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        Material? cursor = material;
        while (cursor != null && seen.Add(cursor))
        {
            chain.Add(cursor);
            if (cursor.m_Parent == null || cursor.m_Parent.IsNull)
            {
                break;
            }

            if (cursor.m_Parent.TryGet(out var loadedParent) && loadedParent != null)
            {
                cursor = loadedParent;
                continue;
            }

            break;
        }

        var displayMaterial = resolveMaterialForPreview(material) ?? material;
        if (!seen.Contains(displayMaterial))
        {
            chain.Add(displayMaterial);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Material: {material.m_Name}");
        if (!ReferenceEquals(displayMaterial, material))
        {
            sb.AppendLine($"Parent material: {displayMaterial.m_Name}");
        }

        var resolvedShaderName = string.Empty;
        for (int m = 0; m < chain.Count; m++)
        {
            if (chain[m].m_Shader != null && !chain[m].m_Shader.IsNull)
            {
                resolvedShaderName = AppendShaderReference(sb, chain[m]);
                break;
            }
        }
        if (string.IsNullOrEmpty(resolvedShaderName) && (chain.Count == 0 || chain[0].m_Shader == null || chain[0].m_Shader.IsNull))
        {
            resolvedShaderName = AppendShaderReference(sb, displayMaterial);
        }

        sb.AppendLine();
        sb.AppendLine("Texture slots:");

        var mergedTexEnvs = new Dictionary<string, (UnityTexEnv Value, Material Owner)>(StringComparer.OrdinalIgnoreCase);
        var texEnvOrder = new List<string>();
        for (int m = 0; m < chain.Count; m++)
        {
            var owner = chain[m];
            var ownerEnvs = owner.m_SavedProperties?.m_TexEnvs;
            if (ownerEnvs == null) continue;
            for (int i = 0; i < ownerEnvs.Length; i++)
            {
                var key = ownerEnvs[i].Key;
                var val = ownerEnvs[i].Value;
                if (string.IsNullOrWhiteSpace(key) || val == null) continue;
                if (!mergedTexEnvs.TryGetValue(key, out var existing))
                {
                    mergedTexEnvs[key] = (val, owner);
                    texEnvOrder.Add(key);
                }
                else if (existing.Value.m_Texture == null || existing.Value.m_Texture.IsNull)
                {
                    var merged = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(existing.Value, val);
                    var nextOwner = val.m_Texture != null && !val.m_Texture.IsNull ? owner : existing.Owner;
                    mergedTexEnvs[key] = (merged, nextOwner);
                }
            }
        }

        if (texEnvOrder.Count == 0)
        {
            sb.AppendLine("  <none>");
        }

        var resolvedSlots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
        var nonNullResolvedSlots = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        foreach (var slotName in texEnvOrder)
        {
            var (texEnvValue, owner) = mergedTexEnvs[slotName];
            sb.Append($"  {slotName}: ");
            var textureRef = texEnvValue?.m_Texture;
            var texture = texEnvValue != null
                ? (getMaterialTextureSlot(owner, slotName) ?? getMaterialTextureSlot(displayMaterial, slotName))
                : null;
            resolvedSlots[slotName] = texture;
            if (texture != null)
            {
                nonNullResolvedSlots[slotName] = texture;
            }

            if (texture != null && textureRef != null)
            {
                sb.AppendLine($"{texture.m_Name} ({texture.m_Width}x{texture.m_Height}, {texture.m_TextureFormat})");
                sb.AppendLine($"    FileID: {textureRef.m_FileID}, PathID: {textureRef.m_PathID}");
                sb.AppendLine($"    Scale: {texEnvValue?.m_Scale.X}, {texEnvValue?.m_Scale.Y}");
                sb.AppendLine($"    Offset: {texEnvValue?.m_Offset.X}, {texEnvValue?.m_Offset.Y}");
            }
            else
            {
                sb.AppendLine(textureRef == null || textureRef.IsNull
                    ? "null"
                    : $"missing (FileID: {textureRef.m_FileID}, PathID: {textureRef.m_PathID})");
            }
        }

        AppendScalarProperties(sb, material);

        var previewTexture = SelectMainTexture(material, resolvedSlots);
        if (previewTexture == null)
        {
            previewTexture = SelectMainTexture(displayMaterial, resolvedSlots);
        }
        if (previewTexture == null)
        {
            previewTexture = findTextureForMaterial(material) ?? findTextureForMaterial(displayMaterial);
        }

        var reconstructed = UnifiedMaterialReconstructor.Reconstruct(
            material,
            resolvedShaderName: string.IsNullOrWhiteSpace(resolvedShaderName) ? null : resolvedShaderName,
            resolvedTextures: nonNullResolvedSlots);
        var pbrSurface = reconstructed.ToPbrSurface();

        var normalTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("Normal"))
            ?? ResolveSlotTexture(resolvedSlots, pbrSurface.NormalSlot);
        var maskTex = ResolveSlotTexture(resolvedSlots, pbrSurface.MetallicRoughnessOrMaskSlot);
        var occlusionTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("Occlusion"))
            ?? ResolveSlotTexture(resolvedSlots, pbrSurface.OcclusionSlot);
        var emissionTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("Emission"))
            ?? ResolveSlotTexture(resolvedSlots, pbrSurface.EmissionSlot);
        var specularTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("Specular"))
            ?? ResolveSlotTexture(resolvedSlots, pbrSurface.SpecularSlot);
        var detailAlbedoTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("DetailAlbedo"));
        var detailNormalTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("DetailNormal"));
        var heightTex = ResolveBindingTexture(resolvedSlots, reconstructed.GetTextureBinding("Height"));

        if (pbrSurface.CanRenderVisualPreview)
        {
            sb.AppendLine();
            sb.AppendLine(pbrSurface.BuildSummaryBlock());
        }

        return new MaterialPreviewData(
            sb.ToString(),
            previewTexture,
            resolvedShaderName,
            pbrSurface,
            normalTex,
            maskTex,
            occlusionTex,
            emissionTex,
            specularTex,
            detailAlbedoTex,
            detailNormalTex,
            heightTex,
            reconstructed);
    }

    private static Texture2D? ResolveBindingTexture(
        IReadOnlyDictionary<string, Texture2D?> resolvedSlots,
        MaterialTextureBinding? binding)
    {
        if (binding == null || string.IsNullOrWhiteSpace(binding.PropertyName))
        {
            return null;
        }

        return TryGetSlotTexture(resolvedSlots, binding.PropertyName, out var tex) ? tex : null;
    }

    private static Texture2D? ResolveSlotTexture(
        IReadOnlyDictionary<string, Texture2D?> resolvedSlots,
        MaterialPbrTextureSlot? slot)
    {
        if (slot == null || string.IsNullOrWhiteSpace(slot.PropertyName))
        {
            return null;
        }

        return TryGetSlotTexture(resolvedSlots, slot.PropertyName, out var tex) ? tex : null;
    }

    public static bool IsPreferredTextureSlot(string? propertyName)
    {
        return !string.IsNullOrWhiteSpace(propertyName)
            && PreferredTextureSlots.Contains(propertyName, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsNonDiffuseTextureSlot(string? propertyName)
    {
        return !string.IsNullOrWhiteSpace(propertyName)
            && NonDiffuseTextureSlots.Contains(propertyName);
    }

    public static string? SelectMainTextureSlotName(Material? displayMaterial)
    {
        var texEnvs = displayMaterial?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null || texEnvs.Length == 0)
        {
            return null;
        }

        foreach (var preferredSlot in PreferredTextureSlots)
        {
            foreach (var texEnv in texEnvs)
            {
                if (string.Equals(texEnv.Key, preferredSlot, StringComparison.OrdinalIgnoreCase)
                    && texEnv.Value?.m_Texture != null
                    && !texEnv.Value.m_Texture.IsNull)
                {
                    return texEnv.Key;
                }
            }
        }

        foreach (var texEnv in texEnvs)
        {
            if (!string.IsNullOrWhiteSpace(texEnv.Key)
                && !IsNonDiffuseTextureSlot(texEnv.Key)
                && texEnv.Value?.m_Texture != null
                && !texEnv.Value.m_Texture.IsNull)
            {
                return texEnv.Key;
            }
        }

        return null;
    }

    public static Texture2D? SelectMainTexture(Material? displayMaterial, IReadOnlyDictionary<string, Texture2D?>? textureSlots)
    {
        if (textureSlots == null || textureSlots.Count == 0)
        {
            return null;
        }

        foreach (var preferredSlot in PreferredTextureSlots)
        {
            if (TryGetSlotTexture(textureSlots, preferredSlot, out var preferredTex) && preferredTex != null)
            {
                return preferredTex;
            }
        }

        var texEnvs = displayMaterial?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            foreach (var env in texEnvs)
            {
                if (string.IsNullOrWhiteSpace(env.Key) || IsNonDiffuseTextureSlot(env.Key))
                {
                    continue;
                }

                if (TryGetSlotTexture(textureSlots, env.Key, out var tex) && tex != null)
                {
                    return tex;
                }
            }
        }
        else
        {
            foreach (var kvp in textureSlots)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !IsNonDiffuseTextureSlot(kvp.Key) && kvp.Value != null)
                {
                    return kvp.Value;
                }
            }
        }

        return null;
    }

    private static bool TryGetSlotTexture(
        IReadOnlyDictionary<string, Texture2D?> textureSlots,
        string slotName,
        out Texture2D? texture)
    {
        if (textureSlots.TryGetValue(slotName, out texture))
        {
            return true;
        }

        foreach (var kvp in textureSlots)
        {
            if (string.Equals(kvp.Key, slotName, StringComparison.OrdinalIgnoreCase))
            {
                texture = kvp.Value;
                return true;
            }
        }

        texture = null;
        return false;
    }

    private string AppendShaderReference(StringBuilder sb, Material material)
    {
        var shaderRef = material.m_Shader;
        if (shaderRef == null || shaderRef.IsNull)
        {
            sb.AppendLine("Shader: <none>");
            return string.Empty;
        }

        var shaderName = TryGetLoadedShaderName(shaderRef);
        var sourceName = string.Empty;
        if (shaderRef.TryGetAssetsFile(out var shaderFile))
        {
            sourceName = shaderFile.fileName;
            if (string.IsNullOrWhiteSpace(shaderName))
            {
                var shaderHandle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(shaderFile, shaderRef.m_PathID));
                shaderName = shaderHandle?.Name;
            }
        }

        var resolvedName = shaderName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            shaderName = "unloaded or unsupported shader";
        }

        sb.AppendLine($"Shader: {shaderName} (FileID: {shaderRef.m_FileID}, PathID: {shaderRef.m_PathID})");
        if (!string.IsNullOrWhiteSpace(sourceName))
        {
            sb.AppendLine($"Shader source: {sourceName}");
        }

        return resolvedName;
    }

    private static string? TryGetLoadedShaderName(PPtr<Shader> shaderRef)
    {
        if (shaderRef == null || !shaderRef.TryGetAssetsFile(out var sourceFile) || sourceFile?.ObjectsDic == null)
        {
            return null;
        }

        lock (sourceFile)
        {
            if (sourceFile.ObjectsDic.TryGetValue(shaderRef.m_PathID, out var loadedObject) && loadedObject is Shader shader)
            {
                return shader.m_ParsedForm?.m_Name ?? shader.m_Name;
            }
        }

        return null;
    }

    private static void AppendScalarProperties(StringBuilder sb, Material material)
    {
        var properties = material.m_SavedProperties;
        if (properties == null)
        {
            return;
        }

        AppendIntProperties(sb, properties.m_Ints);
        AppendFloatProperties(sb, properties.m_Floats);
        AppendColorProperties(sb, properties.m_Colors);
    }

    private static void AppendIntProperties(StringBuilder sb, KeyValuePair<string, int>[]? values)
    {
        sb.AppendLine();
        sb.AppendLine("Int properties:");
        if (values == null || values.Length == 0)
        {
            sb.AppendLine("  <none>");
            return;
        }

        foreach (var value in values)
        {
            sb.AppendLine($"  {value.Key}: {value.Value.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static void AppendFloatProperties(StringBuilder sb, KeyValuePair<string, float>[]? values)
    {
        sb.AppendLine();
        sb.AppendLine("Float properties:");
        if (values == null || values.Length == 0)
        {
            sb.AppendLine("  <none>");
            return;
        }

        foreach (var value in values)
        {
            sb.AppendLine($"  {value.Key}: {value.Value.ToString("0.######", CultureInfo.InvariantCulture)}");
        }
    }

    private static void AppendColorProperties(StringBuilder sb, KeyValuePair<string, Color>[]? values)
    {
        sb.AppendLine();
        sb.AppendLine("Color properties:");
        if (values == null || values.Length == 0)
        {
            sb.AppendLine("  <none>");
            return;
        }

        foreach (var value in values)
        {
            var color = value.Value;
            sb.AppendLine(
                $"  {value.Key}: R={color.R.ToString("0.######", CultureInfo.InvariantCulture)}, " +
                $"G={color.G.ToString("0.######", CultureInfo.InvariantCulture)}, " +
                $"B={color.B.ToString("0.######", CultureInfo.InvariantCulture)}, " +
                $"A={color.A.ToString("0.######", CultureInfo.InvariantCulture)}");
        }
    }
}
