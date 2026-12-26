using SkiaSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetStudio
{
    public sealed partial class GltfExporter
    {
        // ------------------------------------------------------------------
        // Materials & Textures (PBR Metallic-Roughness + SkiaSharp Packing)
        // ------------------------------------------------------------------

        private void BuildSourceTextureMap(List<ImportedTexture>? textureList)
        {
            if (textureList == null)
            {
                return;
            }

            for (int i = 0; i < textureList.Count; i++)
            {
                var tex = textureList[i];
                if (tex == null || string.IsNullOrEmpty(tex.Name))
                {
                    continue;
                }

                if (!_sourceTextureMap.ContainsKey(tex.Name))
                {
                    _sourceTextureMap[tex.Name] = tex;
                }
                if (!_sourceTextureMapIgnoreCase.ContainsKey(tex.Name))
                {
                    _sourceTextureMapIgnoreCase[tex.Name] = tex;
                }
            }
        }

        private ImportedTexture? FindSourceTexture(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            if (_sourceTextureMap.TryGetValue(name, out var exact))
            {
                return exact;
            }
            if (_sourceTextureMapIgnoreCase.TryGetValue(name, out var ci))
            {
                return ci;
            }
            return null;
        }

        private void ExportMaterial(ImportedMaterial? mat)
        {
            if (mat == null)
            {
                return;
            }

            string matName = string.IsNullOrEmpty(mat.Name) ? $"Material_{_materials.Count}" : mat.Name;
            if (_materialIndexByName.ContainsKey(matName))
            {
                return;
            }

            ImportedMaterialTexture? diffuseTex = null;
            ImportedMaterialTexture? normalTex = null;
            ImportedMaterialTexture? specularTex = null;
            ImportedMaterialTexture? metallicTex = null;
            ImportedMaterialTexture? emissiveTex = null;
            ImportedMaterialTexture? occlusionTex = null;
            ImportedMaterialTexture? roughnessTex = null;
            ImportedMaterialTexture? hdrpMaskTex = null;

            var meta = mat.UnityShaderMetadata;
            var shaderName = meta?.ShaderName ?? string.Empty;
            bool isHdrp = ShaderConversionClassifier.IsHdrpShader(shaderName)
                || (meta?.FloatProperties?.ContainsKey("_SurfaceType") == true)
                || (meta?.Keywords?.Any(static k =>
                    string.Equals(k, "_LAYEREDLIT_4_LAYERS", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "_DISABLE_SSR_TRANSPARENT", StringComparison.OrdinalIgnoreCase)) == true);
            bool isUrp = ShaderConversionClassifier.IsUrpShader(shaderName);
            bool isUrpSpecularWorkflow = isUrp && TryGetMetadataFloat(meta, "_WorkflowMode", out var urpWorkflowMode) && urpWorkflowMode < 0.5f;
            bool isHdrpOrUrpUnlit = ShaderConversionClassifier.IsUrpUnlitShader(shaderName) || ShaderConversionClassifier.IsHdrpUnlitShader(shaderName);

            var consumedTextureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preservedChannels = new List<string>(12) { "baseColorFactor" };
            var matExtensions = new HashSet<string>(StringComparer.Ordinal);
            var approximations = new List<string>();
            var ignoredTextureSlots = new List<string>();
            var missingTextures = new List<string>();
            bool maskDowngradedToOpaque = false;
            bool specGlossConverted = false;
            bool hdrpMaskUnpacked = false;

            string? hdrpMaskTextureName = null;
            if (meta?.TextureProperties != null)
            {
                if (TryGetMetadataTexture(meta, out var maskName, "_MaskMap", "_MaskMap0"))
                {
                    hdrpMaskTextureName = maskName;
                }
            }

            if (mat.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    var t = mat.Textures[i];
                    if (t == null || string.IsNullOrEmpty(t.Name))
                    {
                        continue;
                    }

                    if ((isHdrp || !string.IsNullOrEmpty(hdrpMaskTextureName))
                        && !string.IsNullOrEmpty(hdrpMaskTextureName)
                        && string.Equals(t.Name, hdrpMaskTextureName, StringComparison.OrdinalIgnoreCase))
                    {
                        hdrpMaskTex ??= t;
                        continue;
                    }

                    switch (t.Dest)
                    {
                        case 0:
                            diffuseTex ??= t;
                            break;
                        case 1:
                            normalTex ??= t;
                            break;
                        case 2:
                            specularTex ??= t;
                            break;
                        case 3:
                            metallicTex ??= t;
                            break;
                        case 4:
                            emissiveTex ??= t;
                            break;
                        case 5:
                            occlusionTex ??= t;
                            break;
                        case 8:
                            roughnessTex ??= t;
                            break;
                        default:
                            ignoredTextureSlots.Add(t.Name);
                            break;
                    }
                }
            }

            // Fill HDRP/URP texture slots declared in UnityShaderMetadata when source textures are present.
            if (diffuseTex == null && TryResolveMetadataTexture(mat, meta, out var metaDiffuseTex, "_BaseColorMap", "_UnlitColorMap", "_BaseMap", "_BaseColorMap0"))
            {
                diffuseTex = metaDiffuseTex;
            }
            if (normalTex == null && TryResolveMetadataTexture(mat, meta, out var metaNormalTex, "_NormalMap", "_BumpMap", "_NormalMap0"))
            {
                normalTex = metaNormalTex;
            }
            if (emissiveTex == null && TryResolveMetadataTexture(mat, meta, out var metaEmissiveTex, "_EmissiveColorMap", "_EmissionMap"))
            {
                emissiveTex = metaEmissiveTex;
            }
            if (hdrpMaskTex == null && !string.IsNullOrEmpty(hdrpMaskTextureName) && FindSourceTexture(hdrpMaskTextureName) != null)
            {
                hdrpMaskTex = BuildMetadataTextureEntry(mat, meta, hdrpMaskTextureName, dest: 3, "_MaskMap", "_MaskMap0");
            }
            if (isUrpSpecularWorkflow && specularTex == null && TryResolveMetadataTexture(mat, meta, out var metaSpecTex, "_SpecGlossMap"))
            {
                specularTex = metaSpecTex;
            }

            float transparency = Clamp01(mat.Transparency);
            float baseAlpha = Clamp01(SanitizeFloat(mat.Diffuse.A, 1f) * (1f - transparency));
            var baseColorFactor = new[]
            {
                Clamp01(SanitizeFloat(mat.Diffuse.R, 0.8f)),
                Clamp01(SanitizeFloat(mat.Diffuse.G, 0.8f)),
                Clamp01(SanitizeFloat(mat.Diffuse.B, 0.8f)),
                baseAlpha
            };

            float scalarMetallic = mat.Metallic.HasValue
                ? Clamp01(mat.Metallic.Value)
                : (TryGetMetadataFloat(meta, "_Metallic", out var metaMetallic) ? Clamp01(metaMetallic) : 0f);
            float scalarRoughness = mat.Roughness.HasValue
                ? Clamp01(mat.Roughness.Value)
                : mat.Smoothness.HasValue
                    ? Clamp01(1f - mat.Smoothness.Value)
                    : (TryGetMetadataFloat(meta, "_Smoothness", out var metaSmoothness)
                        ? Clamp01(1f - Clamp01(metaSmoothness))
                        : ShininessToRoughness(mat.Shininess));

            bool doubleSided = mat.DoubleSided
                || (TryGetMetadataFloat(meta, "_DoubleSidedEnable", out var dsEnable) && dsEnable >= 0.5f)
                || (TryGetMetadataFloat(meta, "_Cull", out var cullVal) && cullVal <= 0.5f);

            var gltfMat = new GltfMaterial
            {
                Name = matName,
                BaseColorFactor = baseColorFactor,
                MetallicFactor = scalarMetallic,
                RoughnessFactor = scalarRoughness,
                DoubleSided = doubleSided
            };

            if (diffuseTex != null)
            {
                if (TryRegisterTexture(diffuseTex.Name, out int baseColorTexIdx, diffuseTex))
                {
                    gltfMat.BaseColorTexture = CreateTextureInfo(baseColorTexIdx, diffuseTex);
                    consumedTextureNames.Add(diffuseTex.Name);
                    preservedChannels.Add("baseColorTexture");
                    if (gltfMat.BaseColorTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                }
                else
                {
                    missingTextures.Add($"Diffuse:{diffuseTex.Name}");
                }
            }

            // HDRP _MaskMap (R=Metallic, G=AO, B=Detail, A=Smoothness) with optional remap ranges.
            if (hdrpMaskTex != null)
            {
                var srcMask = FindSourceTexture(hdrpMaskTex.Name);
                float mMin = TryGetMetadataFloat(meta, "_MetallicRemapMin", out var vMMin) ? Clamp01(vMMin) : 0f;
                float mMax = TryGetMetadataFloat(meta, "_MetallicRemapMax", out var vMMax) ? Clamp01(vMMax) : 1f;
                float aoMin = TryGetMetadataFloat(meta, "_AORemapMin", out var vAoMin) ? Clamp01(vAoMin) : 0f;
                float aoMax = TryGetMetadataFloat(meta, "_AORemapMax", out var vAoMax) ? Clamp01(vAoMax) : 1f;
                float sMin = TryGetMetadataFloat(meta, "_SmoothnessRemapMin", out var vSMin) ? Clamp01(vSMin) : 0f;
                float sMax = TryGetMetadataFloat(meta, "_SmoothnessRemapMax", out var vSMax) ? Clamp01(vSMax) : 1f;

                if (srcMask != null && TryPackHdrpMaskMapTextures(
                        matName,
                        srcMask,
                        mMin, mMax,
                        aoMin, aoMax,
                        sMin, sMax,
                        hdrpMaskTex,
                        out int hdrpMrTexIdx,
                        out int hdrpAoTexIdx))
                {
                    gltfMat.MetallicRoughnessTexture = CreateTextureInfo(hdrpMrTexIdx, hdrpMaskTex);
                    gltfMat.MetallicFactor = 1f;
                    gltfMat.RoughnessFactor = 1f;
                    consumedTextureNames.Add(hdrpMaskTex.Name);
                    preservedChannels.Add("metallicRoughnessTexture");
                    preservedChannels.Add("hdrpMaskMap");
                    if (gltfMat.MetallicRoughnessTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                    if (hdrpAoTexIdx >= 0 && occlusionTex == null)
                    {
                        gltfMat.OcclusionTexture = CreateTextureInfo(hdrpAoTexIdx, hdrpMaskTex);
                        preservedChannels.Add("occlusionTexture");
                    }
                    hdrpMaskUnpacked = true;
                }
                else
                {
                    missingTextures.Add($"MaskMap:{hdrpMaskTex.Name}");
                }
            }

            // Pack Metallic-Roughness texture into glTF G=Roughness, B=Metallic when source textures exist.
            // Unpopulated channels are written as 255 (1.0) so scalar MetallicFactor / RoughnessFactor
            // apply cleanly without double-multiplication or 8-bit quantization.
            if (!hdrpMaskUnpacked && (metallicTex != null || roughnessTex != null))
            {
                var srcMetal = metallicTex != null ? FindSourceTexture(metallicTex.Name) : null;
                var srcRough = roughnessTex != null ? FindSourceTexture(roughnessTex.Name) : null;
                if (TryPackMetallicRoughnessTexture(
                        matName,
                        srcMetal,
                        srcRough,
                        roughnessTex?.Name,
                        metallicTex ?? roughnessTex,
                        out int mrTexIdx,
                        out bool hasMetallicMap,
                        out bool hasRoughnessMap))
                {
                    var uvSource = metallicTex ?? roughnessTex!;
                    gltfMat.MetallicRoughnessTexture = CreateTextureInfo(mrTexIdx, uvSource);
                    gltfMat.MetallicFactor = hasMetallicMap ? 1f : scalarMetallic;
                    gltfMat.RoughnessFactor = hasRoughnessMap ? 1f : scalarRoughness;
                    if (metallicTex != null && srcMetal != null) consumedTextureNames.Add(metallicTex.Name);
                    if (roughnessTex != null && srcRough != null) consumedTextureNames.Add(roughnessTex.Name);
                    preservedChannels.Add("metallicRoughnessTexture");
                    if (gltfMat.MetallicRoughnessTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                }
                else
                {
                    if (metallicTex != null) missingTextures.Add($"Metallic:{metallicTex.Name}");
                    if (roughnessTex != null) missingTextures.Add($"Roughness:{roughnessTex.Name}");
                }
            }
            else if (!hdrpMaskUnpacked && specularTex != null)
            {
                var srcSpec = FindSourceTexture(specularTex.Name);
                if (srcSpec != null && TryPackSpecularGlossToRoughnessTexture(matName, srcSpec, specularTex, out int specMrTexIdx))
                {
                    gltfMat.MetallicRoughnessTexture = CreateTextureInfo(specMrTexIdx, specularTex);
                    gltfMat.MetallicFactor = 0f;
                    gltfMat.RoughnessFactor = 1f;
                    consumedTextureNames.Add(specularTex.Name);
                    preservedChannels.Add("metallicRoughnessTexture");
                    if (gltfMat.MetallicRoughnessTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                    specGlossConverted = true;
                }
                else if (srcSpec == null)
                {
                    missingTextures.Add($"Specular:{specularTex.Name}");
                }
                else
                {
                    specGlossConverted = true;
                }
            }

            if (normalTex != null)
            {
                if (TryRegisterTexture(normalTex.Name, out int normalTexIdx, normalTex))
                {
                    gltfMat.NormalTexture = CreateTextureInfo(normalTexIdx, normalTex);
                    consumedTextureNames.Add(normalTex.Name);
                    preservedChannels.Add("normalTexture");
                    if (gltfMat.NormalTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                    float? effectiveBumpScale = mat.BumpScale;
                    if (!effectiveBumpScale.HasValue && TryGetMetadataFloat(meta, "_NormalScale", out var metaNormalScale))
                    {
                        effectiveBumpScale = metaNormalScale;
                    }
                    else if (!effectiveBumpScale.HasValue && TryGetMetadataFloat(meta, "_BumpScale", out var metaBumpScale))
                    {
                        effectiveBumpScale = metaBumpScale;
                    }
                    if (effectiveBumpScale.HasValue && float.IsFinite(effectiveBumpScale.Value) && MathF.Abs(effectiveBumpScale.Value - 1f) > 1e-4f)
                    {
                        gltfMat.NormalScale = Math.Max(0f, effectiveBumpScale.Value);
                    }
                }
                else
                {
                    missingTextures.Add($"Normal:{normalTex.Name}");
                }
            }

            if (occlusionTex != null)
            {
                if (TryRegisterOcclusionTexture(matName, occlusionTex.Name, occlusionTex, out int occTexIdx))
                {
                    gltfMat.OcclusionTexture = CreateTextureInfo(occTexIdx, occlusionTex);
                    consumedTextureNames.Add(occlusionTex.Name);
                    preservedChannels.Add("occlusionTexture");
                    if (gltfMat.OcclusionTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                    if (mat.OcclusionStrength.HasValue && float.IsFinite(mat.OcclusionStrength.Value))
                    {
                        float strength = Clamp01(mat.OcclusionStrength.Value);
                        if (MathF.Abs(strength - 1f) > 1e-4f)
                        {
                            gltfMat.OcclusionStrength = strength;
                        }
                    }
                }
                else
                {
                    missingTextures.Add($"Occlusion:{occlusionTex.Name}");
                }
            }

            var emissive = new[]
            {
                Clamp01(SanitizeFloat(mat.Emissive.R, 0f)),
                Clamp01(SanitizeFloat(mat.Emissive.G, 0f)),
                Clamp01(SanitizeFloat(mat.Emissive.B, 0f))
            };
            bool hasEmissiveColor = emissive[0] > 1e-4f || emissive[1] > 1e-4f || emissive[2] > 1e-4f;
            if (!hasEmissiveColor)
            {
                bool hasExplicitHdrpEmissive = TryGetMetadataColor(meta, out var metaEmissive, "_EmissiveColor");
                bool hasFallbackMetaEmissive = hasExplicitHdrpEmissive
                    || TryGetMetadataColor(meta, out metaEmissive, "_EmissiveColorLDR", "_EmissionColor");
                if (hasFallbackMetaEmissive && metaEmissive != null)
                {
                    bool useEmissiveIntensity = !TryGetMetadataFloat(meta, "_UseEmissiveIntensity", out var useEmIntFlag) || useEmIntFlag >= 0.5f;
                    float emScale = useEmissiveIntensity && TryGetMetadataFloat(meta, "_EmissiveIntensity", out var hdrpEmInt)
                        ? Math.Clamp(hdrpEmInt, 0f, 10f)
                        : 1f;
                    emissive = new[]
                    {
                        Clamp01(metaEmissive[0] * emScale),
                        Clamp01(metaEmissive[1] * emScale),
                        Clamp01(metaEmissive[2] * emScale)
                    };
                    hasEmissiveColor = emissive[0] > 1e-4f || emissive[1] > 1e-4f || emissive[2] > 1e-4f;
                }
            }
            if (emissiveTex != null)
            {
                if (TryRegisterTexture(emissiveTex.Name, out int emTexIdx, emissiveTex))
                {
                    gltfMat.EmissiveTexture = CreateTextureInfo(emTexIdx, emissiveTex);
                    gltfMat.EmissiveFactor = hasEmissiveColor ? emissive : new[] { 1f, 1f, 1f };
                    consumedTextureNames.Add(emissiveTex.Name);
                    preservedChannels.Add("emissiveTexture");
                    if (gltfMat.EmissiveTexture.Offset != null) matExtensions.Add("KHR_texture_transform");
                }
                else
                {
                    missingTextures.Add($"Emissive:{emissiveTex.Name}");
                    if (hasEmissiveColor)
                    {
                        gltfMat.EmissiveFactor = emissive;
                        preservedChannels.Add("emissiveFactor");
                    }
                }
            }
            else if (hasEmissiveColor)
            {
                gltfMat.EmissiveFactor = emissive;
                preservedChannels.Add("emissiveFactor");
            }

            // Alpha mode (supports Built-in _Mode, URP _Surface/_AlphaClip, and HDRP _SurfaceType/_AlphaCutoffEnable)
            float? effectiveSurfaceMode = mat.SurfaceMode;
            float? effectiveAlphaCutoff = mat.AlphaCutoff;
            if (!effectiveSurfaceMode.HasValue)
            {
                if ((TryGetMetadataFloat(meta, "_SurfaceType", out var hdrpSurf) && hdrpSurf >= 0.5f)
                    || (TryGetMetadataFloat(meta, "_Surface", out var urpSurf) && urpSurf >= 0.5f))
                {
                    effectiveSurfaceMode = 3f;
                }
                else if ((TryGetMetadataFloat(meta, "_AlphaCutoffEnable", out var hdrpClip) && hdrpClip >= 0.5f)
                    || (TryGetMetadataFloat(meta, "_AlphaClip", out var urpClip) && urpClip >= 0.5f))
                {
                    effectiveSurfaceMode = 1f;
                }
            }
            if (!effectiveAlphaCutoff.HasValue)
            {
                if (TryGetMetadataFloat(meta, "_AlphaCutoff", out var hdrpCut))
                {
                    effectiveAlphaCutoff = hdrpCut;
                }
                else if (TryGetMetadataFloat(meta, "_Cutoff", out var urpCut))
                {
                    effectiveAlphaCutoff = urpCut;
                }
            }

            if (effectiveSurfaceMode.HasValue)
            {
                int modeInt = (int)MathF.Round(effectiveSurfaceMode.Value);
                if (modeInt == 1)
                {
                    if (gltfMat.BaseColorTexture != null)
                    {
                        gltfMat.AlphaMode = "MASK";
                        gltfMat.AlphaCutoff = effectiveAlphaCutoff.HasValue ? Clamp01(effectiveAlphaCutoff.Value) : 0.5f;
                    }
                    else
                    {
                        // Downgrade MASK without a baseColorTexture to OPAQUE so untextured materials never clip geometry to invisible.
                        gltfMat.AlphaMode = "OPAQUE";
                        gltfMat.AlphaCutoff = null;
                        maskDowngradedToOpaque = true;
                    }
                }
                else if (modeInt >= 2)
                {
                    gltfMat.AlphaMode = "BLEND";
                }
            }
            else if (transparency > 1e-3f || baseAlpha < 0.999f)
            {
                gltfMat.AlphaMode = "BLEND";
            }

            if (mat.IsUnlit || isHdrpOrUrpUnlit)
            {
                gltfMat.IsUnlit = true;
                _extensionsUsed.Add("KHR_materials_unlit");
                matExtensions.Add("KHR_materials_unlit");
            }
            else
            {
                if (mat.TransmissionFactor.HasValue && float.IsFinite(mat.TransmissionFactor.Value))
                {
                    float tf = Clamp01(mat.TransmissionFactor.Value);
                    if (tf > 1e-4f)
                    {
                        gltfMat.TransmissionFactor = tf;
                        _extensionsUsed.Add("KHR_materials_transmission");
                        matExtensions.Add("KHR_materials_transmission");
                    }
                }

                if (mat.Ior.HasValue && float.IsFinite(mat.Ior.Value))
                {
                    float ior = Math.Clamp(mat.Ior.Value, 1.0f, 3.0f);
                    if (gltfMat.TransmissionFactor.HasValue || MathF.Abs(ior - 1.5f) > 1e-4f)
                    {
                        gltfMat.Ior = ior;
                        _extensionsUsed.Add("KHR_materials_ior");
                        matExtensions.Add("KHR_materials_ior");
                    }
                }
            }

            if (TryGetMetadataFloat(meta, "_ClearCoatMask", out var ccMask) && ccMask > 0.01f
                || TryGetMetadataFloat(meta, "_CoatMask", out var coatMask) && coatMask > 0.01f)
            {
                approximations.Add("ClearCoat mask (_ClearCoatMask/_CoatMask) approximated in preview and omitted from base glTF metallic-roughness PBR.");
            }
            if (isUrpSpecularWorkflow && !specGlossConverted)
            {
                approximations.Add("URP Specular workflow (_WorkflowMode=0) approximated with glTF metallic-roughness PBR.");
            }

            gltfMat.UnityShaderMetadata = mat.UnityShaderMetadata;

            var effectiveAlphaMode = gltfMat.AlphaMode ?? "OPAQUE";
            preservedChannels.Add($"alphaMode:{effectiveAlphaMode}");
            if (gltfMat.DoubleSided) preservedChannels.Add("doubleSided");
            if (matExtensions.Contains("KHR_texture_transform")) preservedChannels.Add("uvTransform");

            _materialDiagnostics.Add(BuildMaterialConversionDiagnostic(
                matName,
                mat,
                gltfMat,
                effectiveAlphaMode,
                consumedTextureNames,
                preservedChannels,
                matExtensions,
                approximations,
                ignoredTextureSlots,
                missingTextures,
                specGlossConverted,
                maskDowngradedToOpaque,
                hdrpMaskUnpacked));

            int matIdx = _materials.Count;
            _materials.Add(gltfMat);
            _materialIndexByName[matName] = matIdx;
        }

        private static MaterialConversionDiagnostic BuildMaterialConversionDiagnostic(
            string matName,
            ImportedMaterial mat,
            GltfMaterial gltfMat,
            string effectiveAlphaMode,
            HashSet<string> consumedTextureNames,
            List<string> preservedChannels,
            HashSet<string> matExtensions,
            List<string> approximations,
            List<string> ignoredTextureSlots,
            List<string> missingTextures,
            bool specGlossConverted,
            bool maskDowngradedToOpaque,
            bool hdrpMaskUnpacked)
        {
            var shaderName = mat.UnityShaderMetadata?.ShaderName ?? string.Empty;
            var classification = mat.UnityShaderMetadata?.Classification ?? string.Empty;
            var (_, subFamilyLabel) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName);

            if (mat.UnityShaderMetadata?.TextureProperties != null)
            {
                foreach (var kv in mat.UnityShaderMetadata.TextureProperties)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value) && !consumedTextureNames.Contains(kv.Value))
                    {
                        if (!ignoredTextureSlots.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                        {
                            ignoredTextureSlots.Add(kv.Key);
                        }
                    }
                }
            }

            if (specGlossConverted)
            {
                approximations.Add("Specular-glossiness map approximated as metallic-roughness (metallic=0, roughness=1-gloss).");
            }
            if (maskDowngradedToOpaque)
            {
                approximations.Add("AlphaMode MASK downgraded to OPAQUE because no baseColorTexture was resolved.");
            }
            if (hdrpMaskUnpacked)
            {
                approximations.Add("HDRP _MaskMap unpacked into glTF metallic-roughness (R->B metallic, 1-A->G roughness) and occlusion (G->AO).");
            }

            bool isInvisible = string.Equals(classification, "Invisible", StringComparison.OrdinalIgnoreCase);
            if (isInvisible)
            {
                approximations.Add("Shader writes no color; exported as basic fallback material.");
            }
            else if (string.Equals(classification, "Water", StringComparison.OrdinalIgnoreCase)
                || string.Equals(classification, "Refractive", StringComparison.OrdinalIgnoreCase))
            {
                approximations.Add("Water/refractive shader approximated via KHR_materials_transmission and KHR_materials_ior.");
            }
            else if (string.Equals(classification, "Additive", StringComparison.OrdinalIgnoreCase)
                || string.Equals(classification, "Effect", StringComparison.OrdinalIgnoreCase))
            {
                approximations.Add("Additive/effect shader approximated via glTF BLEND alpha mode.");
            }
            else if (ShaderConversionClassifier.IsUrpShader(shaderName))
            {
                approximations.Add($"{subFamilyLabel} shader '{shaderName}' approximated with glTF 2.0 metallic-roughness PBR.");
            }
            else if (ShaderConversionClassifier.IsHdrpShader(shaderName))
            {
                approximations.Add($"{subFamilyLabel} shader '{shaderName}' approximated with glTF 2.0 metallic-roughness PBR.");
            }
            else if (ShaderConversionClassifier.IsShaderGraphShader(shaderName))
            {
                approximations.Add($"Shader Graph '{shaderName}' approximated with glTF 2.0 metallic-roughness PBR.");
            }
            else if (ShaderConversionClassifier.IsStandardSpecularShader(shaderName))
            {
                approximations.Add("Built-in Standard (Specular setup) approximated with glTF 2.0 metallic-roughness PBR.");
            }
            else if (!string.IsNullOrWhiteSpace(shaderName)
                && !ShaderConversionClassifier.IsStandardBuiltInPbrShader(shaderName)
                && !ShaderConversionClassifier.IsBuiltInUnlitShader(shaderName))
            {
                approximations.Add($"Custom shader '{shaderName}' approximated with glTF 2.0 PBR (custom shader programs are not converted).");
            }

            if (!gltfMat.IsUnlit
                && !mat.Roughness.HasValue
                && !mat.Smoothness.HasValue
                && gltfMat.MetallicRoughnessTexture == null
                && (mat.UnityShaderMetadata?.FloatProperties.ContainsKey("_Shininess") == true
                    || MathF.Abs(mat.Shininess - 20f) > 1e-3f))
            {
                approximations.Add("Legacy Shininess scalar converted to roughness approximation.");
            }

            bool hasAnyResolvedTexture = gltfMat.BaseColorTexture != null
                || gltfMat.MetallicRoughnessTexture != null
                || gltfMat.NormalTexture != null
                || gltfMat.OcclusionTexture != null
                || gltfMat.EmissiveTexture != null;

            MaterialConversionMode mode;
            if (isInvisible || (missingTextures.Count > 0 && !hasAnyResolvedTexture))
            {
                mode = MaterialConversionMode.BasicFallback;
            }
            else if (gltfMat.IsUnlit && approximations.Count == 0 && ignoredTextureSlots.Count == 0 && missingTextures.Count == 0)
            {
                mode = MaterialConversionMode.Unlit;
            }
            else if (approximations.Count > 0 || ignoredTextureSlots.Count > 0 || missingTextures.Count > 0)
            {
                mode = MaterialConversionMode.PbrApproximation;
            }
            else
            {
                mode = MaterialConversionMode.StandardPbr;
            }

            return new MaterialConversionDiagnostic
            {
                MaterialName = matName,
                ShaderName = shaderName,
                ShaderClassification = classification,
                Mode = mode,
                AlphaMode = effectiveAlphaMode,
                PreservedChannels = preservedChannels,
                ExtensionsUsed = matExtensions.OrderBy(static e => e, StringComparer.Ordinal).ToList(),
                Approximations = approximations,
                IgnoredTextureSlots = ignoredTextureSlots,
                MissingTextures = missingTextures
            };
        }

        private bool TryResolveMetadataTexture(
            ImportedMaterial mat,
            ImportedUnityShaderMetadata? meta,
            out ImportedMaterialTexture? resolved,
            params string[] slotNames)
        {
            resolved = null;
            if (TryGetMetadataTexture(meta, out var texName, out var matchedSlot, slotNames)
                && !string.IsNullOrEmpty(texName)
                && FindSourceTexture(texName) != null)
            {
                resolved = BuildMetadataTextureEntry(mat, meta, texName, dest: 0, matchedSlot ?? string.Empty);
                return true;
            }
            return false;
        }

        private static ImportedMaterialTexture BuildMetadataTextureEntry(
            ImportedMaterial mat,
            ImportedUnityShaderMetadata? meta,
            string texName,
            int dest,
            params string[] slotNames)
        {
            ImportedMaterialTexture? existing = null;
            ImportedMaterialTexture? nameFallback = null;
            if (mat.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    var candidate = mat.Textures[i];
                    if (candidate != null && string.Equals(candidate.Name, texName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (candidate.Dest == dest)
                        {
                            existing = candidate;
                            break;
                        }
                        nameFallback ??= candidate;
                    }
                }
            }
            existing ??= nameFallback;

            Vector2 scale = existing != null ? existing.Scale : new Vector2(1f, 1f);
            Vector2 offset = existing != null ? existing.Offset : Vector2.Zero;
            int uvChannel = existing?.UvChannel ?? 0;

            if (meta?.TextureTransforms != null)
            {
                foreach (var slot in slotNames)
                {
                    if (string.IsNullOrEmpty(slot)) continue;
                    float[]? transform = null;
                    if (!meta.TextureTransforms.TryGetValue(slot, out transform))
                    {
                        foreach (var kv in meta.TextureTransforms)
                        {
                            if (string.Equals(kv.Key, slot, StringComparison.OrdinalIgnoreCase))
                            {
                                transform = kv.Value;
                                break;
                            }
                        }
                    }

                    if (transform is { Length: >= 4 })
                    {
                        scale = new Vector2(SanitizeFloat(transform[0], 1f), SanitizeFloat(transform[1], 1f));
                        offset = new Vector2(SanitizeFloat(transform[2], 0f), SanitizeFloat(transform[3], 0f));
                        if (transform.Length >= 5 && float.IsFinite(transform[4]))
                        {
                            uvChannel = Math.Max(0, (int)MathF.Round(transform[4]));
                        }
                        break;
                    }
                }
            }

            return new ImportedMaterialTexture
            {
                Name = texName,
                Dest = dest,
                Scale = scale,
                Offset = offset,
                UvChannel = uvChannel,
                WrapU = existing?.WrapU,
                WrapV = existing?.WrapV,
                FilterMode = existing?.FilterMode,
                AnisoLevel = existing?.AnisoLevel,
                MipBias = existing?.MipBias
            };
        }

        private static bool TryGetMetadataTexture(
            ImportedUnityShaderMetadata? meta,
            out string? textureName,
            params string[] slotNames)
            => TryGetMetadataTexture(meta, out textureName, out _, slotNames);

        private static bool TryGetMetadataTexture(
            ImportedUnityShaderMetadata? meta,
            out string? textureName,
            out string? matchedSlot,
            params string[] slotNames)
        {
            textureName = null;
            matchedSlot = null;
            if (meta?.TextureProperties == null || meta.TextureProperties.Count == 0)
            {
                return false;
            }

            foreach (var slot in slotNames)
            {
                if (meta.TextureProperties.TryGetValue(slot, out var exact) && !string.IsNullOrWhiteSpace(exact))
                {
                    textureName = exact;
                    matchedSlot = slot;
                    return true;
                }
                foreach (var kv in meta.TextureProperties)
                {
                    if (string.Equals(kv.Key, slot, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        textureName = kv.Value;
                        matchedSlot = kv.Key;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryGetMetadataFloat(ImportedUnityShaderMetadata? meta, string name, out float value)
        {
            value = 0f;
            if (meta?.FloatProperties == null || meta.FloatProperties.Count == 0)
            {
                return false;
            }
            if (meta.FloatProperties.TryGetValue(name, out value) && float.IsFinite(value))
            {
                return true;
            }
            foreach (var kv in meta.FloatProperties)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && float.IsFinite(kv.Value))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        private static bool TryGetMetadataColor(
            ImportedUnityShaderMetadata? meta,
            out float[] color,
            params string[] names)
        {
            color = Array.Empty<float>();
            if (meta?.ColorProperties == null || meta.ColorProperties.Count == 0)
            {
                return false;
            }
            foreach (var name in names)
            {
                if (meta.ColorProperties.TryGetValue(name, out var exact) && exact != null && exact.Length >= 3)
                {
                    color = exact;
                    return true;
                }
                foreach (var kv in meta.ColorProperties)
                {
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && kv.Value != null && kv.Value.Length >= 3)
                    {
                        color = kv.Value;
                        return true;
                    }
                }
            }
            return false;
        }

        private bool TryPackHdrpMaskMapTextures(
            string matName,
            ImportedTexture maskSource,
            float metallicRemapMin,
            float metallicRemapMax,
            float aoRemapMin,
            float aoRemapMax,
            float smoothnessRemapMin,
            float smoothnessRemapMax,
            ImportedMaterialTexture? samplerSource,
            out int metallicRoughnessTexIdx,
            out int occlusionTexIdx)
        {
            metallicRoughnessTexIdx = -1;
            occlusionTexIdx = -1;
            if (!maskSource.HasData)
            {
                return false;
            }

            int samplerIdx = GetOrCreateSampler(samplerSource);
            string mrKey = string.Create(
                CultureInfo.InvariantCulture,
                $"hdrpmr:{maskSource.Name}:{metallicRemapMin:0.###},{metallicRemapMax:0.###},{smoothnessRemapMin:0.###},{smoothnessRemapMax:0.###}");
            string aoKey = string.Create(
                CultureInfo.InvariantCulture,
                $"hdrpao:{maskSource.Name}:{aoRemapMin:0.###},{aoRemapMax:0.###}");

            if (_imageIndexByKey.TryGetValue(mrKey, out int cachedMrImg))
            {
                metallicRoughnessTexIdx = GetOrCreateTextureForImage(mrKey, cachedMrImg, $"{matName}_hdrpMetallicRoughness", samplerIdx);
                if (_imageIndexByKey.TryGetValue(aoKey, out int cachedAoImg) && cachedAoImg >= 0)
                {
                    occlusionTexIdx = GetOrCreateTextureForImage(aoKey, cachedAoImg, $"{matName}_hdrpOcclusion", samplerIdx);
                }
                else
                {
                    occlusionTexIdx = -1;
                }
                return true;
            }

            var maskBytes = maskSource.ReadBytesTransient();
            if (maskBytes == null || maskBytes.Length == 0)
            {
                return false;
            }

            using var bmp = DecodeAnyToBgra(maskBytes);
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
            {
                return false;
            }

            int width = bmp.Width;
            int height = bmp.Height;
            int pixelCount = checked(width * height);
            int byteCount = checked(pixelCount * 4);
            var srcBgra = BigArrayPool<byte>.Shared.Rent(byteCount);
            var mrBgra = BigArrayPool<byte>.Shared.Rent(byteCount);
            var aoBgra = BigArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                bmp.CopyBgraPixelsTo(srcBgra);

                bool hasNonTrivialAo = false;

                for (int p = 0; p < pixelCount; p++)
                {
                    int off = p * 4;
                    // BGRA layout: [0]=B (Detail), [1]=G (AO), [2]=R (Metallic), [3]=A (Smoothness)
                    float mNorm = srcBgra[off + 2] / 255f;
                    float aoNorm = srcBgra[off + 1] / 255f;
                    float smNorm = srcBgra[off + 3] / 255f;

                    float metallic = Clamp01(metallicRemapMin + (metallicRemapMax - metallicRemapMin) * mNorm);
                    float ao = Clamp01(aoRemapMin + (aoRemapMax - aoRemapMin) * aoNorm);
                    float smoothness = Clamp01(smoothnessRemapMin + (smoothnessRemapMax - smoothnessRemapMin) * smNorm);
                    float roughness = Clamp01(1f - smoothness);

                    byte mByte = (byte)Math.Clamp((int)MathF.Round(metallic * 255f), 0, 255);
                    byte rByte = (byte)Math.Clamp((int)MathF.Round(roughness * 255f), 0, 255);
                    byte aoByte = (byte)Math.Clamp((int)MathF.Round(ao * 255f), 0, 255);
                    if (aoByte < 250)
                    {
                        hasNonTrivialAo = true;
                    }

                    // glTF metallicRoughnessTexture: G=Roughness, B=Metallic
                    mrBgra[off + 0] = mByte;
                    mrBgra[off + 1] = rByte;
                    mrBgra[off + 2] = 255;
                    mrBgra[off + 3] = 255;

                    aoBgra[off + 0] = aoByte;
                    aoBgra[off + 1] = aoByte;
                    aoBgra[off + 2] = aoByte;
                    aoBgra[off + 3] = 255;
                }

                using var mrBitmap = ImageExtensions.CreateBgraUnpremulBitmap(mrBgra.AsSpan(0, byteCount), width, height, flipVertical: false);
                using var mrStream = mrBitmap.ConvertToStream(ImageFormat.Png);
                metallicRoughnessTexIdx = RegisterEncodedTextureFromStream(mrKey, $"{matName}_hdrpMetallicRoughness", mrStream, "image/png", ".png", samplerIdx);

                if (hasNonTrivialAo)
                {
                    using var aoBitmap = ImageExtensions.CreateBgraUnpremulBitmap(aoBgra.AsSpan(0, byteCount), width, height, flipVertical: false);
                    using var aoStream = aoBitmap.ConvertToStream(ImageFormat.Png);
                    occlusionTexIdx = RegisterEncodedTextureFromStream(aoKey, $"{matName}_hdrpOcclusion", aoStream, "image/png", ".png", samplerIdx);
                }
                else
                {
                    _imageIndexByKey[aoKey] = -1;
                }
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(aoBgra);
                BigArrayPool<byte>.Shared.Return(mrBgra);
                BigArrayPool<byte>.Shared.Return(srcBgra);
            }

            return true;
        }

        private GltfTextureInfo CreateTextureInfo(int textureIndex, ImportedMaterialTexture matTex)
        {
            var info = new GltfTextureInfo
            {
                Index = textureIndex,
                TexCoord = Math.Max(0, matTex.UvChannel)
            };

            float sx = SanitizeFloat(matTex.Scale.X, 1f);
            float sy = SanitizeFloat(matTex.Scale.Y, 1f);
            float ox = SanitizeFloat(matTex.Offset.X, 0f);
            float oy = SanitizeFloat(matTex.Offset.Y, 0f);

            // Unity default scale is (1,1); if uninitialized (0,0), treat as (1,1).
            if (MathF.Abs(sx) < 1e-6f && MathF.Abs(sy) < 1e-6f)
            {
                sx = 1f;
                sy = 1f;
            }

            bool hasTransform =
                MathF.Abs(sx - 1f) > 1e-4f ||
                MathF.Abs(sy - 1f) > 1e-4f ||
                MathF.Abs(ox) > 1e-4f ||
                MathF.Abs(oy) > 1e-4f;

            if (hasTransform)
            {
                // Convert Unity bottom-left UV transform to glTF top-left:
                // v_g' = v_g * sy + (1 - oy - sy)
                info.Offset = new[] { SanitizeFloat(ox), SanitizeFloat(1f - oy - sy) };
                info.Scale = new[] { SanitizeFloat(sx), SanitizeFloat(sy) };
                _extensionsUsed.Add("KHR_texture_transform");
            }

            return info;
        }

        private int GetOrCreateSampler(ImportedMaterialTexture? matTex)
        {
            static int MapWrap(int? unityWrap) => unityWrap switch
            {
                1 => WrapClampToEdge,
                2 or 3 => WrapMirroredRepeat,
                _ => WrapRepeat
            };

            int magFilter = MagFilterLinear;
            int minFilter = MinFilterLinearMipmapLinear;
            if (matTex?.FilterMode is int filterMode)
            {
                switch (filterMode)
                {
                    case 0:
                        magFilter = MagFilterNearest;
                        minFilter = MinFilterNearestMipmapNearest;
                        break;
                    case 1:
                        magFilter = MagFilterLinear;
                        minFilter = MinFilterLinearMipmapNearest;
                        break;
                    default:
                        magFilter = MagFilterLinear;
                        minFilter = MinFilterLinearMipmapLinear;
                        break;
                }
            }

            int wrapS = MapWrap(matTex?.WrapU);
            int wrapT = MapWrap(matTex?.WrapV);
            var key = (magFilter, minFilter, wrapS, wrapT);
            if (_samplerIndexByKey.TryGetValue(key, out int existing))
            {
                return existing;
            }

            int idx = _samplers.Count;
            _samplers.Add(new GltfSampler
            {
                MagFilter = magFilter,
                MinFilter = minFilter,
                WrapS = wrapS,
                WrapT = wrapT
            });
            _samplerIndexByKey[key] = idx;
            return idx;
        }

        private int GetOrCreateTextureForImage(string imageKey, int imageIndex, string cleanName, int samplerIndex)
        {
            string texKey = $"{imageKey}|smp:{samplerIndex}";
            if (_textureIndexByKey.TryGetValue(texKey, out int existingTexIdx))
            {
                return existingTexIdx;
            }

            int texIdx = _textures.Count;
            _textures.Add(new GltfTexture
            {
                Name = cleanName,
                Sampler = samplerIndex,
                Source = imageIndex
            });
            _textureIndexByKey[texKey] = texIdx;
            return texIdx;
        }

        private bool TryRegisterTexture(string textureName, out int textureIndex, ImportedMaterialTexture? samplerSource = null)
        {
            textureIndex = -1;
            var source = FindSourceTexture(textureName);
            if (source == null || !source.HasData)
            {
                return false;
            }

            int samplerIdx = GetOrCreateSampler(samplerSource);
            string cacheKey = $"src:{source.Name}";
            if (_imageIndexByKey.TryGetValue(cacheKey, out int existingImgIdx) && existingImgIdx >= 0)
            {
                string cleanName = Path.GetFileNameWithoutExtension(source.Name);
                if (string.IsNullOrWhiteSpace(cleanName)) cleanName = $"texture_{existingImgIdx}";
                textureIndex = GetOrCreateTextureForImage(cacheKey, existingImgIdx, cleanName, samplerIdx);
                return true;
            }

            // Stream PNG/JPEG directly from source (including disk-backed ImportedTexture) into the BIN FileStream
            // with ZERO LOH byte[] materialization.
            Span<byte> header = stackalloc byte[8];
            int headerLen = source.ReadHeader(header);
            var headerSlice = header.Slice(0, headerLen);
            if (IsPng(headerSlice))
            {
                textureIndex = RegisterStreamingSourceTexture(cacheKey, source, "image/png", ".png", samplerIdx);
                return true;
            }
            if (IsJpeg(headerSlice))
            {
                textureIndex = RegisterStreamingSourceTexture(cacheKey, source, "image/jpeg", ".jpg", samplerIdx);
                return true;
            }

            var rawBytes = source.ReadBytesTransient();
            if (rawBytes == null || rawBytes.Length == 0)
            {
                return false;
            }

            using var bitmap = DecodeAnyToBgra(rawBytes);
            if (bitmap == null)
            {
                Logger.Warning($"Skipping glTF texture '{source.Name}': unable to decode or transcode image to PNG/JPEG.");
                return false;
            }

            using var ms = bitmap.ConvertToStream(ImageFormat.Png);
            if (ms.Length == 0)
            {
                Logger.Warning($"Skipping glTF texture '{source.Name}': unable to decode or transcode image to PNG/JPEG.");
                return false;
            }

            textureIndex = RegisterEncodedTextureFromStream(cacheKey, source.Name, ms, "image/png", ".png", samplerIdx);
            return true;
        }

        private int RegisterStreamingSourceTexture(string cacheKey, ImportedTexture source, string mimeType, string extension, int samplerIdx)
        {
            string cleanName = Path.GetFileNameWithoutExtension(source.Name);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                cleanName = $"texture_{_images.Count}";
            }

            if (!_imageIndexByKey.TryGetValue(cacheKey, out int imageIdx) || imageIdx < 0)
            {
                imageIdx = _images.Count;
                if (_binary)
                {
                    int bvIdx = _buffer.AddBufferViewFromTexture(source, target: null);
                    _images.Add(new GltfImage
                    {
                        Name = cleanName,
                        MimeType = mimeType,
                        BufferView = bvIdx
                    });
                }
                else
                {
                    string fileName = AllocateUniqueExternalTextureFileName(cleanName, extension);
                    string fullPath = string.IsNullOrEmpty(_exportDirectory)
                        ? fileName
                        : Path.Combine(_exportDirectory, fileName);
                    string targetPath = StageOutputPath?.Invoke(fullPath) ?? fullPath;
                    using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 262144))
                    {
                        source.CopyDataTo(fs);
                    }

                    _images.Add(new GltfImage
                    {
                        Name = cleanName,
                        MimeType = mimeType,
                        Uri = Uri.EscapeDataString(fileName)
                    });
                }

                _imageIndexByKey[cacheKey] = imageIdx;
            }

            return GetOrCreateTextureForImage(cacheKey, imageIdx, cleanName, samplerIdx);
        }

        private int RegisterEncodedTextureFromStream(string cacheKey, string displayName, MemoryStream encodedStream, string mimeType, string extension, int samplerIdx)
        {
            string cleanName = Path.GetFileNameWithoutExtension(displayName);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                cleanName = $"texture_{_images.Count}";
            }

            if (!_imageIndexByKey.TryGetValue(cacheKey, out int imageIdx) || imageIdx < 0)
            {
                imageIdx = _images.Count;
                if (_binary)
                {
                    int bvIdx = _buffer.AddBufferViewFromMemoryStream(encodedStream, target: null);
                    _images.Add(new GltfImage
                    {
                        Name = cleanName,
                        MimeType = mimeType,
                        BufferView = bvIdx
                    });
                }
                else
                {
                    string fileName = AllocateUniqueExternalTextureFileName(cleanName, extension);
                    string fullPath = string.IsNullOrEmpty(_exportDirectory)
                        ? fileName
                        : Path.Combine(_exportDirectory, fileName);
                    string targetPath = StageOutputPath?.Invoke(fullPath) ?? fullPath;
                    using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 262144))
                    {
                        if (encodedStream.TryGetBuffer(out ArraySegment<byte> seg))
                        {
                            fs.Write(seg.AsSpan());
                        }
                        else
                        {
                            encodedStream.Position = 0;
                            encodedStream.CopyTo(fs);
                        }
                    }

                    _images.Add(new GltfImage
                    {
                        Name = cleanName,
                        MimeType = mimeType,
                        Uri = Uri.EscapeDataString(fileName)
                    });
                }

                _imageIndexByKey[cacheKey] = imageIdx;
            }

            return GetOrCreateTextureForImage(cacheKey, imageIdx, cleanName, samplerIdx);
        }

        private string AllocateUniqueExternalTextureFileName(string cleanName, string extension)
        {
            string safeBase = SanitizeFileName(cleanName);
            if (string.IsNullOrWhiteSpace(safeBase))
            {
                safeBase = $"texture_{_images.Count}";
            }

            string candidate = safeBase + extension;
            if (_usedExternalTextureFiles.Add(candidate))
            {
                return candidate;
            }

            for (int i = 1; ; i++)
            {
                candidate = $"{safeBase}_{i}{extension}";
                if (_usedExternalTextureFiles.Add(candidate))
                {
                    return candidate;
                }
            }
        }

        private bool TryPackMetallicRoughnessTexture(
            string matName,
            ImportedTexture? metallicSource,
            ImportedTexture? roughnessSource,
            string? roughnessTexName,
            ImportedMaterialTexture? samplerSource,
            out int textureIndex,
            out bool hasMetallicMap,
            out bool hasRoughnessMap)
        {
            textureIndex = -1;
            hasMetallicMap = false;
            hasRoughnessMap = false;

            int samplerIdx = GetOrCreateSampler(samplerSource);
            string cacheKey = $"mr:{metallicSource?.Name ?? ""}|{roughnessSource?.Name ?? ""}|{roughnessTexName ?? ""}";
            if (_packedMrCache.TryGetValue(cacheKey, out var cached))
            {
                textureIndex = GetOrCreateTextureForImage(cacheKey, cached.ImageIndex, $"{matName}_metallicRoughness", samplerIdx);
                hasMetallicMap = cached.HasMetallicMap;
                hasRoughnessMap = cached.HasRoughnessMap;
                return true;
            }

            var metalRaw = metallicSource != null && metallicSource.HasData ? metallicSource.ReadBytesTransient() : null;
            var roughRaw = roughnessSource != null && roughnessSource.HasData ? roughnessSource.ReadBytesTransient() : null;
            using var metalBmp = metalRaw != null ? DecodeAnyToBgra(metalRaw) : null;
            using var roughBmp = roughRaw != null ? DecodeAnyToBgra(roughRaw) : null;

            if (metalBmp == null && roughBmp == null)
            {
                return false;
            }

            int width = metalBmp?.Width ?? roughBmp!.Width;
            int height = metalBmp?.Height ?? roughBmp!.Height;

            SKBitmap? resizedRough = null;
            byte[]? metalPixels = null;
            byte[]? roughPixels = null;
            byte[]? packedBgra = null;
            try
            {
                var effectiveRough = roughBmp;
                if (metalBmp != null && roughBmp != null && (roughBmp.Width != width || roughBmp.Height != height))
                {
                    SkiaGraphicsLifecycle.MarkUsed();
                    var targetInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    resizedRough = roughBmp.Resize(targetInfo, SKSamplingOptions.Default);
                    effectiveRough = resizedRough ?? roughBmp;
                }

                int pixelCount = checked(width * height);
                int byteCount = checked(pixelCount * 4);
                bool metalHasSmoothnessInAlpha = false;
                if (metalBmp != null)
                {
                    metalPixels = BigArrayPool<byte>.Shared.Rent(byteCount);
                    metalBmp.CopyBgraPixelsTo(metalPixels);
                    for (int i = 3; i < byteCount; i += 4)
                    {
                        if (metalPixels[i] < 255)
                        {
                            metalHasSmoothnessInAlpha = true;
                            break;
                        }
                    }
                }

                bool roughIsSmoothness = false;
                if (effectiveRough != null && effectiveRough.Width == width && effectiveRough.Height == height)
                {
                    roughPixels = BigArrayPool<byte>.Shared.Rent(byteCount);
                    effectiveRough.CopyBgraPixelsTo(roughPixels);
                    if (!string.IsNullOrEmpty(roughnessTexName))
                    {
                        roughIsSmoothness =
                            roughnessTexName.IndexOf("smooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            roughnessTexName.IndexOf("gloss", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }

                hasMetallicMap = metalPixels != null;
                hasRoughnessMap = roughPixels != null || (metalPixels != null && metalHasSmoothnessInAlpha);

                packedBgra = BigArrayPool<byte>.Shared.Rent(byteCount);

                for (int p = 0; p < pixelCount; p++)
                {
                    int off = p * 4;
                    // BGRA layout: [0]=B, [1]=G, [2]=R, [3]=A
                    // Write 255 (1.0) for unmapped channels so glTF metallicFactor / roughnessFactor apply once cleanly.
                    byte mByte = metalPixels != null ? metalPixels[off + 2] : (byte)255;
                    byte rByte;
                    if (roughPixels != null)
                    {
                        byte val = roughPixels[off + 2];
                        rByte = roughIsSmoothness ? (byte)(255 - val) : val;
                    }
                    else if (metalPixels != null && metalHasSmoothnessInAlpha)
                    {
                        rByte = (byte)(255 - metalPixels[off + 3]);
                    }
                    else
                    {
                        rByte = 255;
                    }

                    // glTF 2.0 metallicRoughnessTexture: G = Roughness, B = Metallic
                    packedBgra[off + 0] = mByte; // B = Metallic
                    packedBgra[off + 1] = rByte; // G = Roughness
                    packedBgra[off + 2] = 255;   // R = unused (occlusion = 1)
                    packedBgra[off + 3] = 255;   // A = opaque
                }

                using var packedBitmap = ImageExtensions.CreateBgraUnpremulBitmap(packedBgra.AsSpan(0, byteCount), width, height, flipVertical: false);
                using var ms = packedBitmap.ConvertToStream(ImageFormat.Png);

                textureIndex = RegisterEncodedTextureFromStream(cacheKey, $"{matName}_metallicRoughness", ms, "image/png", ".png", samplerIdx);
                _packedMrCache[cacheKey] = (_imageIndexByKey[cacheKey], hasMetallicMap, hasRoughnessMap);
                return true;
            }
            finally
            {
                if (packedBgra != null) BigArrayPool<byte>.Shared.Return(packedBgra);
                if (roughPixels != null) BigArrayPool<byte>.Shared.Return(roughPixels);
                if (metalPixels != null) BigArrayPool<byte>.Shared.Return(metalPixels);
                resizedRough?.Dispose();
            }
        }

        private bool TryPackSpecularGlossToRoughnessTexture(string matName, ImportedTexture specSource, ImportedMaterialTexture? samplerSource, out int textureIndex)
        {
            textureIndex = -1;
            if (!specSource.HasData)
            {
                return false;
            }

            int samplerIdx = GetOrCreateSampler(samplerSource);
            string cacheKey = $"specmr:{specSource.Name}";
            if (_imageIndexByKey.TryGetValue(cacheKey, out int cachedImgIdx) && cachedImgIdx >= 0)
            {
                textureIndex = GetOrCreateTextureForImage(cacheKey, cachedImgIdx, $"{matName}_roughness", samplerIdx);
                return true;
            }

            var specBytes = specSource.ReadBytesTransient();
            if (specBytes == null || specBytes.Length == 0)
            {
                return false;
            }

            using var specBmp = DecodeAnyToBgra(specBytes);
            if (specBmp == null)
            {
                return false;
            }

            int width = specBmp.Width;
            int height = specBmp.Height;
            int pixelCount = checked(width * height);
            int byteCount = checked(pixelCount * 4);
            var pixels = BigArrayPool<byte>.Shared.Rent(byteCount);
            byte[]? packedBgra = null;
            try
            {
                specBmp.CopyBgraPixelsTo(pixels);

                bool hasAlphaSmoothness = false;
                for (int i = 3; i < byteCount; i += 4)
                {
                    if (pixels[i] < 255)
                    {
                        hasAlphaSmoothness = true;
                        break;
                    }
                }

                if (!hasAlphaSmoothness)
                {
                    return false;
                }

                packedBgra = BigArrayPool<byte>.Shared.Rent(byteCount);
                for (int p = 0; p < pixelCount; p++)
                {
                    int off = p * 4;
                    packedBgra[off + 0] = 0;                       // B = Metallic (0 for specular workflow)
                    packedBgra[off + 1] = (byte)(255 - pixels[off + 3]); // G = Roughness (1 - Gloss)
                    packedBgra[off + 2] = 255;
                    packedBgra[off + 3] = 255;
                }

                using var packedBitmap = ImageExtensions.CreateBgraUnpremulBitmap(packedBgra.AsSpan(0, byteCount), width, height, flipVertical: false);
                using var ms = packedBitmap.ConvertToStream(ImageFormat.Png);
                textureIndex = RegisterEncodedTextureFromStream(cacheKey, $"{matName}_roughness", ms, "image/png", ".png", samplerIdx);
                return true;
            }
            finally
            {
                if (packedBgra != null) BigArrayPool<byte>.Shared.Return(packedBgra);
                BigArrayPool<byte>.Shared.Return(pixels);
            }
        }

        private bool TryRegisterOcclusionTexture(string matName, string textureName, ImportedMaterialTexture? samplerSource, out int textureIndex)
        {
            textureIndex = -1;
            var source = FindSourceTexture(textureName);
            if (source == null || !source.HasData)
            {
                return false;
            }

            int samplerIdx = GetOrCreateSampler(samplerSource);
            string packedCacheKey = $"occg:{source.Name}";
            if (_imageIndexByKey.TryGetValue(packedCacheKey, out int cachedPackedImg))
            {
                if (cachedPackedImg < 0)
                {
                    return false;
                }
                textureIndex = GetOrCreateTextureForImage(packedCacheKey, cachedPackedImg, $"{matName}_occlusion", samplerIdx);
                return true;
            }

            var sourceBytes = source.ReadBytesTransient();
            using var bmp = sourceBytes != null ? DecodeAnyToBgra(sourceBytes) : null;
            if (bmp != null && bmp.Width > 0 && bmp.Height > 0)
            {
                int width = bmp.Width;
                int height = bmp.Height;
                int pixelCount = checked(width * height);
                int byteCount = checked(pixelCount * 4);
                var pixels = BigArrayPool<byte>.Shared.Rent(byteCount);
                byte[]? packedBgra = null;
                try
                {
                    bmp.CopyBgraPixelsTo(pixels);

                    long sumR = 0;
                    long sumG = 0;
                    int nonGrayCount = 0;
                    byte minG = 255;

                    for (int p = 0; p < pixelCount; p++)
                    {
                        int off = p * 4;
                        byte b = pixels[off + 0];
                        byte g = pixels[off + 1];
                        byte r = pixels[off + 2];

                        sumR += r;
                        sumG += g;
                        if (g < minG)
                        {
                            minG = g;
                        }

                        if (Math.Abs(r - g) > 4 || Math.Abs(g - b) > 4)
                        {
                            nonGrayCount++;
                        }
                    }

                    double meanR = (double)sumR / pixelCount;
                    double meanG = (double)sumG / pixelCount;
                    double nonGrayRatio = (double)nonGrayCount / pixelCount;

                    // Unity shaders (URP/HDRP/custom MaskMaps) frequently store Ambient Occlusion in channel G
                    // while channel R holds dark Metallic/Specular (~0). glTF 2.0 samples occlusion strictly from R,
                    // which would multiply lit albedo by ~0 (pitch black). Repack channel G -> grayscale R/G/B when detected.
                    if (nonGrayRatio >= 0.10 && meanG >= 140.0 && (meanG - meanR) >= 50.0)
                    {
                        if (minG >= 250)
                        {
                            _imageIndexByKey[packedCacheKey] = -1;
                            return false;
                        }

                        packedBgra = BigArrayPool<byte>.Shared.Rent(byteCount);
                        for (int p = 0; p < pixelCount; p++)
                        {
                            int off = p * 4;
                            byte ao = pixels[off + 1];
                            packedBgra[off + 0] = ao;
                            packedBgra[off + 1] = ao;
                            packedBgra[off + 2] = ao;
                            packedBgra[off + 3] = 255;
                        }

                        using var packedBitmap = ImageExtensions.CreateBgraUnpremulBitmap(packedBgra.AsSpan(0, byteCount), width, height, flipVertical: false);
                        using var ms = packedBitmap.ConvertToStream(ImageFormat.Png);
                        textureIndex = RegisterEncodedTextureFromStream(packedCacheKey, $"{matName}_occlusion", ms, "image/png", ".png", samplerIdx);
                        return true;
                    }
                }
                finally
                {
                    if (packedBgra != null) BigArrayPool<byte>.Shared.Return(packedBgra);
                    BigArrayPool<byte>.Shared.Return(pixels);
                }

                string srcCacheKey = $"src:{source.Name}";
                if (_imageIndexByKey.TryGetValue(srcCacheKey, out int cachedSrcImg) && cachedSrcImg >= 0)
                {
                    string cleanName = Path.GetFileNameWithoutExtension(source.Name);
                    if (string.IsNullOrWhiteSpace(cleanName)) cleanName = $"texture_{cachedSrcImg}";
                    textureIndex = GetOrCreateTextureForImage(srcCacheKey, cachedSrcImg, cleanName, samplerIdx);
                    return true;
                }

                if (sourceBytes != null && IsPng(sourceBytes))
                {
                    textureIndex = RegisterStreamingSourceTexture(srcCacheKey, source, "image/png", ".png", samplerIdx);
                    return true;
                }
                if (sourceBytes != null && IsJpeg(sourceBytes))
                {
                    textureIndex = RegisterStreamingSourceTexture(srcCacheKey, source, "image/jpeg", ".jpg", samplerIdx);
                    return true;
                }

                using var reusedPng = bmp.ConvertToStream(ImageFormat.Png);
                if (reusedPng.Length == 0)
                {
                    Logger.Warning($"Skipping glTF texture '{source.Name}': unable to decode or transcode image to PNG/JPEG.");
                    return false;
                }

                textureIndex = RegisterEncodedTextureFromStream(srcCacheKey, source.Name, reusedPng, "image/png", ".png", samplerIdx);
                return true;
            }

            return TryRegisterTexture(textureName, out textureIndex, samplerSource);
        }

        private static bool IsPng(ReadOnlySpan<byte> data)
        {
            return data.Length >= 8
                && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
                && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;
        }

        private static bool IsJpeg(ReadOnlySpan<byte> data)
        {
            return data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
        }

        private static SKBitmap? DecodeAnyToBgra(byte[] data)
        {
            var bmp = ImageExtensions.DecodeBgraUnpremul(data);
            if (bmp != null)
            {
                return bmp;
            }

            return TryDecodeTgaToBgra(data);
        }

        /// <summary>
        /// Minimal pure-C# TGA decoder supporting uncompressed and RLE 24/32/8-bit TGA files
        /// (including AssetStudio's own <c>ImageExtensions.WriteTga32</c> output).
        /// </summary>
        private static SKBitmap? TryDecodeTgaToBgra(byte[] data)
        {
            if (data == null || data.Length < 18)
            {
                return null;
            }

            int idLength = data[0];
            int colorMapType = data[1];
            int imageType = data[2];
            if (colorMapType != 0 || (imageType != 2 && imageType != 3 && imageType != 10 && imageType != 11))
            {
                return null;
            }

            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12, 2));
            int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14, 2));
            int bpp = data[16];
            byte descriptor = data[17];
            if (width <= 0 || height <= 0 || (bpp != 8 && bpp != 24 && bpp != 32))
            {
                return null;
            }

            int bytesPerPixel = bpp / 8;
            int srcOffset = 18 + idLength;
            if (srcOffset >= data.Length)
            {
                return null;
            }

            long pixelCountLong = (long)width * height;
            long byteCountLong = pixelCountLong * 4L;
            if (pixelCountLong <= 0 || byteCountLong <= 0 || byteCountLong > int.MaxValue)
            {
                return null;
            }

            bool isRle = imageType == 10 || imageType == 11;
            if (!isRle && srcOffset + pixelCountLong * bytesPerPixel > data.Length)
            {
                return null;
            }

            bool topOrigin = (descriptor & 0x20) != 0;
            SkiaGraphicsLifecycle.MarkUsed();
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var bitmap = new SKBitmap(info);
            try
            {
                var dstSpan = bitmap.GetWritablePixelSpan();
                int rowBytes = bitmap.RowBytes;
                if (dstSpan.Length < (long)rowBytes * height || rowBytes < width * 4)
                {
                    bitmap.Dispose();
                    return null;
                }

                if (!isRle)
                {
                    int pos = srcOffset;
                    for (int y = 0; y < height; y++)
                    {
                        int dstY = topOrigin ? y : (height - 1 - y);
                        int dstRowOff = dstY * rowBytes;
                        for (int x = 0; x < width; x++)
                        {
                            ReadTgaPixel(data, pos, bytesPerPixel, dstSpan, dstRowOff + x * 4);
                            pos += bytesPerPixel;
                        }
                    }
                }
                else
                {
                    long dstPixel = 0;
                    int x = 0;
                    int y = 0;
                    int pos = srcOffset;
                    while (dstPixel < pixelCountLong && pos < data.Length)
                    {
                        byte header = data[pos++];
                        int count = (header & 0x7F) + 1;
                        if ((header & 0x80) != 0)
                        {
                            if (pos + bytesPerPixel > data.Length)
                            {
                                bitmap.Dispose();
                                return null;
                            }
                            for (int k = 0; k < count && dstPixel < pixelCountLong; k++, dstPixel++)
                            {
                                int dstY = topOrigin ? y : (height - 1 - y);
                                ReadTgaPixel(data, pos, bytesPerPixel, dstSpan, dstY * rowBytes + x * 4);
                                if (++x == width)
                                {
                                    x = 0;
                                    y++;
                                }
                            }
                            pos += bytesPerPixel;
                        }
                        else
                        {
                            if (pos + (long)count * bytesPerPixel > data.Length)
                            {
                                bitmap.Dispose();
                                return null;
                            }
                            for (int k = 0; k < count && dstPixel < pixelCountLong; k++, dstPixel++)
                            {
                                int dstY = topOrigin ? y : (height - 1 - y);
                                ReadTgaPixel(data, pos, bytesPerPixel, dstSpan, dstY * rowBytes + x * 4);
                                pos += bytesPerPixel;
                                if (++x == width)
                                {
                                    x = 0;
                                    y++;
                                }
                            }
                        }
                    }

                    if (dstPixel < pixelCountLong)
                    {
                        bitmap.Dispose();
                        return null;
                    }
                }

                GC.KeepAlive(bitmap);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static void ReadTgaPixel(byte[] src, int srcOff, int bytesPerPixel, Span<byte> dst, int dstOff)
        {
            if (bytesPerPixel == 4)
            {
                dst[dstOff + 0] = src[srcOff + 0];
                dst[dstOff + 1] = src[srcOff + 1];
                dst[dstOff + 2] = src[srcOff + 2];
                dst[dstOff + 3] = src[srcOff + 3];
            }
            else if (bytesPerPixel == 3)
            {
                dst[dstOff + 0] = src[srcOff + 0];
                dst[dstOff + 1] = src[srcOff + 1];
                dst[dstOff + 2] = src[srcOff + 2];
                dst[dstOff + 3] = 255;
            }
            else
            {
                byte g = src[srcOff];
                dst[dstOff + 0] = g;
                dst[dstOff + 1] = g;
                dst[dstOff + 2] = g;
                dst[dstOff + 3] = 255;
            }
        }

    }
}
