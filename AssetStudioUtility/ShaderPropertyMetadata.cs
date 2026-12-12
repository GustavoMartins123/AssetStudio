#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    /// <summary>
    /// Unity SerializedProperty.m_Flags bitmask (ShaderUtil / SerializedPropertyFlag).
    /// </summary>
    [Flags]
    public enum ShaderPropertyFlags : uint
    {
        None = 0u,
        HideInInspector = 0x001u,
        PerRendererData = 0x002u,
        NoScaleOffset = 0x004u,
        Normal = 0x008u,
        Hdr = 0x010u,
        Gamma = 0x020u,
        NonModifiableTextureData = 0x040u,
        MainTexture = 0x200u,
        MainColor = 0x400u,
    }

    public enum ShaderTextureSemanticRole
    {
        Unknown = 0,
        Albedo,
        Normal,
        Metallic,
        Specular,
        Roughness,
        Occlusion,
        Emission,
        Mask,
        Alpha,
        Auxiliary,
    }

    public enum ShaderCompositeKind
    {
        None = 0,
        ChannelPalette,
        MultiLayerOverlay,
        ProceduralColorTint,
    }

    public sealed record ShaderCompositeClassification(
        ShaderCompositeKind Kind,
        bool CanBakeAlbedoOnGpu,
        string Reason,
        IReadOnlyList<string> ContributingTextureSlots,
        IReadOnlyList<string> ContributingColorProperties)
    {
        public static ShaderCompositeClassification None { get; } = new(
            ShaderCompositeKind.None,
            CanBakeAlbedoOnGpu: false,
            Reason: string.Empty,
            ContributingTextureSlots: Array.Empty<string>(),
            ContributingColorProperties: Array.Empty<string>());

        public bool IsComposite => Kind != ShaderCompositeKind.None;
    }

    public sealed class ShaderPropertyDescriptor
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public SerializedPropertyType Type { get; init; }
        public ShaderPropertyFlags Flags { get; init; }
        public TextureDimension TextureDimension { get; init; }
        public string DefaultTextureName { get; init; } = string.Empty;
        public Color? DefaultColor { get; init; }
        public float? DefaultFloat { get; init; }
        public int OrderIndex { get; init; }
        public ShaderTextureSemanticRole InferredTextureRole { get; init; }

        public bool IsHiddenInInspector => (Flags & ShaderPropertyFlags.HideInInspector) != 0;
        public bool IsPerRendererData => (Flags & ShaderPropertyFlags.PerRendererData) != 0;
        public bool IsNormalFlag => (Flags & ShaderPropertyFlags.Normal) != 0;
        public bool IsHdr => (Flags & ShaderPropertyFlags.Hdr) != 0;
        public bool IsNonModifiableTexture => (Flags & ShaderPropertyFlags.NonModifiableTextureData) != 0;
        public bool IsMainTexture => (Flags & ShaderPropertyFlags.MainTexture) != 0;
        public bool IsMainColor => (Flags & ShaderPropertyFlags.MainColor) != 0;

        public bool IsNon2DTexture =>
            Type == SerializedPropertyType.Texture
            && TextureDimension is TextureDimension.Tex3D
                or TextureDimension.Cube
                or TextureDimension.Tex2DArray
                or TextureDimension.CubeArray;

        public string DisplayLabel =>
            !string.IsNullOrWhiteSpace(Description)
            && !string.Equals(Description, Name, StringComparison.OrdinalIgnoreCase)
                ? $"{Description} ({Name})"
                : Name;
    }

    /// <summary>
    /// Lazy, per-Shader cached reflection of Unity's <c>m_ParsedForm.m_PropInfo.m_Props</c>.
    /// Computed strictly on demand when resolving PBR preview, exporting a material, or editing it,
    /// and automatically released via <see cref="ConditionalWeakTable{TKey, TValue}"/> when the <see cref="Shader"/> is GC'd.
    /// </summary>
    public sealed class ShaderPropertyMetadata
    {
        private static readonly ConditionalWeakTable<Shader, ShaderPropertyMetadata> Cache = new();

        private static readonly string[] StandardMainTextureNames =
        {
            "_BaseMap",
            "_BaseColorMap",
            "_BASE_COLOR_MAP",
            "_Base_Color_Map",
            "_MainTex",
            "_MainTexture",
            "_Main_Tex",
            "_AlbedoMap",
            "_Albedo",
            "_AlbedoTex",
            "_AlbedoTexture",
            "_BaseColorTexture",
            "_BaseColorTex",
            "_BaseTex",
            "_BaseTexture",
            "_DiffuseMap",
            "_Diffuse",
            "_DiffuseTex",
            "_UnlitColorMap",
            "_ColorMap",
        };

        private static readonly string[] StandardMainColorNames =
        {
            "_BaseColor",
            "_BASE_COLOR",
            "_Base_Color",
            "_Color",
            "_UnlitColor",
            "_AlbedoColor",
            "_MainColor",
            "_DiffuseColor",
            "_TintColor",
            "_Tint",
        };

        private static readonly string[] GeneratedInternalPrefixes =
        {
            "_SampleTexture2D_",
            "_SampleTexture2DArray_",
            "_SampleTexture2DLOD_",
            "_SampleTexture3D_",
            "_SampleCubemap_",
            "_CubemapAsset_",
            "_Texture2DAsset_",
            "_Texture3DAsset_",
            "_Texture2DArrayAsset_",
            "_VirtualTexture_",
        };

        public string ShaderName { get; }
        public bool IsShaderGraph { get; }
        public bool HasCompiledPrograms { get; }
        public IReadOnlyList<ShaderPropertyDescriptor> Properties { get; }
        public IReadOnlyDictionary<string, ShaderPropertyDescriptor> ByName { get; }
        public string? DeclaredMainTextureProperty { get; }
        public ShaderPropertyDescriptor? DeclaredMainTextureDescriptor { get; }
        public string? DeclaredMainColorProperty { get; }
        public ShaderPropertyDescriptor? DeclaredMainColorDescriptor { get; }
        public bool HasDeclaredProperties => Properties.Count > 0;

        private ShaderPropertyMetadata(Shader shader)
        {
            ShaderName = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                ? shader.m_ParsedForm.m_Name.Trim()
                : (shader.m_Name ?? string.Empty).Trim();
            HasCompiledPrograms = shader.platforms != null && shader.platforms.Length > 0;

            var props = shader.m_ParsedForm?.m_PropInfo?.m_Props;
            if (props == null || props.Length == 0)
            {
                Properties = Array.Empty<ShaderPropertyDescriptor>();
                ByName = new Dictionary<string, ShaderPropertyDescriptor>(StringComparer.OrdinalIgnoreCase);
                IsShaderGraph = ShaderName.StartsWith("Shader Graphs/", StringComparison.OrdinalIgnoreCase);
                return;
            }

            var list = new List<ShaderPropertyDescriptor>(props.Length);
            var byName = new Dictionary<string, ShaderPropertyDescriptor>(props.Length, StringComparer.OrdinalIgnoreCase);
            bool looksLikeShaderGraph = ShaderName.StartsWith("Shader Graphs/", StringComparison.OrdinalIgnoreCase);

            for (int i = 0; i < props.Length; i++)
            {
                var prop = props[i];
                if (prop == null || string.IsNullOrWhiteSpace(prop.m_Name))
                {
                    continue;
                }

                var flags = (ShaderPropertyFlags)prop.m_Flags;
                var desc = (prop.m_Description ?? string.Empty).Trim();
                var texDim = prop.m_DefTexture?.m_TexDim ?? TextureDimension.None;
                var defTexName = (prop.m_DefTexture?.m_DefaultName ?? string.Empty).Trim();

                if (!looksLikeShaderGraph
                    && ((flags & ShaderPropertyFlags.NonModifiableTextureData) != 0
                        || IsGeneratedInternalPropertyName(prop.m_Name)
                        || IsShaderGraphGuidPropertyName(prop.m_Name)))
                {
                    looksLikeShaderGraph = true;
                }

                Color? defColor = null;
                float? defFloat = null;
                if (prop.m_DefValue != null)
                {
                    if ((prop.m_Type == SerializedPropertyType.Color || prop.m_Type == SerializedPropertyType.Vector)
                        && prop.m_DefValue.Length >= 4)
                    {
                        defColor = new Color(
                            Sanitize(prop.m_DefValue[0], 1f),
                            Sanitize(prop.m_DefValue[1], 1f),
                            Sanitize(prop.m_DefValue[2], 1f),
                            Sanitize(prop.m_DefValue[3], 1f));
                    }
                    else if (prop.m_DefValue.Length >= 1)
                    {
                        defFloat = Sanitize(prop.m_DefValue[0], 0f);
                    }
                }

                var role = prop.m_Type == SerializedPropertyType.Texture
                    ? InferTextureSemanticRole(prop.m_Name, desc, flags, texDim)
                    : ShaderTextureSemanticRole.Unknown;

                var descriptor = new ShaderPropertyDescriptor
                {
                    Name = prop.m_Name,
                    Description = desc,
                    Type = prop.m_Type,
                    Flags = flags,
                    TextureDimension = texDim,
                    DefaultTextureName = defTexName,
                    DefaultColor = defColor,
                    DefaultFloat = defFloat,
                    OrderIndex = i,
                    InferredTextureRole = role,
                };

                list.Add(descriptor);
                byName.TryAdd(descriptor.Name, descriptor);
            }

            IsShaderGraph = looksLikeShaderGraph;
            Properties = list;
            ByName = byName;

            DeclaredMainTextureDescriptor = FindDeclaredMainTexture(list, byName);
            DeclaredMainTextureProperty = DeclaredMainTextureDescriptor?.Name;

            DeclaredMainColorDescriptor = FindDeclaredMainColor(list, byName);
            DeclaredMainColorProperty = DeclaredMainColorDescriptor?.Name;
        }

        public static ShaderPropertyMetadata? GetOrCreate(Shader? shader)
        {
            if (shader == null)
            {
                return null;
            }

            var props = shader.m_ParsedForm?.m_PropInfo?.m_Props;
            if (props == null || props.Length == 0)
            {
                return null;
            }

            return Cache.GetValue(shader, static s => new ShaderPropertyMetadata(s));
        }

        public static ShaderPropertyMetadata? ResolveForMaterial(Material? material)
        {
            if (material == null)
            {
                return null;
            }

            var shader = ResolveMaterialShader(material);
            return GetOrCreate(shader);
        }

        public static Shader? ResolveMaterialShader(Material? material)
        {
            if (material == null)
            {
                return null;
            }

            var visited = new HashSet<Material>();
            Material? current = material;
            int depth = 0;
            while (current != null && depth++ < 8 && visited.Add(current))
            {
                if (current.m_Shader != null
                    && !current.m_Shader.IsNull
                    && current.m_Shader.TryGetAssetsFile(out var sf)
                    && sf != null
                    && current.m_Shader.TryGet(out var shader)
                    && shader != null)
                {
                    return shader;
                }

                if (current.m_Parent != null
                    && !current.m_Parent.IsNull
                    && current.m_Parent.TryGetAssetsFile(out var pf)
                    && pf != null
                    && current.m_Parent.TryGet(out var parent)
                    && parent != null)
                {
                    current = parent;
                }
                else
                {
                    break;
                }
            }

            return null;
        }

        public bool TryGetDescriptor(string? propertyName, out ShaderPropertyDescriptor? descriptor)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                descriptor = null;
                return false;
            }

            return ByName.TryGetValue(propertyName, out descriptor);
        }

        public bool ContainsDeclaredProperty(string? propertyName) =>
            !string.IsNullOrWhiteSpace(propertyName) && ByName.ContainsKey(propertyName);

        public bool IsStaleUndeclaredProperty(string? propertyName) =>
            HasDeclaredProperties && !string.IsNullOrWhiteSpace(propertyName) && !ByName.ContainsKey(propertyName);

        public bool IsNonModifiableTexture(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return false;
            }

            if (ByName.TryGetValue(propertyName, out var desc))
            {
                return desc.IsNonModifiableTexture;
            }

            return IsGeneratedInternalPropertyName(propertyName);
        }

        public bool IsNon2DTexture(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return false;
            }

            return ByName.TryGetValue(propertyName, out var desc) && desc.IsNon2DTexture;
        }

        public ShaderTextureSemanticRole GetTextureRole(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return ShaderTextureSemanticRole.Unknown;
            }

            if (ByName.TryGetValue(propertyName, out var desc))
            {
                return desc.InferredTextureRole;
            }

            return IsGeneratedInternalPropertyName(propertyName)
                ? ShaderTextureSemanticRole.Auxiliary
                : ShaderTextureSemanticRole.Unknown;
        }

        public static bool IsGeneratedInternalPropertyName(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return false;
            }

            for (int i = 0; i < GeneratedInternalPrefixes.Length; i++)
            {
                if (propertyName.StartsWith(GeneratedInternalPrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsShaderGraphGuidPropertyName(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return false;
            }

            // Unity Shader Graph legacy generated reference names: Texture2D_<hex>, Color_<hex>, Vector1_..., Boolean_...
            int sep = propertyName.IndexOf('_');
            if (sep <= 0 || sep + 8 > propertyName.Length)
            {
                return false;
            }

            var prefix = propertyName.AsSpan(0, sep);
            if (!prefix.Equals("Texture2D", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Color", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Vector1", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Vector2", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Vector3", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Vector4", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Boolean", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("Cubemap", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int hexLen = Math.Min(8, propertyName.Length - sep - 1);
            if (hexLen < 8)
            {
                return false;
            }

            for (int i = 0; i < hexLen; i++)
            {
                char c = propertyName[sep + 1 + i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Checks whether an asset name explicitly ends with a diffuse/albedo suffix (e.g. <c>T_Character_Mask_Albedo</c>),
        /// which should override false-positive auxiliary words earlier in the object name (like <c>Mask</c>).
        /// </summary>
        public static bool HasExplicitDiffuseTextureAssetSuffix(string? textureName)
        {
            if (string.IsNullOrWhiteSpace(textureName))
            {
                return false;
            }

            var tokens = SplitIdentifierTokens(textureName);
            if (tokens.Count == 0)
            {
                return false;
            }

            int lastIdx = tokens.Count - 1;
            // Skip trailing pure numeric / single-letter resolution or variant tokens like _01, _2k, _A
            while (lastIdx > 0 && (IsAllDigits(tokens[lastIdx]) || tokens[lastIdx].Equals("srgb", StringComparison.OrdinalIgnoreCase)))
            {
                lastIdx--;
            }

            var last = tokens[lastIdx];
            if (last.Equals("albedo", StringComparison.OrdinalIgnoreCase)
                || last.Equals("diffuse", StringComparison.OrdinalIgnoreCase)
                || last.Equals("diff", StringComparison.OrdinalIgnoreCase)
                || last.Equals("basecolor", StringComparison.OrdinalIgnoreCase)
                || last.Equals("basemap", StringComparison.OrdinalIgnoreCase)
                || last.Equals("basetex", StringComparison.OrdinalIgnoreCase)
                || last.Equals("maintex", StringComparison.OrdinalIgnoreCase)
                || last.Equals("color", StringComparison.OrdinalIgnoreCase)
                || last.Equals("col", StringComparison.OrdinalIgnoreCase)
                || last.Equals("bc", StringComparison.OrdinalIgnoreCase)
                || last.Equals("d", StringComparison.OrdinalIgnoreCase))
            {
                // Avoid misclassifying "*ColorMask" / "*AlbedoMask" (handled because last token would be "Mask")
                // and avoid "*EmissionColor" / "*SpecularColor" / "*TintColor" / "*OutlineColor"
                if (lastIdx > 0)
                {
                    var prev = tokens[lastIdx - 1];
                    if (prev.Equals("emission", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("emissive", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("spec", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("specular", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("shadow", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("outline", StringComparison.OrdinalIgnoreCase)
                        || prev.Equals("normal", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (lastIdx >= 1
                && tokens[lastIdx - 1].Equals("base", StringComparison.OrdinalIgnoreCase)
                && (last.Equals("color", StringComparison.OrdinalIgnoreCase) || last.Equals("map", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// On-demand classification of whether a material relies on composite / multi-layer / channel-palette
        /// shading that cannot be reproduced accurately by a single unmodified texture.
        /// </summary>
        public ShaderCompositeClassification ClassifyComposite(Material? material)
        {
            if (material == null || !HasDeclaredProperties)
            {
                return ShaderCompositeClassification.None;
            }

            if (MaterialPbrApproximationResolver.IsUtilityOrHiddenShader(ShaderName))
            {
                return ShaderCompositeClassification.None;
            }

            var (subFamily, _) = MaterialPbrApproximationResolver.ClassifySubFamily(ShaderName, material.m_Name);
            if (subFamily is ShaderPreviewSubFamily.UtilityHiddenOrPostProcess
                or ShaderPreviewSubFamily.CustomWaterOrGlass
                or ShaderPreviewSubFamily.BuiltInSpriteOrUi)
            {
                return ShaderCompositeClassification.None;
            }

            // Standard built-in / URP Lit / HDRP Lit single-surface shaders are not composite custom shaders
            // unless they are layered/terrain shaders.
            bool isStandardSingleSurface = subFamily is ShaderPreviewSubFamily.BuiltInStandard
                or ShaderPreviewSubFamily.BuiltInStandardRoughness
                or ShaderPreviewSubFamily.BuiltInStandardSpecular
                or ShaderPreviewSubFamily.BuiltInAutodeskInteractive
                or ShaderPreviewSubFamily.BuiltInUnlit
                or ShaderPreviewSubFamily.BuiltInLegacyOrMobile
                or ShaderPreviewSubFamily.BuiltInParticles
                or ShaderPreviewSubFamily.UrpLit
                or ShaderPreviewSubFamily.UrpSimpleLit
                or ShaderPreviewSubFamily.UrpComplexLit
                or ShaderPreviewSubFamily.UrpUnlit
                or ShaderPreviewSubFamily.UrpBakedLit
                or ShaderPreviewSubFamily.UrpParticlesLit
                or ShaderPreviewSubFamily.UrpParticlesUnlit
                or ShaderPreviewSubFamily.HdrpLit
                or ShaderPreviewSubFamily.HdrpLitTessellation
                or ShaderPreviewSubFamily.HdrpUnlit
                or ShaderPreviewSubFamily.HdrpDecal;

            if (isStandardSingleSurface && !IsShaderGraph)
            {
                return ShaderCompositeClassification.None;
            }

            var assignedTexSlots = CollectAssignedVisible2DTextureSlots(material);
            var assignedColorProps = CollectDeclaredColorProperties(material);
            bool canBake = HasCompiledPrograms;

            // 1. Channel-Palette / Region-Mask shader (e.g. _paletteMap / SectionMap + _Color0/_Color1/_Color2)
            string? paletteSlot = null;
            foreach (var slot in assignedTexSlots)
            {
                if (IsPaletteOrRegionMaskSlot(slot))
                {
                    paletteSlot = slot;
                    break;
                }
            }

            if (paletteSlot != null && assignedColorProps.Count >= 2)
            {
                var texList = new List<string>(2);
                if (!string.IsNullOrEmpty(DeclaredMainTextureProperty) && assignedTexSlots.Contains(DeclaredMainTextureProperty, StringComparer.OrdinalIgnoreCase))
                {
                    texList.Add(DeclaredMainTextureProperty);
                }
                texList.Add(paletteSlot);
                return new ShaderCompositeClassification(
                    ShaderCompositeKind.ChannelPalette,
                    CanBakeAlbedoOnGpu: canBake,
                    Reason: $"Channel palette mask ({paletteSlot}) + {assignedColorProps.Count} tint color(s)",
                    ContributingTextureSlots: texList,
                    ContributingColorProperties: assignedColorProps);
            }

            // 2. Multi-Layer / Makeup / Decal / Splat Overlay (e.g. MAIN TEX + eyeshadow + cheek + lips, or Splat0..3)
            var colorLayerSlots = new List<string>();
            bool hasExplicitOverlaySlot = false;
            foreach (var slot in assignedTexSlots)
            {
                var role = GetTextureRole(slot);
                if (role is ShaderTextureSemanticRole.Normal
                    or ShaderTextureSemanticRole.Metallic
                    or ShaderTextureSemanticRole.Specular
                    or ShaderTextureSemanticRole.Roughness
                    or ShaderTextureSemanticRole.Occlusion
                    or ShaderTextureSemanticRole.Emission
                    or ShaderTextureSemanticRole.Mask
                    or ShaderTextureSemanticRole.Alpha
                    or ShaderTextureSemanticRole.Auxiliary)
                {
                    continue;
                }

                colorLayerSlots.Add(slot);
                if (IsMultiLayerOverlayName(slot, ByName.TryGetValue(slot, out var d) ? d.Description : string.Empty))
                {
                    hasExplicitOverlaySlot = true;
                }
            }

            if ((hasExplicitOverlaySlot && colorLayerSlots.Count >= 2) || (IsShaderGraph && colorLayerSlots.Count >= 3))
            {
                return new ShaderCompositeClassification(
                    ShaderCompositeKind.MultiLayerOverlay,
                    CanBakeAlbedoOnGpu: canBake,
                    Reason: $"Multi-layer composite ({colorLayerSlots.Count} active color textures)",
                    ContributingTextureSlots: colorLayerSlots,
                    ContributingColorProperties: assignedColorProps);
            }

            // 3. Procedural / Internal-Texture-Driven Shader Graph (e.g. custom hair/gradient shader with empty MAIN TEX + internal NonModifiableTextureData + ALBEDO COLOR)
            if (IsShaderGraph
                && !string.IsNullOrEmpty(DeclaredMainTextureProperty)
                && !assignedTexSlots.Contains(DeclaredMainTextureProperty, StringComparer.OrdinalIgnoreCase)
                && HasAssignedNonModifiable2DTexture(material)
                && assignedColorProps.Count >= 1)
            {
                return new ShaderCompositeClassification(
                    ShaderCompositeKind.ProceduralColorTint,
                    CanBakeAlbedoOnGpu: canBake,
                    Reason: $"Shader Graph internal texture composite + {DeclaredMainColorProperty ?? assignedColorProps[0]}",
                    ContributingTextureSlots: assignedTexSlots,
                    ContributingColorProperties: assignedColorProps);
            }

            return ShaderCompositeClassification.None;
        }

        private List<string> CollectAssignedVisible2DTextureSlots(Material material)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<Material>();
            Material? current = material;
            int depth = 0;

            while (current != null && depth++ < 8 && visited.Add(current))
            {
                var texEnvs = current.m_SavedProperties?.m_TexEnvs;
                if (texEnvs != null)
                {
                    for (int i = 0; i < texEnvs.Length; i++)
                    {
                        var kv = texEnvs[i];
                        if (string.IsNullOrWhiteSpace(kv.Key) || !seen.Add(kv.Key))
                        {
                            continue;
                        }
                        if (kv.Value?.m_Texture == null || kv.Value.m_Texture.IsNull)
                        {
                            continue;
                        }
                        if (!ByName.TryGetValue(kv.Key, out var desc) || desc.IsNonModifiableTexture || desc.IsNon2DTexture)
                        {
                            continue;
                        }
                        if (kv.Value.m_Texture.TryGetAssetsFile(out var tf) && tf != null && kv.Value.m_Texture.TryGet(out var texObj))
                        {
                            if (texObj is not Texture2D)
                            {
                                continue;
                            }
                        }

                        result.Add(kv.Key);
                    }
                }

                if (current.m_Parent != null && !current.m_Parent.IsNull && current.m_Parent.TryGet(out var parent))
                {
                    current = parent;
                }
                else
                {
                    break;
                }
            }

            return result;
        }

        private bool HasAssignedNonModifiable2DTexture(Material material)
        {
            var texEnvs = material.m_SavedProperties?.m_TexEnvs;
            if (texEnvs == null)
            {
                return false;
            }

            for (int i = 0; i < texEnvs.Length; i++)
            {
                var kv = texEnvs[i];
                if (kv.Value?.m_Texture == null || kv.Value.m_Texture.IsNull)
                {
                    continue;
                }

                if (ByName.TryGetValue(kv.Key, out var desc) && desc.IsNonModifiableTexture && !desc.IsNon2DTexture)
                {
                    return true;
                }
            }

            return false;
        }

        private List<string> CollectDeclaredColorProperties(Material material)
        {
            var result = new List<string>();
            var savedColors = material.m_SavedProperties?.m_Colors;
            var savedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (savedColors != null)
            {
                for (int i = 0; i < savedColors.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(savedColors[i].Key))
                    {
                        savedNames.Add(savedColors[i].Key);
                    }
                }
            }

            foreach (var prop in Properties)
            {
                if (prop.Type != SerializedPropertyType.Color || prop.IsHiddenInInspector)
                {
                    continue;
                }
                if (IsAuxiliaryColorName(prop.Name, prop.Description))
                {
                    continue;
                }
                if (savedNames.Contains(prop.Name) || prop.DefaultColor.HasValue)
                {
                    result.Add(prop.Name);
                }
            }

            return result;
        }

        private static ShaderPropertyDescriptor? FindDeclaredMainTexture(
            List<ShaderPropertyDescriptor> list,
            Dictionary<string, ShaderPropertyDescriptor> byName)
        {
            // 1. Explicit Unity [MainTexture] attribute (0x200)
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.Type == SerializedPropertyType.Texture
                    && p.IsMainTexture
                    && !p.IsNonModifiableTexture
                    && !p.IsNon2DTexture)
                {
                    return p;
                }
            }

            // 2. Standard Unity / URP / HDRP / custom main texture property names declared in this shader
            for (int i = 0; i < StandardMainTextureNames.Length; i++)
            {
                if (byName.TryGetValue(StandardMainTextureNames[i], out var p)
                    && p.Type == SerializedPropertyType.Texture
                    && !p.IsNonModifiableTexture
                    && !p.IsNon2DTexture)
                {
                    return p;
                }
            }

            // 3. Shader Graph Blackboard description explicitly indicating main/albedo texture (e.g. Texture2D_<hex> -> "MAIN TEX")
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.Type == SerializedPropertyType.Texture
                    && !p.IsNonModifiableTexture
                    && !p.IsNon2DTexture
                    && p.InferredTextureRole == ShaderTextureSemanticRole.Albedo)
                {
                    return p;
                }
            }

            return null;
        }

        private static ShaderPropertyDescriptor? FindDeclaredMainColor(
            List<ShaderPropertyDescriptor> list,
            Dictionary<string, ShaderPropertyDescriptor> byName)
        {
            // 1. Explicit Unity [MainColor] attribute (0x400)
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.Type == SerializedPropertyType.Color && p.IsMainColor)
                {
                    return p;
                }
            }

            // 2. Standard Unity main color names declared in this shader
            for (int i = 0; i < StandardMainColorNames.Length; i++)
            {
                if (byName.TryGetValue(StandardMainColorNames[i], out var p)
                    && p.Type == SerializedPropertyType.Color)
                {
                    return p;
                }
            }

            // 3. Shader Graph Blackboard description indicating Albedo / Base Color / Main Color (e.g. Color_<hex> -> "ALBEDO COLOR")
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.Type == SerializedPropertyType.Color
                    && !p.IsHiddenInInspector
                    && IsExplicitMainColorDescription(p.Name, p.Description))
                {
                    return p;
                }
            }

            return null;
        }

        private static bool IsExplicitMainColorDescription(string name, string desc)
        {
            if (string.IsNullOrWhiteSpace(desc))
            {
                return false;
            }

            if (IsAuxiliaryColorName(name, desc))
            {
                return false;
            }

            return desc.IndexOf("albedo", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.IndexOf("base color", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.IndexOf("basecolor", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.IndexOf("main color", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.IndexOf("maincolor", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.IndexOf("diffuse", StringComparison.OrdinalIgnoreCase) >= 0
                || desc.Equals("color", StringComparison.OrdinalIgnoreCase)
                || desc.Equals("tint", StringComparison.OrdinalIgnoreCase)
                || desc.Equals("hair color", StringComparison.OrdinalIgnoreCase)
                || desc.Equals("skin color", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAuxiliaryColorName(string name, string desc)
        {
            return ContainsAnyIgnoreCase(name, desc,
                "emission", "emissive", "glow", "spec", "specular", "shadow", "shade",
                "rim", "fresnel", "outline", "fog", "highlight", "subsurface", "sss",
                "ambient", "reflect", "refract", "bloom", "light", "occlusion",
                "underlay", "bevel", "selflit", "gloss", "metallic", "roughness",
                "eyeshadow", "blush", "cheek", "lip", "makeup", "tattoo", "decal",
                "secondary", "detail", "accent", "stripe", "overlay")
                || HasAnyTokenIgnoreCase(name, desc, "ao");
        }

        private static ShaderTextureSemanticRole InferTextureSemanticRole(
            string name,
            string desc,
            ShaderPropertyFlags flags,
            TextureDimension texDim)
        {
            if ((flags & ShaderPropertyFlags.NonModifiableTextureData) != 0)
            {
                return ShaderTextureSemanticRole.Auxiliary;
            }

            if (texDim is TextureDimension.Tex3D or TextureDimension.Cube or TextureDimension.Tex2DArray or TextureDimension.CubeArray)
            {
                return ShaderTextureSemanticRole.Auxiliary;
            }

            if ((flags & ShaderPropertyFlags.MainTexture) != 0)
            {
                return ShaderTextureSemanticRole.Albedo;
            }

            if ((flags & ShaderPropertyFlags.Normal) != 0)
            {
                return ShaderTextureSemanticRole.Normal;
            }

            // Secondary overlay layers (makeup/eyeshadow/cheek/lips, splat1..3, layer1..3) must be recognized
            // before generic substring checks like "shadow" (which would otherwise match "eyeshadow").
            if (IsMultiLayerOverlayName(name, desc))
            {
                return ShaderTextureSemanticRole.Unknown;
            }

            // Check auxiliary / non-albedo semantics FIRST so "Palette Map", "Normal Map", "Emission Mask", "AO", etc.
            // are never misclassified as Albedo. Use whole-token matching for short abbreviations (orm, arm, ao, lut, sdf, env, nrm)
            // so e.g. "BaseColorMap" does not match "orm" and "SpecularMap" does not match "arm".
            if (ContainsAnyIgnoreCase(name, desc,
                "palette", "sectionmap", "section map", "idmap", "id map", "regionmap", "region map",
                "ramp", "matcap", "noise", "distort", "flow", "dudv", "caustic", "dissolve",
                "gradient", "cube", "refl", "sky", "wind", "shadow", "lightmap",
                "outline", "curvature", "thickness", "cavity", "bentnormal", "anisotropy", "coat",
                "subsurface", "transmission", "iridescence", "pupil", "highlight", "uvscroll", "wet")
                || HasAnyTokenIgnoreCase(name, desc, "lut", "env", "sdf"))
            {
                return ShaderTextureSemanticRole.Auxiliary;
            }

            if (ContainsAnyIgnoreCase(name, desc, "normal", "bump", "nrmmap", "nrmtex")
                || HasAnyTokenIgnoreCase(name, desc, "nrm"))
            {
                return ShaderTextureSemanticRole.Normal;
            }

            if (ContainsAnyIgnoreCase(name, desc, "emission", "emissive", "glow"))
            {
                return ShaderTextureSemanticRole.Emission;
            }

            if (ContainsAnyIgnoreCase(name, desc, "occlusion", "aomap", "ambient occlusion")
                || HasAnyTokenIgnoreCase(name, desc, "ao"))
            {
                return ShaderTextureSemanticRole.Occlusion;
            }

            if (ContainsAnyIgnoreCase(name, desc, "metallic", "metalness", "_metal")
                || HasAnyTokenIgnoreCase(name, desc, "metal", "orm", "arm", "rmao", "mrao"))
            {
                return ShaderTextureSemanticRole.Metallic;
            }

            if (ContainsAnyIgnoreCase(name, desc, "specular", "_spec")
                || HasAnyTokenIgnoreCase(name, desc, "spec"))
            {
                return ShaderTextureSemanticRole.Specular;
            }

            if (ContainsAnyIgnoreCase(name, desc, "roughness", "smoothness", "gloss"))
            {
                return ShaderTextureSemanticRole.Roughness;
            }

            if (ContainsAnyIgnoreCase(name, desc, "mask", "detail", "height", "parallax", "displacement"))
            {
                return ShaderTextureSemanticRole.Mask;
            }

            if (ContainsAnyIgnoreCase(name, desc,
                "main tex", "maintex", "main_tex", "main texture", "maintexture",
                "albedo", "base color", "basecolor", "base_color", "base map", "basemap", "basetex", "base_tex",
                "diffuse", "color map", "colormap", "color tex", "colortex")
                || string.Equals(desc, "base", StringComparison.OrdinalIgnoreCase))
            {
                return ShaderTextureSemanticRole.Albedo;
            }

            if (ContainsAnyIgnoreCase(name, desc, "opacity", "alpha", "transparen"))
            {
                return ShaderTextureSemanticRole.Alpha;
            }

            return ShaderTextureSemanticRole.Unknown;
        }

        private static bool HasAnyTokenIgnoreCase(string a, string b, params string[] tokenNeedles)
        {
            return ContainsAnyToken(a, tokenNeedles) || ContainsAnyToken(b, tokenNeedles);
        }

        private static bool ContainsAnyToken(string text, string[] tokenNeedles)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            var tokens = SplitIdentifierTokens(text);
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                for (int j = 0; j < tokenNeedles.Length; j++)
                {
                    if (tok.Equals(tokenNeedles[j], StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsPaletteOrRegionMaskSlot(string slotName)
        {
            var desc = ByName.TryGetValue(slotName, out var d) ? d.Description : string.Empty;
            return ContainsAnyIgnoreCase(slotName, desc,
                "palette", "sectionmap", "section map", "colormask", "color mask",
                "tintmask", "tint mask", "regionmask", "region mask", "idmap", "id map",
                "channelmask", "channel mask");
        }

        private static bool IsMultiLayerOverlayName(string name, string desc)
        {
            return ContainsAnyIgnoreCase(name, desc,
                "eyeshadow", "cheek", "blush", "lips", "lipstick", "makeup", "tattoo", "freckle",
                "eyeliner", "mascara", "brow", "decal", "splat1", "splat2", "splat3",
                "layer1", "layer2", "layer3", "layer_1", "layer_2", "layer_3",
                "basecolormap1", "basecolormap2", "basecolormap3");
        }

        private static bool ContainsAnyIgnoreCase(string a, string b, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
            {
                var n = needles[i];
                if ((!string.IsNullOrEmpty(a) && a.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (!string.IsNullOrEmpty(b) && b.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
            }
            return false;
        }

        private static List<string> SplitIdentifierTokens(string text)
        {
            var tokens = new List<string>();
            int start = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (!char.IsLetterOrDigit(ch))
                {
                    if (start >= 0)
                    {
                        tokens.Add(text.Substring(start, i - start));
                        start = -1;
                    }
                    continue;
                }

                if (start < 0)
                {
                    start = i;
                }
                else if (char.IsUpper(ch)
                    && i > start
                    && (char.IsLower(text[i - 1])
                        || (char.IsUpper(text[i - 1]) && i + 1 < text.Length && char.IsLower(text[i + 1]))))
                {
                    tokens.Add(text.Substring(start, i - start));
                    start = i;
                }
            }

            if (start >= 0)
            {
                tokens.Add(text.Substring(start));
            }

            return tokens;
        }

        private static bool IsAllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (!char.IsDigit(s[i])) return false;
            }
            return true;
        }

        private static float Sanitize(float value, float fallback) =>
            float.IsFinite(value) ? value : fallback;
    }
}
