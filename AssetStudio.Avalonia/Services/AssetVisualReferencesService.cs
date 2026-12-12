#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public enum ReferencesTypeFilter
{
    All = 0,
    Textures = 1,
    Materials = 2,
    Meshes = 3,
    Animations = 4,
    Objects = 5
}

public sealed class VisualLinkedTextureItem
{
    public required AssetReferenceItem TextureReference { get; init; }
    public string TextureName { get; init; } = string.Empty;
    public string SlotLabel { get; init; } = string.Empty;
    public string OwnerMaterialName { get; init; } = string.Empty;
    public AssetReferenceItem? OwnerMaterialReference { get; init; }
    public string ResolutionText { get; init; } = string.Empty;
    internal Texture2D? LiveTexture { get; init; }
}

public sealed class VisualOutfitTargetItem
{
    public required AssetReferenceItem TargetReference { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string BadgeText { get; init; } = string.Empty;
}

public sealed class AssetVisualReferencesSnapshot
{
    public static readonly AssetVisualReferencesSnapshot Empty = new();

    public IReadOnlyList<VisualLinkedTextureItem> LinkedTextures { get; init; } = Array.Empty<VisualLinkedTextureItem>();
    public IReadOnlyList<VisualOutfitTargetItem> LinkedOutfitTargets { get; init; } = Array.Empty<VisualOutfitTargetItem>();
    public IReadOnlyList<string> ExportableLinkedUniqueIds { get; init; } = Array.Empty<string>();
    public string LinkedTexturesSectionTitle { get; init; } = "Linked Textures";
    public string LinkedOutfitsSectionTitle { get; init; } = "Used On Models / Outfits";

    public bool HasAnyVisualData => LinkedTextures.Count > 0 || LinkedOutfitTargets.Count > 0;
}

/// <summary>
/// Strictly on-demand visual relationship resolver for the References tab:
/// - Resolves 2-hop Mesh/GameObject/Prefab -> Renderer -> Material -> Texture2D cards with Shader Graph Blackboard slot names.
/// - Resolves 2-hop reverse Texture2D/Material -> Material -> Renderer/GameObject/Mesh outfit discovery.
/// - Decodes tiny bounded 64x64 PNG thumbnails lazily without holding full-resolution bitmaps in memory.
/// </summary>
public static class AssetVisualReferencesService
{
    public const int MaxLinkedTextureCards = 32;
    public const int MaxLinkedOutfitTargets = 32;
    public const int MaxRenderersToTraverse = 64;
    public const int MaxMaterialsForReverseLookup = 20;
    public const int DefaultThumbnailMaxSide = 64;

    public static bool MatchesTypeFilter(ClassIDType type, ReferencesTypeFilter filter)
    {
        return filter switch
        {
            ReferencesTypeFilter.All => true,
            ReferencesTypeFilter.Textures => type is ClassIDType.Texture2D
                or ClassIDType.Sprite
                or ClassIDType.SpriteAtlas
                or ClassIDType.Cubemap
                or ClassIDType.RenderTexture
                or ClassIDType.Texture3D
                or ClassIDType.Texture2DArray
                or ClassIDType.CustomRenderTexture,
            ReferencesTypeFilter.Materials => type is ClassIDType.Material
                or ClassIDType.Shader
                or ClassIDType.ComputeShader,
            ReferencesTypeFilter.Meshes => type is ClassIDType.Mesh
                or ClassIDType.Avatar
                or ClassIDType.SkinnedMeshRenderer
                or ClassIDType.MeshRenderer
                or ClassIDType.MeshFilter,
            ReferencesTypeFilter.Animations => type is ClassIDType.AnimationClip
                or ClassIDType.Animator
                or ClassIDType.AnimatorController
                or ClassIDType.AnimatorOverrideController
                or ClassIDType.Animation,
            ReferencesTypeFilter.Objects => !MatchesTypeFilter(type, ReferencesTypeFilter.Textures)
                && !MatchesTypeFilter(type, ReferencesTypeFilter.Materials)
                && !MatchesTypeFilter(type, ReferencesTypeFilter.Meshes)
                && !MatchesTypeFilter(type, ReferencesTypeFilter.Animations),
            _ => true
        };
    }

    public static AssetVisualReferencesSnapshot BuildVisualSnapshot(
        AssetItem? selectedItem,
        AssetStudio.Object? resolvedObject,
        AssetReferencesSnapshot baseSnapshot,
        AssetReferencesQueryContext? context,
        Func<AssetReferenceItem, AssetStudio.Object?>? resolveReferenceObject = null,
        CancellationToken cancellationToken = default)
    {
        if (baseSnapshot == null || (selectedItem == null && resolvedObject == null))
        {
            return AssetVisualReferencesSnapshot.Empty;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var targetType = resolvedObject?.type ?? selectedItem?.Type ?? baseSnapshot.TargetType;
        var projectIndex = context?.ProjectIndex;
        var linkedTextures = new List<VisualLinkedTextureItem>();
        var seenTextureKeys = new HashSet<string>(StringComparer.Ordinal);
        var linkedOutfits = new List<VisualOutfitTargetItem>();
        var seenOutfitKeys = new HashSet<string>(StringComparer.Ordinal);
        var exportableIds = new HashSet<string>(StringComparer.Ordinal);

        void TryAddExportable(string? uid, ClassIDType type)
        {
            if (string.IsNullOrWhiteSpace(uid))
            {
                return;
            }

            if (type is ClassIDType.Mesh
                or ClassIDType.Texture2D
                or ClassIDType.Sprite
                or ClassIDType.Material
                or ClassIDType.AnimationClip
                or ClassIDType.Avatar
                or ClassIDType.Shader)
            {
                exportableIds.Add(uid!);
            }
        }

        if (!string.IsNullOrWhiteSpace(baseSnapshot.TargetUniqueId))
        {
            TryAddExportable(baseSnapshot.TargetUniqueId, targetType);
        }

        AssetStudio.Object? TryResolve(AssetReferenceItem reference)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resolveReferenceObject != null)
            {
                var resolved = resolveReferenceObject(reference);
                if (resolved != null)
                {
                    return resolved;
                }
            }

            return TryFindInLoadedFiles(context?.LoadedFiles, reference);
        }

        void CollectTexturesFromMaterial(Material mat, AssetReferenceItem? matRef)
        {
            if (linkedTextures.Count >= MaxLinkedTextureCards)
            {
                return;
            }

            string matName = !string.IsNullOrWhiteSpace(mat.m_Name) ? mat.m_Name : (matRef?.Name ?? "Material");
            string matUid = mat.assetsFile != null
                ? AssetHandle.BuildUniqueID(mat.assetsFile, mat.m_PathID)
                : (matRef?.AssetUniqueId ?? string.Empty);
            TryAddExportable(matUid, ClassIDType.Material);

            Shader? shader = null;
            if (mat.m_Shader != null && !mat.m_Shader.IsNull)
            {
                mat.m_Shader.TryGet(out shader);
            }

            var shaderMeta = ShaderPropertyMetadata.GetOrCreate(shader);
            var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
            if (texEnvs == null)
            {
                return;
            }

            foreach (var kv in texEnvs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (linkedTextures.Count >= MaxLinkedTextureCards)
                {
                    break;
                }

                var pptr = kv.Value?.m_Texture;
                if (pptr == null || pptr.IsNull)
                {
                    continue;
                }

                Texture? texObj = null;
                pptr.TryGet(out texObj);
                var tex2D = texObj as Texture2D;

                var texRef = BuildReferenceItemForPPtr(
                    mat.assetsFile,
                    pptr.m_FileID,
                    pptr.m_PathID,
                    texObj,
                    string.IsNullOrWhiteSpace(kv.Key) ? "Texture" : kv.Key,
                    ClassIDType.Texture2D,
                    projectIndex);
                if (texRef == null)
                {
                    continue;
                }

                string slotLabel = ResolveSlotDisplayLabel(shaderMeta, kv.Key);
                string dedupKey = $"{texRef.AssetUniqueId}\u001f{matUid}\u001f{slotLabel}";
                if (!seenTextureKeys.Add(dedupKey))
                {
                    continue;
                }

                TryAddExportable(texRef.AssetUniqueId, texRef.AssetType);
                string resText = tex2D != null && tex2D.m_Width > 0 && tex2D.m_Height > 0
                    ? $"{tex2D.m_Width}×{tex2D.m_Height}"
                    : string.Empty;

                linkedTextures.Add(new VisualLinkedTextureItem
                {
                    TextureReference = texRef,
                    TextureName = texRef.Name,
                    SlotLabel = slotLabel,
                    OwnerMaterialName = matName,
                    OwnerMaterialReference = matRef,
                    ResolutionText = resText,
                    LiveTexture = tex2D
                });
            }
        }

        void CollectRendererMaterialsAndMesh(Renderer renderer, string? viaMaterialName, bool addMeshAsOutfit)
        {
            cancellationToken.ThrowIfCancellationRequested();

            GameObject? ownerGo = null;
            if (renderer.m_GameObject != null && !renderer.m_GameObject.IsNull)
            {
                renderer.m_GameObject.TryGet(out ownerGo);
            }

            if (addMeshAsOutfit && linkedOutfits.Count < MaxLinkedOutfitTargets)
            {
                Mesh? rendererMesh = ResolveMeshFromRenderer(renderer, ownerGo);
                if (rendererMesh != null)
                {
                    var meshRef = BuildReferenceItemForObject(rendererMesh, "Outfit Mesh", AssetReferenceDirection.ReferencedBy);
                    if (meshRef != null && seenOutfitKeys.Add(meshRef.AssetUniqueId))
                    {
                        TryAddExportable(meshRef.AssetUniqueId, ClassIDType.Mesh);
                        var goName = ownerGo?.m_Name;
                        string subtitle = !string.IsNullOrWhiteSpace(viaMaterialName)
                            ? (!string.IsNullOrWhiteSpace(goName)
                                ? $"Object '{goName}' • via '{viaMaterialName}'"
                                : $"Via Material '{viaMaterialName}'")
                            : (!string.IsNullOrWhiteSpace(goName)
                                ? $"Object '{goName}' • {renderer.type}"
                                : renderer.type.ToString());
                        linkedOutfits.Add(new VisualOutfitTargetItem
                        {
                            TargetReference = meshRef,
                            DisplayName = meshRef.Name,
                            Subtitle = subtitle,
                            BadgeText = "Mesh"
                        });
                    }
                }
                else if (ownerGo != null)
                {
                    var goRef = BuildReferenceItemForObject(ownerGo, "Outfit Object", AssetReferenceDirection.ReferencedBy);
                    if (goRef != null && seenOutfitKeys.Add(goRef.AssetUniqueId))
                    {
                        string subtitle = !string.IsNullOrWhiteSpace(viaMaterialName)
                            ? $"Via Material '{viaMaterialName}' • {renderer.type}"
                            : renderer.type.ToString();
                        linkedOutfits.Add(new VisualOutfitTargetItem
                        {
                            TargetReference = goRef,
                            DisplayName = goRef.Name,
                            Subtitle = subtitle,
                            BadgeText = "GameObject"
                        });
                    }
                }
            }

            if (renderer.m_Materials != null)
            {
                for (int m = 0; m < renderer.m_Materials.Length && linkedTextures.Count < MaxLinkedTextureCards; m++)
                {
                    var matPptr = renderer.m_Materials[m];
                    if (matPptr == null || matPptr.IsNull)
                    {
                        continue;
                    }

                    if (matPptr.TryGet(out var mat) && mat != null)
                    {
                        var matRef = BuildReferenceItemForObject(mat, "Material", AssetReferenceDirection.References);
                        CollectTexturesFromMaterial(mat, matRef);
                    }
                }
            }
        }

        string texturesTitle = "Linked Textures";
        string outfitsTitle = "Used On Models / Outfits";

        switch (resolvedObject)
        {
            case Material mat:
                texturesTitle = "Material Textures";
                outfitsTitle = "Models / Outfits Using This Material";
                CollectTexturesFromMaterial(mat, BuildReferenceItemForObject(mat, "Material", AssetReferenceDirection.References));
                CollectReverseOutfitsFromReferences(
                    baseSnapshot.ReferencedBy,
                    viaMaterialName: mat.m_Name,
                    TryResolve,
                    CollectRendererMaterialsAndMesh,
                    linkedOutfits,
                    seenOutfitKeys,
                    TryAddExportable,
                    cancellationToken);
                break;

            case Texture2D:
            case Sprite:
                outfitsTitle = "Models / Outfits Using This Texture";
                if (resolvedObject is Sprite sprite && sprite.m_RD?.texture != null && !sprite.m_RD.texture.IsNull)
                {
                    if (sprite.m_RD.texture.TryGet(out var spriteTex) && spriteTex != null)
                    {
                        var texRef = BuildReferenceItemForObject(spriteTex, "Sprite Texture", AssetReferenceDirection.References);
                        if (texRef != null && seenTextureKeys.Add(texRef.AssetUniqueId))
                        {
                            TryAddExportable(texRef.AssetUniqueId, ClassIDType.Texture2D);
                            linkedTextures.Add(new VisualLinkedTextureItem
                            {
                                TextureReference = texRef,
                                TextureName = texRef.Name,
                                SlotLabel = "Sprite Texture",
                                OwnerMaterialName = sprite.m_Name ?? string.Empty,
                                ResolutionText = spriteTex.m_Width > 0 && spriteTex.m_Height > 0 ? $"{spriteTex.m_Width}×{spriteTex.m_Height}" : string.Empty,
                                LiveTexture = spriteTex
                            });
                        }
                    }
                }

                // 2-hop reverse discovery: Texture2D <- Material <- Renderer/Mesh/GameObject
                var referencingMaterials = baseSnapshot.ReferencedBy
                    .Where(r => r.AssetType == ClassIDType.Material)
                    .Take(MaxMaterialsForReverseLookup)
                    .ToList();

                for (int i = 0; i < referencingMaterials.Count && linkedOutfits.Count < MaxLinkedOutfitTargets; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var matRef = referencingMaterials[i];
                    TryAddExportable(matRef.AssetUniqueId, ClassIDType.Material);
                    var matObj = TryResolve(matRef) as Material;

                    // Hop 2: find who references this Material (via semantic cache + loaded files).
                    var hopContext = new AssetReferencesQueryContext
                    {
                        LoadedFiles = context?.LoadedFiles ?? Array.Empty<SerializedFile>(),
                        ProjectIndex = projectIndex,
                        SemanticCacheLoader = context?.SemanticCacheLoader,
                        MaxItemsPerDirection = 64
                    };
                    AssetItem matAnchor;
                    if (matObj != null)
                    {
                        matAnchor = new AssetItem(matObj);
                    }
                    else
                    {
                        var matHandle = !string.IsNullOrWhiteSpace(matRef.AssetUniqueId)
                            ? projectIndex?.GetHandle(matRef.AssetUniqueId)
                            : null;
                        matAnchor = matHandle != null
                            ? new AssetItem(matHandle)
                            : new AssetItem(new AssetHandle
                            {
                                UniqueID = matRef.AssetUniqueId,
                                PathID = matRef.PathId,
                                Name = matRef.Name,
                                Type = ClassIDType.Material
                            });
                    }
                    var hopSnapshot = AssetReferencesService.BuildReferences(matAnchor, matObj, hopContext, cancellationToken);
                    CollectReverseOutfitsFromReferences(
                        hopSnapshot.ReferencedBy,
                        viaMaterialName: !string.IsNullOrWhiteSpace(matRef.Name) ? matRef.Name : matObj?.m_Name,
                        TryResolve,
                        CollectRendererMaterialsAndMesh,
                        linkedOutfits,
                        seenOutfitKeys,
                        TryAddExportable,
                        cancellationToken);
                }
                break;

            case Mesh mesh:
                texturesTitle = "Model Materials & Textures";
                outfitsTitle = "Linked Objects & Materials";
                // Hop 1: find Renderers referencing this Mesh
                var meshRenderers = baseSnapshot.ReferencedBy
                    .Where(r => r.AssetType is ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshRenderer or ClassIDType.MeshFilter)
                    .Take(MaxRenderersToTraverse)
                    .ToList();

                for (int i = 0; i < meshRenderers.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var refObj = TryResolve(meshRenderers[i]);
                    if (refObj is Renderer r)
                    {
                        CollectRendererMaterialsAndMesh(r, viaMaterialName: null, addMeshAsOutfit: false);
                        if (r.m_GameObject != null && r.m_GameObject.TryGet(out var go) && go != null)
                        {
                            var goRef = BuildReferenceItemForObject(go, r.type.ToString(), AssetReferenceDirection.ReferencedBy);
                            if (goRef != null && seenOutfitKeys.Add(goRef.AssetUniqueId) && linkedOutfits.Count < MaxLinkedOutfitTargets)
                            {
                                linkedOutfits.Add(new VisualOutfitTargetItem
                                {
                                    TargetReference = goRef,
                                    DisplayName = goRef.Name,
                                    Subtitle = $"Owner object • {r.type}",
                                    BadgeText = "GameObject"
                                });
                            }
                        }
                    }
                    else if (refObj is MeshFilter mf && mf.m_GameObject != null && mf.m_GameObject.TryGet(out var go) && go != null)
                    {
                        foreach (var compPptr in go.m_Components ?? Array.Empty<PPtr<Component>>())
                        {
                            if (compPptr != null && compPptr.TryGet(out var comp) && comp is Renderer mr)
                            {
                                CollectRendererMaterialsAndMesh(mr, viaMaterialName: null, addMeshAsOutfit: false);
                            }
                        }

                        var goRef = BuildReferenceItemForObject(go, "MeshFilter", AssetReferenceDirection.ReferencedBy);
                        if (goRef != null && seenOutfitKeys.Add(goRef.AssetUniqueId) && linkedOutfits.Count < MaxLinkedOutfitTargets)
                        {
                            linkedOutfits.Add(new VisualOutfitTargetItem
                            {
                                TargetReference = goRef,
                                DisplayName = goRef.Name,
                                Subtitle = "Owner object • MeshFilter",
                                BadgeText = "GameObject"
                            });
                        }
                    }
                }

                // Also add any direct Material references already found in baseSnapshot
                for (int i = 0; i < baseSnapshot.References.Count && linkedTextures.Count < MaxLinkedTextureCards; i++)
                {
                    var item = baseSnapshot.References[i];
                    if (item.AssetType == ClassIDType.Material && TryResolve(item) is Material directMat)
                    {
                        CollectTexturesFromMaterial(directMat, item);
                    }
                }
                break;

            case GameObject go:
                texturesTitle = "Prefab / Object Textures";
                outfitsTitle = "Outfit & Mesh Parts";
                TraverseGameObjectHierarchy(go, CollectRendererMaterialsAndMesh, cancellationToken);
                break;

            case Renderer renderer:
                texturesTitle = "Renderer Materials & Textures";
                outfitsTitle = "Renderer Mesh";
                CollectRendererMaterialsAndMesh(renderer, viaMaterialName: null, addMeshAsOutfit: true);
                break;

            case Transform transform:
                texturesTitle = "Prefab / Object Textures";
                outfitsTitle = "Outfit & Mesh Parts";
                if (transform.m_GameObject != null && transform.m_GameObject.TryGet(out var transformGo) && transformGo != null)
                {
                    TraverseGameObjectHierarchy(transformGo, CollectRendererMaterialsAndMesh, cancellationToken);
                }
                break;

            default:
                // Fallback for any other asset: pull direct Texture2D references from baseSnapshot
                for (int i = 0; i < baseSnapshot.References.Count && linkedTextures.Count < MaxLinkedTextureCards; i++)
                {
                    var item = baseSnapshot.References[i];
                    if (item.AssetType == ClassIDType.Texture2D && seenTextureKeys.Add(item.AssetUniqueId))
                    {
                        TryAddExportable(item.AssetUniqueId, ClassIDType.Texture2D);
                        var tex = TryResolve(item) as Texture2D;
                        linkedTextures.Add(new VisualLinkedTextureItem
                        {
                            TextureReference = item,
                            TextureName = item.Name,
                            SlotLabel = string.IsNullOrWhiteSpace(item.Relation) ? "Texture" : item.Relation,
                            OwnerMaterialName = baseSnapshot.TargetName,
                            ResolutionText = tex != null && tex.m_Width > 0 && tex.m_Height > 0 ? $"{tex.m_Width}×{tex.m_Height}" : string.Empty,
                            LiveTexture = tex
                        });
                    }
                }
                break;
        }

        // Also include direct referenced textures / meshes / materials in exportable list if selected is a model/material
        if (targetType is ClassIDType.Material or ClassIDType.Mesh or ClassIDType.GameObject)
        {
            for (int i = 0; i < baseSnapshot.References.Count; i++)
            {
                var r = baseSnapshot.References[i];
                TryAddExportable(r.AssetUniqueId, r.AssetType);
            }
        }

        return new AssetVisualReferencesSnapshot
        {
            LinkedTextures = linkedTextures,
            LinkedOutfitTargets = linkedOutfits,
            ExportableLinkedUniqueIds = exportableIds.ToArray(),
            LinkedTexturesSectionTitle = texturesTitle,
            LinkedOutfitsSectionTitle = outfitsTitle
        };
    }

    /// <summary>
    /// Decodes a compact PNG thumbnail (max 64x64) for a Texture2D and disposes full-resolution SKBitmap immediately.
    /// </summary>
    public static (byte[]? PngBytes, string ResolutionText) DecodeThumbnailPng(
        Texture2D texture,
        int maxSide = DefaultThumbnailMaxSide,
        CancellationToken cancellationToken = default)
    {
        if (texture == null)
        {
            return (null, string.Empty);
        }

        cancellationToken.ThrowIfCancellationRequested();
        string resText = texture.m_Width > 0 && texture.m_Height > 0
            ? $"{texture.m_Width}×{texture.m_Height}"
            : string.Empty;

        if (texture.m_Width <= 0 || texture.m_Height <= 0)
        {
            return (null, resText);
        }

        try
        {
            using var full = texture.ConvertToImage(true);
            if (full == null || full.Width <= 0 || full.Height <= 0)
            {
                return (null, resText);
            }

            cancellationToken.ThrowIfCancellationRequested();

            int side = Math.Clamp(maxSide, 16, 128);
            int targetW;
            int targetH;
            if (full.Width <= side && full.Height <= side)
            {
                targetW = full.Width;
                targetH = full.Height;
            }
            else if (full.Width >= full.Height)
            {
                targetW = side;
                targetH = Math.Max(1, (int)Math.Round(full.Height * (double)side / full.Width));
            }
            else
            {
                targetH = side;
                targetW = Math.Max(1, (int)Math.Round(full.Width * (double)side / full.Height));
            }

            if (targetW == full.Width && targetH == full.Height)
            {
                using var img = SKImage.FromBitmap(full);
                using var data = img?.Encode(SKEncodedImageFormat.Png, 85);
                return (data?.ToArray(), resText);
            }

            var targetInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var resized = full.Resize(targetInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            if (resized == null)
            {
                return (null, resText);
            }

            using var resizedImg = SKImage.FromBitmap(resized);
            using var encoded = resizedImg?.Encode(SKEncodedImageFormat.Png, 85);
            return (encoded?.ToArray(), resText);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (null, resText);
        }
    }

    private static void TraverseGameObjectHierarchy(
        GameObject root,
        Action<Renderer, string?, bool> onRenderer,
        CancellationToken cancellationToken)
    {
        var queue = new Queue<GameObject>();
        var visited = new HashSet<GameObject>();
        queue.Enqueue(root);
        visited.Add(root);
        int rendererCount = 0;

        while (queue.Count > 0 && rendererCount < MaxRenderersToTraverse)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            Transform? transform = null;
            if (current.m_Components != null)
            {
                for (int i = 0; i < current.m_Components.Length; i++)
                {
                    var compPptr = current.m_Components[i];
                    if (compPptr == null || compPptr.IsNull || !compPptr.TryGet(out var comp) || comp == null)
                    {
                        continue;
                    }

                    if (comp is Renderer renderer)
                    {
                        rendererCount++;
                        onRenderer(renderer, null, true);
                        if (rendererCount >= MaxRenderersToTraverse)
                        {
                            break;
                        }
                    }
                    else if (comp is Transform tr)
                    {
                        transform = tr;
                    }
                }
            }

            if (transform?.m_Children != null && visited.Count < MaxRenderersToTraverse * 4)
            {
                for (int i = 0; i < transform.m_Children.Length; i++)
                {
                    var childTrPptr = transform.m_Children[i];
                    if (childTrPptr != null
                        && !childTrPptr.IsNull
                        && childTrPptr.TryGet(out var childTr)
                        && childTr?.m_GameObject != null
                        && childTr.m_GameObject.TryGet(out var childGo)
                        && childGo != null
                        && visited.Add(childGo))
                    {
                        queue.Enqueue(childGo);
                    }
                }
            }
        }
    }

    private static void CollectReverseOutfitsFromReferences(
        IReadOnlyList<AssetReferenceItem> referencedBy,
        string? viaMaterialName,
        Func<AssetReferenceItem, AssetStudio.Object?> tryResolve,
        Action<Renderer, string?, bool> onRenderer,
        List<VisualOutfitTargetItem> outfits,
        HashSet<string> seenOutfitKeys,
        Action<string?, ClassIDType> tryAddExportable,
        CancellationToken cancellationToken)
    {
        // Pass 1: resolve Renderers first so discovered Meshes carry rich GameObject + Material context.
        for (int i = 0; i < referencedBy.Count && outfits.Count < MaxLinkedOutfitTargets; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = referencedBy[i];
            if (item.AssetType is ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshRenderer
                && tryResolve(item) is Renderer renderer)
            {
                onRenderer(renderer, viaMaterialName, true);
            }
        }

        // Pass 2: fallback for direct Mesh/GameObject/unresolved Renderer references (e.g. SQLite lazy cache).
        for (int i = 0; i < referencedBy.Count && outfits.Count < MaxLinkedOutfitTargets; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = referencedBy[i];
            if (item.AssetType is ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshRenderer
                && tryResolve(item) is Renderer)
            {
                continue;
            }

            if (item.AssetType is ClassIDType.Mesh or ClassIDType.GameObject or ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshRenderer)
            {
                if (!string.IsNullOrWhiteSpace(item.AssetUniqueId) && seenOutfitKeys.Add(item.AssetUniqueId))
                {
                    tryAddExportable(item.AssetUniqueId, item.AssetType);
                    string subtitle = !string.IsNullOrWhiteSpace(viaMaterialName)
                        ? $"Via Material '{viaMaterialName}' • {item.TypeName}"
                        : item.DetailLine;
                    outfits.Add(new VisualOutfitTargetItem
                    {
                        TargetReference = item,
                        DisplayName = item.Name,
                        Subtitle = subtitle,
                        BadgeText = string.IsNullOrWhiteSpace(item.TypeName) ? item.AssetType.ToString() : item.TypeName
                    });
                }
            }
        }
    }

    private static Mesh? ResolveMeshFromRenderer(Renderer renderer, GameObject? ownerGo)
    {
        if (renderer is SkinnedMeshRenderer smr && smr.m_Mesh != null && !smr.m_Mesh.IsNull)
        {
            if (smr.m_Mesh.TryGet(out var skinnedMesh) && skinnedMesh != null)
            {
                return skinnedMesh;
            }
        }

        if (ownerGo?.m_Components != null)
        {
            for (int i = 0; i < ownerGo.m_Components.Length; i++)
            {
                var compPptr = ownerGo.m_Components[i];
                if (compPptr != null
                    && !compPptr.IsNull
                    && compPptr.TryGet(out var comp)
                    && comp is MeshFilter mf
                    && mf.m_Mesh != null
                    && !mf.m_Mesh.IsNull
                    && mf.m_Mesh.TryGet(out var filterMesh)
                    && filterMesh != null)
                {
                    return filterMesh;
                }
            }
        }

        return null;
    }

    private static string ResolveSlotDisplayLabel(ShaderPropertyMetadata? meta, string? rawPropertyName)
    {
        if (string.IsNullOrWhiteSpace(rawPropertyName))
        {
            return "Texture";
        }

        if (meta != null && meta.TryGetDescriptor(rawPropertyName, out var desc) && desc != null)
        {
            var label = !string.IsNullOrWhiteSpace(desc.Description) ? desc.Description.Trim() : desc.DisplayLabel;
            if (!string.IsNullOrWhiteSpace(label))
            {
                return label;
            }
        }

        return rawPropertyName.Trim();
    }

    private static AssetStudio.Object? TryFindInLoadedFiles(
        IReadOnlyList<SerializedFile>? loadedFiles,
        AssetReferenceItem reference)
    {
        if (loadedFiles == null || loadedFiles.Count == 0 || reference.PathId == 0)
        {
            return null;
        }

        for (int f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file == null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(reference.SerializedFileName)
                && !string.Equals(file.fileName, reference.SerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (file.ObjectsDic != null && file.ObjectsDic.TryGetValue(reference.PathId, out var obj))
            {
                return obj;
            }
        }

        return null;
    }

    private static AssetReferenceItem? BuildReferenceItemForObject(
        AssetStudio.Object obj,
        string relation,
        AssetReferenceDirection direction)
    {
        if (obj == null)
        {
            return null;
        }

        string uid = obj.assetsFile != null
            ? AssetHandle.BuildUniqueID(obj.assetsFile, obj.m_PathID)
            : $"runtime:{obj.type}:{obj.m_PathID.ToString(CultureInfo.InvariantCulture)}";
        string name = obj switch
        {
            NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
            GameObject go when !string.IsNullOrWhiteSpace(go.m_Name) => go.m_Name,
            _ => $"{obj.type} #{obj.m_PathID}"
        };

        return new AssetReferenceItem
        {
            AssetUniqueId = uid,
            Name = name,
            AssetType = obj.type,
            TypeName = AssetItem.GetCachedTypeString(obj.type),
            Relation = relation,
            PathId = obj.m_PathID,
            SerializedFileName = obj.assetsFile?.fileName ?? string.Empty,
            Direction = direction
        };
    }

    private static AssetReferenceItem? BuildReferenceItemForPPtr(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        AssetStudio.Object? resolvedObj,
        string relation,
        ClassIDType fallbackType,
        ProjectIndex? projectIndex)
    {
        if (resolvedObj != null)
        {
            return BuildReferenceItemForObject(resolvedObj, relation, AssetReferenceDirection.References);
        }

        if (pathId == 0)
        {
            return null;
        }

        SerializedFile? targetFile = null;
        string targetFileName = string.Empty;
        if (sourceFile != null)
        {
            if (fileId == 0)
            {
                targetFile = sourceFile;
                targetFileName = sourceFile.fileName ?? string.Empty;
            }
            else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
            {
                targetFileName = sourceFile.m_Externals[fileId - 1].fileName ?? string.Empty;
            }
        }

        string uid = targetFile != null
            ? AssetHandle.BuildUniqueID(targetFile, pathId)
            : (!string.IsNullOrEmpty(targetFileName) ? $"{targetFileName}:{pathId}" : string.Empty);

        string name = $"{fallbackType} #{pathId}";
        ClassIDType resolvedType = fallbackType;
        if (!string.IsNullOrEmpty(uid) && projectIndex != null)
        {
            var handle = projectIndex.GetHandle(uid);
            if (handle != null)
            {
                if (!string.IsNullOrWhiteSpace(handle.Name))
                {
                    name = handle.Name;
                }

                resolvedType = handle.Type;
            }
        }

        return new AssetReferenceItem
        {
            AssetUniqueId = uid,
            Name = name,
            AssetType = resolvedType,
            TypeName = AssetItem.GetCachedTypeString(resolvedType),
            Relation = relation,
            PathId = pathId,
            SerializedFileName = targetFileName,
            Direction = AssetReferenceDirection.References
        };
    }
}
