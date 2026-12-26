using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio;

public partial class ModelConverter
{
    private sealed class MaterialTextureBindings(
        Material mat, MaterialInputs input, ImportedMaterial target, ModelTextureQueue queue,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? activeResolver)
    {
        private ImportedMaterialTexture? fallbackDiffuseCandidate;
        private bool fallbackDiffuseIsDeclared;
        private ImportedMaterialTexture? toonShadeFallbackCandidate;
        private readonly Dictionary<ImportedMaterialTexture, int> diffusePriorities = new();
        private readonly HashSet<Texture2D> seenNonDiffuseTextures = new();
        private readonly HashSet<string> seenNonDiffuseTextureNames = new(StringComparer.OrdinalIgnoreCase);
        private int normalMapSlotCount;

        internal Dictionary<string, string> RecordedProperties { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, float[]> RecordedTransforms { get; } = new(StringComparer.Ordinal);
        internal Dictionary<ImportedMaterialTexture, string> PropertyBySlot { get; } = new();
        internal List<string> UnmappedSlots { get; } = new();
        internal bool HasSpecularOrMetallic => target.Textures.Any(static t => t.Dest == 3 || t.Dest == 2);
        internal bool HasNormal => normalMapSlotCount != 0;
        internal bool HasMultipleNormals => normalMapSlotCount > 1;
        internal bool HasFoliageLeaf { get; private set; }
        internal bool HasDiffuse { get; private set; }
        internal bool PromotedDiffuse { get; private set; }

        internal void Bind()
        {
            target.Textures = new List<ImportedMaterialTexture>();
            foreach (var (ownerMat, texEnv) in input.TextureSlots)
            {
                if (texEnv.Value == null || texEnv.Value.m_Texture == null || texEnv.Value.m_Texture.IsNull || input.Metadata?.IsNon2DTexture(texEnv.Key) == true)
                    continue;

                var source = ResolveTexture(ownerMat, texEnv);
                if (source != null)
                    BindTexture(texEnv, source);
            }

            PrioritizeDiffuse();
            HasDiffuse = target.Textures.Any(static texture => texture.Dest == 0);
        }

        private Texture2D? ResolveTexture(Material ownerMat, KeyValuePair<string, UnityTexEnv> texEnv)
        {
            var textureRef = texEnv.Value.m_Texture;
            Texture2D? source = null;
            if (activeResolver != null)
            {
                source = activeResolver(ownerMat, texEnv.Key, textureRef);
                if (source == null && !ReferenceEquals(ownerMat, mat))
                {
                    source = activeResolver(mat, texEnv.Key, textureRef);
                }
            }
            if (source == null && textureRef != null && !textureRef.IsNull) //TODO other Texture
            {
                if (!TryFindTextureInMaterialScope(ownerMat, textureRef, out source)
                    && !ReferenceEquals(ownerMat, mat))
                {
                    TryFindTextureInMaterialScope(mat, textureRef, out source);
                }
            }

            if (source == null && textureRef != null && !textureRef.IsNull)
            {
                // Do not warn for valid non-2D Texture assets (Cubemap, RenderTexture, Texture3D, etc.)
                bool isNon2DAsset = textureRef.TryGetAssetsFile(out var rf) && rf != null
                    && textureRef.TryGet(out var anyTexObj) && anyTexObj != null && anyTexObj is not Texture2D;
                if (!isNon2DAsset)
                {
                    Logger.Warning($"Unable to resolve texture reference for material {mat.m_Name}, property {texEnv.Key}, PathID {textureRef.m_PathID}.");
                }
            }
            return source;
        }

        private (int Destination, bool Internal, bool DeclaredMain) ResolveDestination(string property, Texture2D source)
        {
            bool isNonModifiableInternal = (input.Metadata != null && input.Metadata.IsNonModifiableTexture(property))
                || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(property);
            bool isDeclaredMainTex = input.Metadata != null
                && !string.IsNullOrWhiteSpace(input.Metadata.DeclaredMainTextureProperty)
                && string.Equals(property, input.Metadata.DeclaredMainTextureProperty, StringComparison.OrdinalIgnoreCase);

            int dest = isNonModifiableInternal ? -1 : GetTextureDestination(property);
            if (isDeclaredMainTex && !isNonModifiableInternal)
            {
                dest = 0;
            }
            else if (dest < 0 && !isNonModifiableInternal && input.Metadata != null)
            {
                dest = input.Metadata.GetTextureRole(property) switch
                {
                    ShaderTextureSemanticRole.Albedo when !IsLikelyNonDiffuseTextureAssetName(source.m_Name) => 0,
                    ShaderTextureSemanticRole.Normal => 1,
                    ShaderTextureSemanticRole.Specular => 2,
                    ShaderTextureSemanticRole.Metallic => 3,
                    ShaderTextureSemanticRole.Emission => 4,
                    ShaderTextureSemanticRole.Occlusion => 5,
                    ShaderTextureSemanticRole.Mask => 7,
                    ShaderTextureSemanticRole.Roughness => 8,
                    ShaderTextureSemanticRole.Alpha => 9,
                    _ => -1
                };
            }

            // Generic non-auxiliary custom slots (e.g. _tx) or packed compound color+spec/mask slots
            // (e.g. _Tex_ColorA_HairSpecMap) carrying an explicitly named Albedo/BaseColor/Diffuse
            // texture asset (e.g. T_Character_Hair_Diffuse, T_Character_Mask_Albedo) map directly to Diffuse (Dest = 0).
            if (!isNonModifiableInternal
                && ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix(source.m_Name)
                && ((dest < 0 && !IsLikelyAuxiliaryTextureProperty(property))
                    || ((dest == 2 || dest == 7) && !IsStrictStandardNonDiffuseSlot(property))))
            {
                dest = 0;
            }

            // Generic slots like _Texture / _Tex (or misnamed emission slots) may carry a normal map in custom/ShaderGraph shaders;
            // never bind a texture whose asset name indicates a normal/bump map to Diffuse (Dest = 0) or Emission (Dest = 4).
            if (dest == 0 && !isDeclaredMainTex && GetDiffuseSlotPriority(property) >= 31 && IsLikelyNormalMapTextureAssetName(source.m_Name))
            {
                dest = 1;
            }
            else if (dest == 4 && IsLikelyNormalMapTextureAssetName(source.m_Name))
            {
                dest = 1;
            }
            return (dest, isNonModifiableInternal, isDeclaredMainTex);
        }

        private void BindTexture(KeyValuePair<string, UnityTexEnv> texEnv, Texture2D source)
        {
            var (dest, isNonModifiableInternal, isDeclaredMainTex) = ResolveDestination(texEnv.Key, source);
            var sampler = MaterialSamplerSettings.FromTexture(source);
            int uvChannel = ResolveUvChannelForSlot(texEnv.Key, dest);
            var texture = new ImportedMaterialTexture();
            target.Textures.Add(texture);
            texture.Dest = dest;
            texture.Name = queue.AllocateName(source);
            texture.Offset = texEnv.Value.m_Offset;
            texture.Scale = texEnv.Value.m_Scale;
            texture.UvChannel = uvChannel;
            if (sampler.HasExplicitSettings)
            {
                texture.WrapU = sampler.WrapU;
                texture.WrapV = sampler.WrapV;
                texture.FilterMode = sampler.FilterMode;
                texture.AnisoLevel = sampler.AnisoLevel;
                texture.MipBias = sampler.MipBias;
            }
            RecordedProperties[texEnv.Key] = texture.Name;
            RecordedTransforms[texEnv.Key] = new[]
            {
                texEnv.Value.m_Scale.X,
                texEnv.Value.m_Scale.Y,
                texEnv.Value.m_Offset.X,
                texEnv.Value.m_Offset.Y,
                uvChannel
            };
            PropertyBySlot[texture] = texEnv.Key;

            if (IsFoliageLeafTextureSlot(texEnv.Key))
            {
                HasFoliageLeaf = true;
            }

            if (texture.Dest == 0)
            {
                int basePriority = isDeclaredMainTex ? 0 : GetDiffuseSlotPriority(texEnv.Key);
                // Deprioritize stale undeclared diffuse properties when shader metadata is available.
                if (input.Metadata != null && input.Metadata.HasDeclaredProperties && !input.Metadata.ContainsDeclaredProperty(texEnv.Key))
                {
                    basePriority += 100;
                }
                diffusePriorities[texture] = basePriority;
            }
            else
            {
                seenNonDiffuseTextures.Add(source);
                seenNonDiffuseTextureNames.Add(texture.Name);
                if (texture.Dest == 1)
                {
                    normalMapSlotCount++;
                }
                else if (texture.Dest < 0 && !isNonModifiableInternal)
                {
                    if (!IsLikelyAuxiliaryTextureProperty(texEnv.Key)
                        && !IsLikelyNonDiffuseTextureAssetName(source.m_Name))
                    {
                        bool isDeclared = input.Metadata == null || !input.Metadata.HasDeclaredProperties || input.Metadata.ContainsDeclaredProperty(texEnv.Key);
                        if (fallbackDiffuseCandidate == null || (isDeclared && !fallbackDiffuseIsDeclared))
                        {
                            fallbackDiffuseCandidate = texture;
                            fallbackDiffuseIsDeclared = isDeclared;
                        }
                    }
                    else if (IsToonShadeFallbackTextureSlot(texEnv.Key)
                        && !IsLikelyNonDiffuseTextureAssetName(source.m_Name))
                    {
                        toonShadeFallbackCandidate ??= texture;
                    }
                }

                if (!isNonModifiableInternal && texture.Dest < 0)
                {
                    if (!UnmappedSlots.Contains(texEnv.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        UnmappedSlots.Add(texEnv.Key);
                    }
                }
            }

            queue.Enqueue(source, texture.Name, mat.m_Name, texEnv.Key, forceNormalMapUnpack: texture.Dest is 1 or 10);
        }

        private int ResolveUvChannelForSlot(string propertyName, int dest)
        {
            int GetFloatInt(string key, int fallback = 0)
                => input.Numbers.TryGetValue(key, out float v) && float.IsFinite(v) ? Math.Max(0, (int)MathF.Round(v)) : fallback;

            int uvBase = GetFloatInt("_UVBase", GetFloatInt("_UVBase0", 0));
            int uvSec = GetFloatInt("_UVSec", 0);
            if (dest is 10 || propertyName.Equals("_DetailAlbedoMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_DetailNormalMap", StringComparison.OrdinalIgnoreCase)
                || propertyName.Equals("_DetailMap", StringComparison.OrdinalIgnoreCase))
            {
                return GetFloatInt("_UVDetail", uvSec);
            }
            if (dest == 4)
            {
                return GetFloatInt("_UVEmissive", uvBase);
            }
            if (dest == 1)
            {
                return GetFloatInt("_UVNormal", GetFloatInt("_UVBump", uvBase));
            }
            if (dest == 5)
            {
                return GetFloatInt("_UVOcclusion", uvBase);
            }
            if (dest == 2)
            {
                return GetFloatInt("_UVSpecular", uvBase);
            }
            if (dest is 3 or 7 or 8)
            {
                return GetFloatInt("_UVMask", uvBase);
            }
            if (dest == 6)
            {
                return GetFloatInt("_UVHeight", uvBase);
            }
            return uvBase;
        }

        private void PrioritizeDiffuse()
        {
            // When multiple slots map to diffuse (Dest = 0), e.g. _BaseEyeIrisMap + _BaseEyeWhiteMap or _MainTexture + _Texture,
            // ensure the highest-priority diffuse slot comes first so exporters select it as primary baseColorTexture.
            if (diffusePriorities.Count > 1)
            {
                ImportedMaterialTexture? bestDiffuse = null;
                int bestPriority = int.MaxValue;
                for (int i = 0; i < target.Textures.Count; i++)
                {
                    var t = target.Textures[i];
                    if (t.Dest == 0 && diffusePriorities.TryGetValue(t, out int prio) && prio < bestPriority)
                    {
                        bestPriority = prio;
                        bestDiffuse = t;
                    }
                }

                if (bestDiffuse != null && target.Textures[0] != bestDiffuse)
                {
                    target.Textures.Remove(bestDiffuse);
                    target.Textures.Insert(0, bestDiffuse);
                }
            }
        }

        internal void ResolveDiffuse(MaterialFamily family)
        {
            // Custom/ShaderGraph shaders often name their primary color map generically (e.g. _Texture, _tx).
            // If no standard diffuse slot was matched, promote the first non-auxiliary texture to diffuse (Dest = 0),
            // EXCEPT on water/refractive/invisible shaders OR Shader Graph shaders whose declared main texture slot
            // was intentionally left unassigned.
            bool shaderGraphHasUnassignedDeclaredMainTex = input.Metadata != null
                && input.Metadata.IsShaderGraph
                && !string.IsNullOrWhiteSpace(input.Metadata.DeclaredMainTextureProperty);
            if (!HasDiffuse && family != MaterialFamily.Water && family != MaterialFamily.Refractive && family != MaterialFamily.Invisible && !shaderGraphHasUnassignedDeclaredMainTex)
            {
                if (fallbackDiffuseCandidate != null)
                {
                    fallbackDiffuseCandidate.Dest = 0;
                    HasDiffuse = true;
                    PromotedDiffuse = true;
                    if (PropertyBySlot.TryGetValue(fallbackDiffuseCandidate, out var promotedSlot))
                    {
                        UnmappedSlots.RemoveAll(s => string.Equals(s, promotedSlot, StringComparison.OrdinalIgnoreCase));
                    }
                }
                else if ((family == MaterialFamily.Toon) && toonShadeFallbackCandidate != null)
                {
                    toonShadeFallbackCandidate.Dest = 0;
                    HasDiffuse = true;
                    PromotedDiffuse = true;
                    if (PropertyBySlot.TryGetValue(toonShadeFallbackCandidate, out var promotedShadeSlot))
                    {
                        UnmappedSlots.RemoveAll(s => string.Equals(s, promotedShadeSlot, StringComparison.OrdinalIgnoreCase));
                    }
                }
                else if (activeResolver != null)
                {
                    // Final fallback: consult injected resolver for SQLite MaterialCache / MeshMaterialResolvedCache main texture
                    // when cross-bundle m_Externals filenames did not resolve via PPtr, strictly rejecting normal/mask/auxiliary maps.
                    var fallbackMainTex = activeResolver(mat, string.Empty, null);
                    if (fallbackMainTex != null
                        && !seenNonDiffuseTextures.Contains(fallbackMainTex)
                        && !IsLikelyNonDiffuseTextureAssetName(fallbackMainTex.m_Name))
                    {
                        var allocatedName = queue.AllocateName(fallbackMainTex);
                        if (!seenNonDiffuseTextureNames.Contains(allocatedName))
                        {
                            var fallbackTexEntry = new ImportedMaterialTexture
                            {
                                Name = allocatedName,
                                Dest = 0,
                                Offset = Vector2.Zero,
                                Scale = new Vector2(1f, 1f)
                            };
                            target.Textures.Insert(0, fallbackTexEntry);
                            RecordedProperties.TryAdd("_MainTex", allocatedName);
                            PropertyBySlot[fallbackTexEntry] = "_MainTex";
                            queue.Enqueue(fallbackMainTex, fallbackTexEntry.Name, mat.m_Name, "_MainTex", forceNormalMapUnpack: false);
                            HasDiffuse = true;
                            PromotedDiffuse = true;
                        }
                    }
                }
            }
        }

        internal void BakeComposite(MaterialFamily family, ImageFormat imageFormat, ExportBinaryBlobStore? store)
        {
            // On-demand GPU UV-space albedo baking for composite custom / Shader Graph materials
            // (e.g. channel-palette tinting, multi-layer makeup/decal overlays, procedural Shader Graph composites).
            // Only invoked when an export session pushes a baker (glTF/FBX/OBJ); Unity Project export stays lossless.
            var activeCompositeBaker = AmbientCompositeAlbedoBaker.Value;
            if (activeCompositeBaker != null
                && input.Shader != null
                && input.Metadata != null
                && family != MaterialFamily.Water
                && family != MaterialFamily.Refractive
                && family != MaterialFamily.Invisible)
            {
                var compositeInfo = input.Metadata.ClassifyComposite(mat);
                if (compositeInfo.IsComposite && compositeInfo.CanBakeAlbedoOnGpu)
                {
                    try
                    {
                        var bakedTexture = activeCompositeBaker(mat, input.Shader, compositeInfo, imageFormat);
                        if (bakedTexture != null && bakedTexture.HasData && !string.IsNullOrWhiteSpace(bakedTexture.Name))
                        {
                            string uniqueBakedName = queue.AddComposite(bakedTexture, store);

                            // Demote any uncomposited raw diffuse textures so exporters bind the baked composite albedo as primary.
                            for (int i = 0; i < target.Textures.Count; i++)
                            {
                                if (target.Textures[i].Dest == 0)
                                {
                                    target.Textures[i].Dest = -1;
                                }
                            }

                            var bakedSlot = new ImportedMaterialTexture
                            {
                                Name = uniqueBakedName,
                                Dest = 0,
                                Offset = Vector2.Zero,
                                Scale = new Vector2(1f, 1f)
                            };
                            target.Textures.Insert(0, bakedSlot);
                            RecordedProperties["_BakedCompositeAlbedo"] = uniqueBakedName;
                            // Composite colors are already evaluated into the baked texture; neutralize Diffuse RGB to prevent double-tinting.
                            target.Diffuse = new Color(1f, 1f, 1f, target.Diffuse.A);
                            HasDiffuse = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"Composite albedo bake skipped for material '{mat.m_Name}' ({input.ShaderName}): {ex.Message}");
                    }
                }
            }
        }
    }
}
