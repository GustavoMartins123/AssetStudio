#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal sealed partial class MeshPreviewMaterialResolver
{
    private const string PreserveAlphaDedupSuffix = "\u001falpha";

    private static readonly HashSet<ClassIDType> MaterialOnlyReferenceType = new()
    {
        ClassIDType.Material
    };

    private static readonly string[] EyeScleraSlotNames =
    {
        "_BaseEyeWhiteMap",
        "_EyeWhiteMap",
        "_EyeWhiteTex",
        "_ScleraMap"
    };

    private static readonly string[] EyeOverlaySlotNames =
    {
        "_BaseEyePupilMap",
        "_EyePupilMap",
        "_PupilMap",
        "_BaseEyeHighlightMap",
        "_EyeHighlightMap"
    };

    private readonly IMeshPreviewServices _services;

    public MeshPreviewMaterialResolver(IMeshPreviewServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    private IMeshPreviewHost Host => _services.Host;

    public static bool IsTransparentOrDecalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains("Decal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Cutout", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDecalMeshOrObjectName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name)
            && name.Contains("Decal", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null)
    {
        if (material == null)
        {
            return IsTransparentOrDecalName(shaderName);
        }

        if (IsDecalMeshOrObjectName(material.m_Name) || IsTransparentOrDecalName(shaderName))
        {
            return true;
        }

        if (material.m_Shader != null
            && !material.m_Shader.IsNull
            && material.m_Shader.TryGet(out var loadedShader)
            && loadedShader != null)
        {
            var resolvedShaderName = loadedShader.m_ParsedForm?.m_Name ?? loadedShader.m_Name;
            if (IsTransparentOrDecalName(resolvedShaderName))
            {
                return true;
            }
        }

        // Only true Transparent / Overlay queues (>= 2900), never AlphaTest / Cutout (2450)
        // whose diffuse alpha channel often stores specular/rim/outline masks on character shaders.
        if (material.m_CustomRenderQueue >= 2900)
        {
            return true;
        }

        if (material.stringTagMap != null)
        {
            foreach (var tag in material.stringTagMap)
            {
                if (string.Equals(tag.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(tag.Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (string.Equals(tag.Value, "Opaque", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(tag.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
                else if (string.Equals(tag.Key, "Queue", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(tag.Value)
                    && (tag.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                        || tag.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        var props = material.m_SavedProperties;
        if (props != null)
        {
            bool isTransparentSurface = TryGetMaterialNumericProperty(props, "_Surface", out var surface) && surface >= 0.5f;
            bool hasTransparentKeyword = material.m_ValidKeywords != null
                && material.m_ValidKeywords.Any(k => !string.IsNullOrWhiteSpace(k)
                    && (k.Contains("_SURFACE_TYPE_TRANSPARENT", StringComparison.OrdinalIgnoreCase)
                        || k.Contains("_ALPHABLEND_ON", StringComparison.OrdinalIgnoreCase)));
            bool zWriteOff = TryGetMaterialNumericProperty(props, "_ZWrite", out var zWrite) && Math.Abs(zWrite) < 0.001f;

            if ((isTransparentSurface || hasTransparentKeyword) && zWriteOff)
            {
                return true;
            }
        }

        return false;
    }

    public static bool ShouldPreserveResolvedSlotTextureAlpha(
        ResolvedMeshSubMeshMaterial? slot,
        string? meshName = null,
        string? gameObjectName = null,
        string? shaderName = null,
        Material? loadedMaterial = null)
    {
        if (loadedMaterial != null)
        {
            return IsDecalMeshOrObjectName(meshName)
                || IsDecalMeshOrObjectName(gameObjectName)
                || ShouldPreserveMaterialTextureAlpha(loadedMaterial, shaderName);
        }

        if (IsDecalMeshOrObjectName(meshName) || IsDecalMeshOrObjectName(gameObjectName))
        {
            return true;
        }

        if (slot == null)
        {
            return IsTransparentOrDecalName(shaderName);
        }

        if (IsDecalMeshOrObjectName(slot.MaterialName) || IsTransparentOrDecalName(shaderName))
        {
            return true;
        }

        return false;
    }

    public bool ShouldPreserveResolvedSlotTextureAlphaForPreview(
        ResolvedMeshSubMeshMaterial? slot,
        string? meshName = null,
        string? gameObjectName = null)
    {
        Material? loadedMat = null;
        string? shaderName = null;
        if (slot != null && !string.IsNullOrWhiteSpace(slot.MaterialAssetId))
        {
            var handle = Host.AssetsManager.ProjectIndex?.GetHandle(slot.MaterialAssetId);
            loadedMat = handle?.RealObject as Material;
            var scanResult = Host.CurrentScanResult;
            if (loadedMat == null && scanResult != null)
            {
                var folderPath = Host.GetCurrentCacheFolderPath();
                if (!string.IsNullOrWhiteSpace(folderPath))
                {
                    var signature = Host.SqliteCache.GetFolderSignature(scanResult);
                    shaderName = Host.SqliteCache.LoadMaterialCacheEntry(folderPath, signature, slot.MaterialAssetId)?.ShaderName;
                }
            }
        }

        return ShouldPreserveResolvedSlotTextureAlpha(slot, meshName, gameObjectName, shaderName, loadedMat);
    }

    private static bool TryGetMaterialNumericProperty(UnityPropertySheet props, string propertyName, out float value)
    {
        if (props.m_Floats != null)
        {
            foreach (var pair in props.m_Floats)
            {
                if (string.Equals(pair.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }
        }

        if (props.m_Ints != null)
        {
            foreach (var pair in props.m_Ints)
            {
                if (string.Equals(pair.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }
        }

        value = 0f;
        return false;
    }

    public static void BuildSubMeshTextureDeduplicationPlan(
        int slotCount,
        IReadOnlyList<string?> subMeshTextureKeys,
        out List<string> uniqueKeys,
        out int[] subMeshToUniqueIndex)
    {
        uniqueKeys = new List<string>();
        var safeCount = Math.Max(0, slotCount);
        subMeshToUniqueIndex = new int[safeCount];
        Array.Fill(subMeshToUniqueIndex, -1);

        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < safeCount; i++)
        {
            var key = i < subMeshTextureKeys.Count ? subMeshTextureKeys[i] : null;
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!keyToIndex.TryGetValue(key, out var uniqueIdx))
            {
                uniqueIdx = uniqueKeys.Count;
                uniqueKeys.Add(key);
                keyToIndex[key] = uniqueIdx;
            }

            subMeshToUniqueIndex[i] = uniqueIdx;
        }
    }

    public List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererAssetId = null)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || mesh.assetsFile == null || scanResult == null)
        {
            return new List<ResolvedMeshSubMeshMaterial>();
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return new List<ResolvedMeshSubMeshMaterial>();
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        if (string.IsNullOrWhiteSpace(meshAssetId))
        {
            return new List<ResolvedMeshSubMeshMaterial>();
        }

        // Read directly via WAL without blocking on full connections_completed so lazy_backfill and partial caches work immediately.
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        if (!string.IsNullOrWhiteSpace(rendererAssetId)
            && !string.IsNullOrWhiteSpace(mesh.assetsFile.fileName)
            && !rendererAssetId.StartsWith(mesh.assetsFile.fileName + "#", StringComparison.OrdinalIgnoreCase))
        {
            var crossBundleRendererSlots = TryBuildResolvedSlotsFromRendererHandleForPreview(
                meshAssetId,
                rendererAssetId,
                folderPath,
                signature);
            if (crossBundleRendererSlots.Count > 0)
            {
                return EnrichResolvedMeshMaterialsForPreview(crossBundleRendererSlots, folderPath, signature);
            }
        }

        var slots = Host.SqliteCache.LoadResolvedMeshMaterials(folderPath, signature, meshAssetId, rendererAssetId);
        if (slots.Count == 0 && !string.IsNullOrWhiteSpace(rendererAssetId))
        {
            slots = TryBuildResolvedSlotsFromRendererHandleForPreview(
                meshAssetId,
                rendererAssetId,
                folderPath,
                signature);
        }

        if (slots.Count == 0)
        {
            return slots;
        }

        return EnrichResolvedMeshMaterialsForPreview(slots, folderPath, signature);
    }

    private List<ResolvedMeshSubMeshMaterial> TryBuildResolvedSlotsFromRendererHandleForPreview(
        string meshAssetId,
        string rendererAssetId,
        string folderPath,
        string signature)
    {
        var result = new List<ResolvedMeshSubMeshMaterial>();
        var rHandle = Host.AssetsManager.ProjectIndex?.GetHandle(rendererAssetId);
        var renderer = (rHandle?.RealObject ?? (rHandle != null ? Host.ResolveSemanticRelationHandleForPreview(rHandle) : null)) as Renderer;
        if (renderer?.m_Materials == null || renderer.m_Materials.Length == 0)
        {
            return result;
        }

        var rendererType = renderer is SkinnedMeshRenderer ? "SkinnedMeshRenderer" : "MeshRenderer";
        for (int subIdx = 0; subIdx < renderer.m_Materials.Length; subIdx++)
        {
            var matPtr = renderer.m_Materials[subIdx];
            if (matPtr == null || matPtr.IsNull)
            {
                continue;
            }

            var matHandle = FindMaterialHandleForPPtr(renderer, matPtr);
            var matAssetId = matHandle?.UniqueID;
            if (string.IsNullOrWhiteSpace(matAssetId))
            {
                continue;
            }

            var cachedMat = Host.SqliteCache.LoadMaterialCacheEntry(folderPath, signature, matAssetId);
            if (cachedMat != null)
            {
                result.Add(new ResolvedMeshSubMeshMaterial(
                    meshAssetId,
                    subIdx,
                    matAssetId,
                    rendererAssetId,
                    rendererType,
                    !string.IsNullOrWhiteSpace(cachedMat.MaterialName) ? cachedMat.MaterialName : (matHandle?.Name ?? string.Empty),
                    cachedMat.MainTextureAssetId ?? string.Empty,
                    cachedMat.MainTextureSlotName ?? string.Empty,
                    cachedMat.BaseColorR,
                    cachedMat.BaseColorG,
                    cachedMat.BaseColorB,
                    cachedMat.BaseColorA,
                    "cross_bundle_renderer_cache"));
            }
            else
            {
                result.Add(new ResolvedMeshSubMeshMaterial(
                    meshAssetId,
                    subIdx,
                    matAssetId,
                    rendererAssetId,
                    rendererType,
                    matHandle?.Name ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    1f,
                    1f,
                    1f,
                    1f,
                    "cross_bundle_renderer_handle"));
            }
        }

        return result;
    }

    private List<ResolvedMeshSubMeshMaterial> EnrichResolvedMeshMaterialsForPreview(
        List<ResolvedMeshSubMeshMaterial> slots,
        string folderPath,
        string signature)
    {
        if (slots.Count == 0)
        {
            return slots;
        }

        var resolvedMaterialCache = new Dictionary<string, Material?>(StringComparer.Ordinal);
        var enrichedFileNames = new List<string?>();
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (string.IsNullOrWhiteSpace(slot.MaterialAssetId))
            {
                continue;
            }

            bool missingTexture = string.IsNullOrWhiteSpace(slot.MainTextureAssetId);
            bool hasNonDiffuseCachedSlot = !string.IsNullOrWhiteSpace(slot.MainTextureSlotName)
                && MaterialPreviewBuilder.IsNonDiffuseTextureSlot(slot.MainTextureSlotName);
            if (!missingTexture && !hasNonDiffuseCachedSlot)
            {
                continue;
            }

            if (missingTexture && !hasNonDiffuseCachedSlot)
            {
                var cachedMatEntry = Host.SqliteCache.LoadMaterialCacheEntry(folderPath, signature, slot.MaterialAssetId);
                if (cachedMatEntry != null
                    && cachedMatEntry.TextureSlotCount == 0
                    && !string.IsNullOrWhiteSpace(slot.MaterialName))
                {
                    continue;
                }
            }

            if (!resolvedMaterialCache.TryGetValue(slot.MaterialAssetId, out var material))
            {
                var matHandle = ResolveMaterialHandleByAssetIdForPreview(slot.MaterialAssetId);
                material = matHandle != null ? Host.ResolveSemanticRelationHandleForPreview(matHandle) as Material : null;
                resolvedMaterialCache[slot.MaterialAssetId] = material;
            }

            if (material == null)
            {
                continue;
            }

            enrichedFileNames.Add(material.assetsFile?.fileName);
            IndexMaterialTextures(material);
            var mainTex = FindTextureForMaterial(material);
            enrichedFileNames.Add(mainTex?.assetsFile?.fileName);
            var mainTexId = mainTex != null ? MeshPreviewGeometryHelpers.GetPreviewObjectKey(mainTex) : string.Empty;
            var displayMat = ResolveMaterialForPreview(material) ?? material;
            var chosenSlotName = MaterialPreviewBuilder.SelectMainTextureSlotName(displayMat) ?? slot.MainTextureSlotName;
            var matName = !string.IsNullOrWhiteSpace(material.m_Name) ? material.m_Name : slot.MaterialName;
            var baseColor = GetMeshMaterialBaseColor(material);

            slots[i] = new ResolvedMeshSubMeshMaterial(
                slot.MeshAssetId,
                slot.SubMeshIndex,
                slot.MaterialAssetId,
                slot.RendererAssetId,
                slot.RendererType,
                matName,
                mainTexId,
                chosenSlotName,
                baseColor.X,
                baseColor.Y,
                baseColor.Z,
                baseColor.W,
                "on_demand_preview");
        }

        if (enrichedFileNames.Count > 0)
        {
            _services.Coordinator.AddActivePreviewDependencyFiles(enrichedFileNames);
        }

        return slots.Any(s => !string.IsNullOrWhiteSpace(s.MaterialAssetId))
            ? slots
            : new List<ResolvedMeshSubMeshMaterial>();
    }

    public TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(
        string textureAssetId,
        int maxDimension,
        bool forceNormalMapUnpack = false) =>
        ProjectLoadingService.TryLoadCachedTexturePreviewThumbnailByAssetId(
            Host.SqliteCache,
            Host.GetCurrentCacheFolderPath(),
            Host.CurrentScanResult,
            textureAssetId,
            maxDimension,
            Host.TexturePreviewThumbnailAlgorithmVersion,
            forceNormalMapUnpack);

    public TexturePreviewImageResult? LoadTexturePreviewThumbnail(
        Texture2D texture,
        int maxDimension,
        bool forceNormalMapUnpack = false) =>
        ProjectLoadingService.LoadTexturePreviewThumbnail(
            Host.SqliteCache,
            Host.GetCurrentCacheFolderPath(),
            Host.CurrentScanResult,
            texture,
            maxDimension,
            Host.TexturePreviewThumbnailAlgorithmVersion,
            LimitPreviewImage,
            forceNormalMapUnpack);

    private static bool LimitPreviewImage(ref SkiaSharp.SKBitmap image, int maxDimension)
    {
        var maxSide = Math.Max(image.Width, image.Height);
        if (maxSide <= maxDimension)
        {
            return false;
        }

        var scale = maxDimension / (float)maxSide;
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        var resizedInfo = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul);
        var resized = image.Resize(resizedInfo, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
        if (resized == null)
        {
            return false;
        }

        image.Dispose();
        image = resized;
        return true;
    }

    public static byte[]? ConvertScene3DPreviewImageToRgbaBytes(
        TexturePreviewImageResult? previewImage,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = true)
    {
        return ConvertPreviewBitmapToRgbaBytes(previewImage?.Image, out width, out height, preserveAlpha, preserveRawAlpha: preserveRawAlpha);
    }

    public static byte[]? ConvertScene3DPreviewBitmapToRgbaBytes(
        SkiaSharp.SKBitmap? image,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = true)
    {
        return ConvertPreviewBitmapToRgbaBytes(image, out width, out height, preserveAlpha, preserveRawAlpha: preserveRawAlpha);
    }

    public static byte[]? ConvertPreviewImageToRgbaBytes(
        TexturePreviewImageResult? previewImage,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = false)
    {
        return ConvertPreviewBitmapToRgbaBytes(previewImage?.Image, out width, out height, preserveAlpha, preserveRawAlpha);
    }

    public static byte[]? ConvertPreviewBitmapToRgbaBytes(
        SkiaSharp.SKBitmap? image,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = false)
    {
        width = 0;
        height = 0;
        if (image == null || image.Width <= 0 || image.Height <= 0)
        {
            return null;
        }

        width = image.Width;
        height = image.Height;
        var rgba = new byte[width * height * 4];
        image.CopyBgraPixelsTo(rgba);
        ConvertBgraToPreviewRgbaInPlace(
            rgba,
            preserveAlpha,
            unpremultiplyAlpha: image.AlphaType == SkiaSharp.SKAlphaType.Premul,
            preserveRawAlpha: preserveRawAlpha);
        return rgba;
    }

    public static void ConvertBgraToPreviewRgbaInPlace(
        byte[] rgba,
        bool preserveAlpha,
        bool unpremultiplyAlpha = false,
        bool preserveRawAlpha = false)
    {
        if (rgba == null || rgba.Length < 4)
        {
            return;
        }

        bool keepAlpha = preserveAlpha || preserveRawAlpha;
        byte maxAlpha = 0;
        for (int p = 0; p + 3 < rgba.Length; p += 4)
        {
            byte b = rgba[p];
            byte g = rgba[p + 1];
            byte r = rgba[p + 2];
            byte a = rgba[p + 3];
            if (unpremultiplyAlpha && a > 0 && a < byte.MaxValue)
            {
                int half = a / 2;
                r = (byte)Math.Min(255, (r * 255 + half) / a);
                g = (byte)Math.Min(255, (g * 255 + half) / a);
                b = (byte)Math.Min(255, (b * 255 + half) / a);
            }

            rgba[p] = r;
            rgba[p + 1] = g;
            rgba[p + 2] = b;
            if (keepAlpha)
            {
                if (a > maxAlpha)
                {
                    maxAlpha = a;
                }
            }
            else
            {
                rgba[p + 3] = byte.MaxValue;
            }
        }

        if (keepAlpha && maxAlpha == 0)
        {
            for (int p = 3; p < rgba.Length; p += 4)
            {
                rgba[p] = byte.MaxValue;
            }
        }
    }

    public static void CompositeEyeIrisOverScleraInPlace(
        byte[] irisRgba,
        int irisWidth,
        int irisHeight,
        byte[]? scleraBgra = null,
        int scleraWidth = 0,
        int scleraHeight = 0)
    {
        if (irisRgba == null || irisWidth <= 0 || irisHeight <= 0 || irisRgba.Length < irisWidth * irisHeight * 4)
        {
            return;
        }

        const byte DefaultScleraR = 236;
        const byte DefaultScleraG = 218;
        const byte DefaultScleraB = 214;

        bool hasScleraMap = scleraBgra != null
            && scleraWidth > 0
            && scleraHeight > 0
            && scleraBgra.Length >= scleraWidth * scleraHeight * 4;
        bool sameSize = hasScleraMap && irisWidth == scleraWidth && irisHeight == scleraHeight;

        for (int y = 0; y < irisHeight; y++)
        {
            int dstRow = y * irisWidth * 4;
            int srcRow = 0;
            if (hasScleraMap)
            {
                int sy = sameSize ? y : Math.Min(scleraHeight - 1, (int)((long)y * scleraHeight / irisHeight));
                srcRow = sy * scleraWidth * 4;
            }

            for (int x = 0; x < irisWidth; x++)
            {
                int dp = dstRow + x * 4;
                byte ia = irisRgba[dp + 3];
                if (ia == byte.MaxValue)
                {
                    continue;
                }

                byte wr = DefaultScleraR;
                byte wg = DefaultScleraG;
                byte wb = DefaultScleraB;
                if (hasScleraMap)
                {
                    int sx = sameSize ? x : Math.Min(scleraWidth - 1, (int)((long)x * scleraWidth / irisWidth));
                    int sp = srcRow + sx * 4;
                    wb = scleraBgra![sp];
                    wg = scleraBgra[sp + 1];
                    wr = scleraBgra[sp + 2];
                }

                if (ia == 0)
                {
                    irisRgba[dp] = wr;
                    irisRgba[dp + 1] = wg;
                    irisRgba[dp + 2] = wb;
                }
                else
                {
                    int invA = 255 - ia;
                    irisRgba[dp] = (byte)((irisRgba[dp] * ia + wr * invA + 127) / 255);
                    irisRgba[dp + 1] = (byte)((irisRgba[dp + 1] * ia + wg * invA + 127) / 255);
                    irisRgba[dp + 2] = (byte)((irisRgba[dp + 2] * ia + wb * invA + 127) / 255);
                }

                irisRgba[dp + 3] = byte.MaxValue;
            }
        }
    }

    public static void CompositeBgraOverlayOntoRgbaInPlace(
        byte[] dstRgba,
        int dstWidth,
        int dstHeight,
        byte[] overlayBgra,
        int ovWidth,
        int ovHeight,
        bool overlayIsPremul = false)
    {
        if (dstRgba == null || overlayBgra == null || dstWidth <= 0 || dstHeight <= 0 || ovWidth <= 0 || ovHeight <= 0)
        {
            return;
        }

        if (dstRgba.Length < dstWidth * dstHeight * 4 || overlayBgra.Length < ovWidth * ovHeight * 4)
        {
            return;
        }

        bool sameSize = dstWidth == ovWidth && dstHeight == ovHeight;
        for (int y = 0; y < dstHeight; y++)
        {
            int sy = sameSize ? y : Math.Min(ovHeight - 1, (int)((long)y * ovHeight / dstHeight));
            int dstRow = y * dstWidth * 4;
            int srcRow = sy * ovWidth * 4;
            for (int x = 0; x < dstWidth; x++)
            {
                int sx = sameSize ? x : Math.Min(ovWidth - 1, (int)((long)x * ovWidth / dstWidth));
                int sp = srcRow + sx * 4;
                byte sa = overlayBgra[sp + 3];
                if (sa == 0)
                {
                    continue;
                }

                int dp = dstRow + x * 4;
                byte sr = overlayBgra[sp + 2];
                byte sg = overlayBgra[sp + 1];
                byte sb = overlayBgra[sp];
                if (sa == 255)
                {
                    dstRgba[dp] = sr;
                    dstRgba[dp + 1] = sg;
                    dstRgba[dp + 2] = sb;
                }
                else if (overlayIsPremul)
                {
                    int invA = 255 - sa;
                    dstRgba[dp] = (byte)Math.Min(255, sr + (dstRgba[dp] * invA + 127) / 255);
                    dstRgba[dp + 1] = (byte)Math.Min(255, sg + (dstRgba[dp + 1] * invA + 127) / 255);
                    dstRgba[dp + 2] = (byte)Math.Min(255, sb + (dstRgba[dp + 2] * invA + 127) / 255);
                }
                else
                {
                    int invA = 255 - sa;
                    dstRgba[dp] = (byte)((sr * sa + dstRgba[dp] * invA + 127) / 255);
                    dstRgba[dp + 1] = (byte)((sg * sa + dstRgba[dp + 1] * invA + 127) / 255);
                    dstRgba[dp + 2] = (byte)((sb * sa + dstRgba[dp + 2] * invA + 127) / 255);
                }

                dstRgba[dp + 3] = byte.MaxValue;
            }
        }
    }

    private static string? BuildPreviewTextureDedupKey(string? texKey, bool preserveAlpha, string? eyeMaterialKey = null)
    {
        if (string.IsNullOrWhiteSpace(texKey))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(eyeMaterialKey))
        {
            return $"{texKey}\u001feye:{eyeMaterialKey}";
        }

        return preserveAlpha ? texKey + PreserveAlphaDedupSuffix : texKey;
    }

    public static bool IsEyeIrisSlotName(string? slotName)
    {
        return !string.IsNullOrWhiteSpace(slotName)
            && (string.Equals(slotName, "_BaseEyeIrisMap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_EyeIrisMap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_IrisMap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(slotName, "_IrisTex", StringComparison.OrdinalIgnoreCase));
    }

    private void TryApplyMultiLayerEyeOverlaysForPreview(
        Material? material,
        string? baseTextureAssetId,
        byte[] baseRgba,
        int baseWidth,
        int baseHeight,
        HashSet<string> seenFileNames,
        List<string> loadedTextureFileNames)
    {
        if (baseRgba == null || baseWidth <= 0 || baseHeight <= 0)
        {
            return;
        }

        if (material == null)
        {
            CompositeEyeIrisOverScleraInPlace(baseRgba, baseWidth, baseHeight);
            return;
        }

        var displayMat = ResolveMaterialForPreview(material) ?? material;
        var texEnvs = displayMat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null || texEnvs.Length == 0)
        {
            CompositeEyeIrisOverScleraInPlace(baseRgba, baseWidth, baseHeight);
            return;
        }

        var appliedTextureIds = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(baseTextureAssetId))
        {
            appliedTextureIds.Add(baseTextureAssetId);
        }

        // First composite the iris texture over the eye-white (sclera) base layer so transparent regions
        // surrounding the iris disc never render as dark background or premultiplied black rectangles.
        TryLoadEyeScleraBgra(
            displayMat,
            texEnvs,
            appliedTextureIds,
            seenFileNames,
            loadedTextureFileNames,
            out var scleraBgra,
            out var scleraWidth,
            out var scleraHeight);
        CompositeEyeIrisOverScleraInPlace(baseRgba, baseWidth, baseHeight, scleraBgra, scleraWidth, scleraHeight);

        // Next composite pupil then specular highlight layers over the opaque sclera+iris base.
        ApplyEyePupilAndHighlightOverlays(
            displayMat,
            texEnvs,
            baseRgba,
            baseWidth,
            baseHeight,
            appliedTextureIds,
            seenFileNames,
            loadedTextureFileNames);
    }

    private static UnityTexEnv? FindEyeTexEnv(KeyValuePair<string, UnityTexEnv>[] envs, string slotName)
    {
        for (int i = 0; i < envs.Length; i++)
        {
            if (string.Equals(envs[i].Key, slotName, StringComparison.OrdinalIgnoreCase)
                && envs[i].Value?.m_Texture != null
                && !envs[i].Value.m_Texture.IsNull)
            {
                return envs[i].Value;
            }
        }

        return null;
    }

    private void TryLoadEyeScleraBgra(
        Material displayMat,
        KeyValuePair<string, UnityTexEnv>[] texEnvs,
        HashSet<string> appliedTextureIds,
        HashSet<string> seenFileNames,
        List<string> loadedTextureFileNames,
        out byte[]? scleraBgra,
        out int scleraWidth,
        out int scleraHeight)
    {
        scleraBgra = null;
        scleraWidth = 0;
        scleraHeight = 0;

        foreach (var scleraSlot in EyeScleraSlotNames)
        {
            var scleraEnv = FindEyeTexEnv(texEnvs, scleraSlot);
            if (scleraEnv == null)
            {
                continue;
            }

            try
            {
                var scleraTex = ResolveTexturePPtrForPreview(displayMat, scleraEnv.m_Texture);
                if (scleraTex == null)
                {
                    continue;
                }

                var scleraKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(scleraTex);
                if (!string.IsNullOrWhiteSpace(scleraKey) && !appliedTextureIds.Add(scleraKey))
                {
                    continue;
                }

                var fileName = scleraTex.assetsFile?.fileName;
                if (!string.IsNullOrWhiteSpace(fileName) && seenFileNames.Add(fileName))
                {
                    loadedTextureFileNames.Add(fileName);
                }

                using var scleraImg = LoadTexturePreviewThumbnail(scleraTex, Host.MaxCachedPreviewTextureDimension);
                var scleraBmp = scleraImg?.Image;
                if (scleraBmp != null && scleraBmp.Width > 0 && scleraBmp.Height > 0)
                {
                    scleraWidth = scleraBmp.Width;
                    scleraHeight = scleraBmp.Height;
                    scleraBgra = new byte[scleraWidth * scleraHeight * 4];
                    scleraBmp.CopyBgraPixelsTo(scleraBgra);
                    return;
                }
            }
            catch
            {
            }
        }
    }

    private void ApplyEyePupilAndHighlightOverlays(
        Material displayMat,
        KeyValuePair<string, UnityTexEnv>[] texEnvs,
        byte[] baseRgba,
        int baseWidth,
        int baseHeight,
        HashSet<string> appliedTextureIds,
        HashSet<string> seenFileNames,
        List<string> loadedTextureFileNames)
    {
        foreach (var overlaySlot in EyeOverlaySlotNames)
        {
            var texEnv = FindEyeTexEnv(texEnvs, overlaySlot);
            if (texEnv == null)
            {
                continue;
            }

            try
            {
                var overlayTex = ResolveTexturePPtrForPreview(displayMat, texEnv.m_Texture);
                if (overlayTex == null)
                {
                    continue;
                }

                var overlayKey = MeshPreviewGeometryHelpers.GetPreviewObjectKey(overlayTex);
                if (!string.IsNullOrWhiteSpace(overlayKey) && !appliedTextureIds.Add(overlayKey))
                {
                    continue;
                }

                var fileName = overlayTex.assetsFile?.fileName;
                if (!string.IsNullOrWhiteSpace(fileName) && seenFileNames.Add(fileName))
                {
                    loadedTextureFileNames.Add(fileName);
                }

                using var overlayImg = LoadTexturePreviewThumbnail(overlayTex, Host.MaxCachedPreviewTextureDimension);
                var bmp = overlayImg?.Image;
                if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
                {
                    continue;
                }

                var ovBgra = new byte[bmp.Width * bmp.Height * 4];
                bmp.CopyBgraPixelsTo(ovBgra);
                CompositeBgraOverlayOntoRgbaInPlace(
                    baseRgba,
                    baseWidth,
                    baseHeight,
                    ovBgra,
                    bmp.Width,
                    bmp.Height,
                    overlayIsPremul: bmp.AlphaType == SkiaSharp.SKAlphaType.Premul);
            }
            catch
            {
            }
        }
    }

    public void BuildDeduplicatedPreviewTexturesFromResolved(
        int slotCount,
        IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots,
        Func<bool>? isCancelled,
        out List<byte[]?> uniqueTextures,
        out List<int> uniqueWidths,
        out List<int> uniqueHeights,
        out int[] subMeshToTextureIndex,
        out List<string> loadedTextureFileNames,
        string? meshName = null)
    {
        var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
        foreach (var slot in resolvedSlots)
        {
            if (slot.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(slot.SubMeshIndex))
            {
                bySubMesh[slot.SubMeshIndex] = slot;
            }
        }

        var safeCount = Math.Max(0, slotCount);
        var subMeshTexKeys = new string?[safeCount];
        var subMeshPreserveAlpha = new bool[safeCount];
        var subMeshEyeMaterialIds = new string?[safeCount];
        for (int i = 0; i < safeCount; i++)
        {
            if (bySubMesh.TryGetValue(i, out var resolved))
            {
                subMeshTexKeys[i] = string.IsNullOrWhiteSpace(resolved.MainTextureAssetId)
                    ? null
                    : resolved.MainTextureAssetId;
                subMeshPreserveAlpha[i] = ShouldPreserveResolvedSlotTextureAlphaForPreview(resolved, meshName);
                if (IsEyeIrisSlotName(resolved.MainTextureSlotName) && !string.IsNullOrWhiteSpace(resolved.MaterialAssetId))
                {
                    subMeshEyeMaterialIds[i] = resolved.MaterialAssetId;
                }
            }
        }

        BuildDeduplicatedPreviewTexturesByAssetIds(
            subMeshTexKeys,
            isCancelled,
            out uniqueTextures,
            out uniqueWidths,
            out uniqueHeights,
            out subMeshToTextureIndex,
            out loadedTextureFileNames,
            subMeshPreserveAlpha,
            subMeshEyeMaterialIds);
    }

    public void BuildDeduplicatedPreviewTexturesByAssetIds(
        IReadOnlyList<string?> subMeshTextureIds,
        Func<bool>? isCancelled,
        out List<byte[]?> uniqueTextures,
        out List<int> uniqueWidths,
        out List<int> uniqueHeights,
        out int[] subMeshToTextureIndex,
        out List<string> loadedTextureFileNames,
        IReadOnlyList<bool>? subMeshPreserveAlpha = null,
        IReadOnlyList<string?>? subMeshEyeMaterialIds = null)
    {
        loadedTextureFileNames = new List<string>();
        int slotCount = subMeshTextureIds.Count;
        var dedupKeys = new string?[slotCount];
        var keyToSpec = new Dictionary<string, (string TexId, bool PreserveAlpha, string? EyeMatId)>(StringComparer.Ordinal);
        for (int s = 0; s < slotCount; s++)
        {
            var texId = subMeshTextureIds[s];
            bool preserveAlpha = subMeshPreserveAlpha != null && s < subMeshPreserveAlpha.Count && subMeshPreserveAlpha[s];
            string? eyeMatId = subMeshEyeMaterialIds != null && s < subMeshEyeMaterialIds.Count ? subMeshEyeMaterialIds[s] : null;
            var dKey = BuildPreviewTextureDedupKey(texId, preserveAlpha, eyeMatId);
            dedupKeys[s] = dKey;
            if (dKey != null && !keyToSpec.ContainsKey(dKey))
            {
                keyToSpec[dKey] = (texId!, preserveAlpha, eyeMatId);
            }
        }

        BuildSubMeshTextureDeduplicationPlan(slotCount, dedupKeys, out var uniqueDedupKeys, out subMeshToTextureIndex);

        var uniqueTexIds = new List<string>(uniqueDedupKeys.Count);
        var uniquePreserveAlpha = new bool[uniqueDedupKeys.Count];
        var uniqueEyeMatIds = new string?[uniqueDedupKeys.Count];
        for (int i = 0; i < uniqueDedupKeys.Count; i++)
        {
            var spec = keyToSpec[uniqueDedupKeys[i]];
            uniqueTexIds.Add(spec.TexId);
            uniquePreserveAlpha[i] = spec.PreserveAlpha;
            uniqueEyeMatIds[i] = spec.EyeMatId;
        }

        uniqueTextures = new List<byte[]?>(uniqueTexIds.Count);
        uniqueWidths = new List<int>(uniqueTexIds.Count);
        uniqueHeights = new List<int>(uniqueTexIds.Count);
        for (int i = 0; i < uniqueTexIds.Count; i++)
        {
            uniqueTextures.Add(null);
            uniqueWidths.Add(0);
            uniqueHeights.Add(0);
        }

        if (uniqueTexIds.Count == 0)
        {
            return;
        }

        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: warm PNG thumbnail cache hits (0 .assets files loaded!)
        if (!TryPopulateWarmPreviewTextures(
            uniqueTexIds,
            uniquePreserveAlpha,
            uniqueEyeMatIds,
            isCancelled,
            uniqueTextures,
            uniqueWidths,
            uniqueHeights,
            out var coldMisses))
        {
            return;
        }

        // Pass 2: group cold texture misses by source file so each .assets file loads at most once.
        if (!PopulateColdPreviewTextures(
            coldMisses,
            isCancelled,
            uniqueTextures,
            uniqueWidths,
            uniqueHeights,
            seenFileNames,
            loadedTextureFileNames))
        {
            return;
        }

        // Pass 3: composite sclera + pupil + highlight overlays onto multi-layer iris eye textures.
        ApplyEyeOverlaysToUniquePreviewTextures(
            uniqueTexIds,
            uniqueEyeMatIds,
            isCancelled,
            uniqueTextures,
            uniqueWidths,
            uniqueHeights,
            seenFileNames,
            loadedTextureFileNames);
    }

    private bool TryPopulateWarmPreviewTextures(
        List<string> uniqueTexIds,
        bool[] uniquePreserveAlpha,
        string?[] uniqueEyeMatIds,
        Func<bool>? isCancelled,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        out List<(int UniqueIndex, string TexId, AssetHandle Handle, string SourceKey, bool PreserveAlpha)> coldMisses)
    {
        coldMisses = new List<(int UniqueIndex, string TexId, AssetHandle Handle, string SourceKey, bool PreserveAlpha)>();
        for (int i = 0; i < uniqueTexIds.Count; i++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return false;
            }

            var texId = uniqueTexIds[i];
            var preserveAlpha = uniquePreserveAlpha[i] || !string.IsNullOrWhiteSpace(uniqueEyeMatIds[i]);
            try
            {
                using var cachedThumb = TryLoadCachedTexturePreviewThumbnailByAssetId(texId, Host.MaxCachedPreviewTextureDimension);
                var rgba = ConvertPreviewImageToRgbaBytes(cachedThumb, out var tw, out var th, preserveAlpha);
                if (rgba != null)
                {
                    uniqueTextures[i] = rgba;
                    uniqueWidths[i] = tw;
                    uniqueHeights[i] = th;
                    continue;
                }
            }
            catch
            {
            }

            var handle = Host.AssetsManager.ProjectIndex.GetHandle(texId);
            if (handle != null)
            {
                var sourceKey = Host.ResolveLazyHandleSourcePath(handle) ?? handle.SerializedFileName ?? string.Empty;
                coldMisses.Add((i, texId, handle, sourceKey, preserveAlpha));
            }
        }

        return true;
    }

    private bool PopulateColdPreviewTextures(
        List<(int UniqueIndex, string TexId, AssetHandle Handle, string SourceKey, bool PreserveAlpha)> coldMisses,
        Func<bool>? isCancelled,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        HashSet<string> seenFileNames,
        List<string> loadedTextureFileNames)
    {
        foreach (var group in coldMisses.GroupBy(item => item.SourceKey, StringComparer.OrdinalIgnoreCase))
        {
            if (isCancelled?.Invoke() == true)
            {
                return false;
            }

            foreach (var item in group)
            {
                if (isCancelled?.Invoke() == true)
                {
                    return false;
                }

                try
                {
                    var obj = Host.ResolveSemanticRelationHandleForPreview(item.Handle);
                    if (obj is Texture2D tex)
                    {
                        var fileName = tex.assetsFile?.fileName;
                        if (!string.IsNullOrWhiteSpace(fileName) && seenFileNames.Add(fileName))
                        {
                            loadedTextureFileNames.Add(fileName);
                        }

                        using var previewImage = LoadTexturePreviewThumbnail(tex, Host.MaxCachedPreviewTextureDimension);
                        var rgba = ConvertPreviewImageToRgbaBytes(previewImage, out var tw, out var th, item.PreserveAlpha);
                        if (rgba != null)
                        {
                            uniqueTextures[item.UniqueIndex] = rgba;
                            uniqueWidths[item.UniqueIndex] = tw;
                            uniqueHeights[item.UniqueIndex] = th;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        return true;
    }

    private void ApplyEyeOverlaysToUniquePreviewTextures(
        List<string> uniqueTexIds,
        string?[] uniqueEyeMatIds,
        Func<bool>? isCancelled,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        HashSet<string> seenFileNames,
        List<string> loadedTextureFileNames)
    {
        for (int i = 0; i < uniqueEyeMatIds.Length; i++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return;
            }

            var eyeMatId = uniqueEyeMatIds[i];
            var baseRgba = uniqueTextures[i];
            if (string.IsNullOrWhiteSpace(eyeMatId) || baseRgba == null || uniqueWidths[i] <= 0 || uniqueHeights[i] <= 0)
            {
                continue;
            }

            Material? eyeMat = null;
            try
            {
                var matHandle = ResolveMaterialHandleByAssetIdForPreview(eyeMatId);
                eyeMat = matHandle != null ? Host.ResolveSemanticRelationHandleForPreview(matHandle) as Material : null;
                if (eyeMat != null)
                {
                    var matFile = eyeMat.assetsFile?.fileName;
                    if (!string.IsNullOrWhiteSpace(matFile) && seenFileNames.Add(matFile))
                    {
                        loadedTextureFileNames.Add(matFile);
                    }
                }
            }
            catch
            {
            }

            TryApplyMultiLayerEyeOverlaysForPreview(
                eyeMat,
                uniqueTexIds[i],
                baseRgba,
                uniqueWidths[i],
                uniqueHeights[i],
                seenFileNames,
                loadedTextureFileNames);
        }
    }

    public void BuildDeduplicatedPreviewTexturesForMaterials(
        int slotCount,
        IReadOnlyList<Material?> materials,
        Func<bool>? isCancelled,
        out List<byte[]?> uniqueTextures,
        out List<int> uniqueWidths,
        out List<int> uniqueHeights,
        out int[] subMeshToTextureIndex,
        out List<string> loadedTextureFileNames,
        string? meshName = null)
    {
        loadedTextureFileNames = new List<string>();
        var safeCount = Math.Max(0, slotCount);
        if (!TryCollectMaterialPreviewTextureSpecs(
            safeCount,
            materials,
            meshName,
            isCancelled,
            out var subMeshTexKeys,
            out var specByDedupKey))
        {
            uniqueTextures = new List<byte[]?>();
            uniqueWidths = new List<int>();
            uniqueHeights = new List<int>();
            subMeshToTextureIndex = Array.Empty<int>();
            return;
        }

        BuildSubMeshTextureDeduplicationPlan(safeCount, subMeshTexKeys, out var uniqueKeys, out subMeshToTextureIndex);

        uniqueTextures = new List<byte[]?>(uniqueKeys.Count);
        uniqueWidths = new List<int>(uniqueKeys.Count);
        uniqueHeights = new List<int>(uniqueKeys.Count);
        DecodeUniqueMaterialPreviewTextures(
            uniqueKeys,
            specByDedupKey,
            isCancelled,
            uniqueTextures,
            uniqueWidths,
            uniqueHeights,
            loadedTextureFileNames);
    }

    private bool TryCollectMaterialPreviewTextureSpecs(
        int safeCount,
        IReadOnlyList<Material?> materials,
        string? meshName,
        Func<bool>? isCancelled,
        out string?[] subMeshTexKeys,
        out Dictionary<string, (Texture2D Texture, bool PreserveAlpha, Material? EyeMaterial)> specByDedupKey)
    {
        var resolvedTexByMaterial = new Dictionary<Material, Texture2D?>();
        subMeshTexKeys = new string?[safeCount];
        specByDedupKey = new Dictionary<string, (Texture2D Texture, bool PreserveAlpha, Material? EyeMaterial)>(StringComparer.Ordinal);
        bool isDecalMesh = IsDecalMeshOrObjectName(meshName);

        for (int i = 0; i < safeCount; i++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return false;
            }

            var mat = i < materials.Count ? materials[i] : null;
            if (mat == null)
            {
                continue;
            }

            bool preserveAlpha = isDecalMesh || ShouldPreserveMaterialTextureAlpha(mat);
            if (!resolvedTexByMaterial.TryGetValue(mat, out var tex))
            {
                tex = FindTextureForMaterial(mat);
                resolvedTexByMaterial[mat] = tex;
            }

            if (tex == null)
            {
                continue;
            }

            var key = MeshPreviewGeometryHelpers.GetPreviewObjectKey(tex);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var displayMat = ResolveMaterialForPreview(mat) ?? mat;
            var chosenSlot = MaterialPreviewBuilder.SelectMainTextureSlotName(displayMat);
            var eyeMatKey = IsEyeIrisSlotName(chosenSlot) ? MeshPreviewGeometryHelpers.GetPreviewObjectKey(mat) : null;
            var dedupKey = BuildPreviewTextureDedupKey(key, preserveAlpha, eyeMatKey);
            subMeshTexKeys[i] = dedupKey;
            if (dedupKey != null)
            {
                specByDedupKey.TryAdd(dedupKey, (tex, preserveAlpha, eyeMatKey != null ? mat : null));
            }
        }

        return true;
    }

    private void DecodeUniqueMaterialPreviewTextures(
        List<string> uniqueKeys,
        Dictionary<string, (Texture2D Texture, bool PreserveAlpha, Material? EyeMaterial)> specByDedupKey,
        Func<bool>? isCancelled,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        List<string> loadedTextureFileNames)
    {
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < uniqueKeys.Count; i++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return;
            }

            byte[]? tb = null;
            int tw = 0, th = 0;
            if (specByDedupKey.TryGetValue(uniqueKeys[i], out var spec))
            {
                var tex = spec.Texture;
                var fileName = tex.assetsFile?.fileName;
                if (!string.IsNullOrWhiteSpace(fileName) && seenFileNames.Add(fileName))
                {
                    loadedTextureFileNames.Add(fileName);
                }

                try
                {
                    using var previewImage = LoadTexturePreviewThumbnail(tex, Host.MaxCachedPreviewTextureDimension);
                    tb = ConvertPreviewImageToRgbaBytes(
                        previewImage,
                        out tw,
                        out th,
                        spec.PreserveAlpha || spec.EyeMaterial != null);
                    if (tb != null && spec.EyeMaterial != null)
                    {
                        TryApplyMultiLayerEyeOverlaysForPreview(
                            spec.EyeMaterial,
                            MeshPreviewGeometryHelpers.GetPreviewObjectKey(tex),
                            tb,
                            tw,
                            th,
                            seenFileNames,
                            loadedTextureFileNames);
                    }
                }
                catch
                {
                }
            }

            uniqueTextures.Add(tb);
            uniqueWidths.Add(tw);
            uniqueHeights.Add(th);
        }
    }

    public void AddPreviewTextureSlotsForMesh(
        Mesh mesh,
        IReadOnlyList<Material?> materials,
        List<byte[]?> subMeshTextures,
        List<int> subMeshTexWidths,
        List<int> subMeshTexHeights,
        Func<bool>? isCancelled = null)
    {
        var slotCount = Math.Max(mesh.m_SubMeshes?.Length ?? 0, materials.Count);
        if (slotCount <= 0 && mesh.m_Indices?.Count > 0)
        {
            slotCount = 1;
        }

        BuildDeduplicatedPreviewTexturesForMaterials(
            slotCount,
            materials,
            isCancelled,
            out var uniqueTextures,
            out var uniqueWidths,
            out var uniqueHeights,
            out var subMeshMap,
            out _);

        for (int i = 0; i < slotCount; i++)
        {
            var mapped = i < subMeshMap.Length ? subMeshMap[i] : -1;
            if (mapped >= 0 && mapped < uniqueTextures.Count)
            {
                subMeshTextures.Add(uniqueTextures[mapped]);
                subMeshTexWidths.Add(uniqueWidths[mapped]);
                subMeshTexHeights.Add(uniqueHeights[mapped]);
            }
            else
            {
                subMeshTextures.Add(null);
                subMeshTexWidths.Add(0);
                subMeshTexHeights.Add(0);
            }
        }
    }

    public Material? ResolveMaterialForPreview(Material material)
    {
        lock (Host.PreviewCacheLock)
        {
            var previewMaterialCache = Host.MaterialPreviewMaterialCache ??= new WeakPreviewObjectCache<Material, Material>();
            if (previewMaterialCache.TryGetValue(material, out var cached) && cached != null)
            {
                return cached;
            }
        }

        var resolved = ResolveMaterialForPreviewUncached(material);
        lock (Host.PreviewCacheLock)
        {
            var previewMaterialCache = Host.MaterialPreviewMaterialCache ??= new WeakPreviewObjectCache<Material, Material>();
            previewMaterialCache[material] = resolved;
        }

        return resolved;
    }

    private Material? ResolveMaterialForPreviewUncached(Material material)
    {
        var direct = SemanticGraphService.ResolveMaterialForPreviewUncachedBackground(material);
        if (direct != null || !Host.AssetsManager.LazyLoading)
        {
            return direct;
        }

        var visited = new HashSet<Material>();
        Material? current = material;
        while (current != null && visited.Add(current))
        {
            var hasTex = (current.m_SavedProperties?.m_TexEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>())
                .Any(x => x.Value?.m_Texture != null && !x.Value.m_Texture.IsNull);
            if (hasTex)
            {
                return current;
            }

            if (current.m_Parent == null || current.m_Parent.IsNull)
            {
                break;
            }

            if (current.m_Parent.TryGet(out var loadedParent) && loadedParent != null)
            {
                current = loadedParent;
                continue;
            }

            var parentHandle = FindMaterialHandleForPPtr(current, current.m_Parent);
            var resolvedParent = parentHandle != null ? Host.ResolveSemanticRelationHandleForPreview(parentHandle) as Material : null;
            if (resolvedParent != null)
            {
                current = resolvedParent;
                continue;
            }

            break;
        }

        return null;
    }

    public Material? FindMaterialForMesh(Mesh mesh)
    {
        return FindMaterialsForMesh(mesh).FirstOrDefault(material => material != null);
    }

    public List<Material?> FindMaterialsForMeshPreview(Mesh mesh, string? rendererAssetId = null, CancellationToken cancellationToken = default)
    {
        if (!Host.AssetsManager.LazyLoading)
        {
            return FindMaterialsForMesh(mesh);
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (Host.PreviewCacheLock)
        {
            var meshToMaterialsCache = Host.MeshToMaterialsCache;
            if (meshToMaterialsCache != null
                && meshToMaterialsCache.TryGetValue(mesh, out var cachedList)
                && cachedList != null
                && cachedList.Any(m => m != null))
            {
                return new List<Material?>(cachedList);
            }
        }

        var semanticMaterials = TryLoadMaterialsForMeshFromSemanticCache(mesh);
        if (semanticMaterials.Any(m => m != null))
        {
            return semanticMaterials;
        }

        // Zero-limit, zero-retention streaming local-renderer + on-demand material resolution.
        if (mesh.assetsFile != null)
        {
            var resolvedLocalRendererMaterials = TryResolveMaterialsFromLocalRenderersForPreview(mesh, rendererAssetId, cancellationToken);
            if (resolvedLocalRendererMaterials.Any(m => m != null))
            {
                return resolvedLocalRendererMaterials;
            }
        }

        return new List<Material?>();
    }

    public List<Material?> TryResolveMaterialsFromLocalRenderersForPreview(
        Mesh mesh,
        string? rendererAssetId = null,
        CancellationToken cancellationToken = default)
    {
        var result = new List<Material?>();
        var sourceFile = mesh.assetsFile;
        if (sourceFile == null || !Host.AssetsManager.LazyLoading)
        {
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();

        Renderer? targetRenderer = null;
        if (!string.IsNullOrWhiteSpace(rendererAssetId))
        {
            var rHandle = Host.AssetsManager.ProjectIndex?.GetHandle(rendererAssetId);
            if (rHandle != null)
            {
                targetRenderer = (rHandle.RealObject ?? Host.ResolveSemanticRelationHandleForPreview(rHandle)) as Renderer;
            }
        }

        if (targetRenderer == null && sourceFile.reader != null)
        {
            targetRenderer = FindLocalRendererForMeshStreaming(sourceFile, mesh, cancellationToken);
        }

        if (targetRenderer?.m_Materials == null || targetRenderer.m_Materials.Length == 0)
        {
            return result;
        }

        return ResolveMaterialsFromTargetRenderer(mesh, sourceFile, targetRenderer, cancellationToken);
    }

    private static Renderer? FindLocalRendererForMeshStreaming(
        SerializedFile sourceFile,
        Mesh mesh,
        CancellationToken cancellationToken)
    {
        var meshAssetId = AssetHandle.BuildUniqueID(sourceFile, mesh.m_PathID);
        var candidateInfos = MeshPreviewDependencyService.CollectOffsetSortedObjectInfos(
            sourceFile,
            static type => type is ClassIDType.SkinnedMeshRenderer or ClassIDType.MeshFilter);

        if (candidateInfos.Count == 0)
        {
            return null;
        }

        Renderer? fallbackRenderer = null;
        using var localReader = sourceFile.reader.Clone();

        // Stream sequentially over 100% of ALL SkinnedMeshRenderer and MeshFilter entries in sourceFile
        // without inserting non-matching objects into SerializedFile.Objects or LruCache.
        for (int i = 0; i < candidateInfos.Count; i++)
        {
            if ((i & 0x3F) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var info = candidateInfos[i];
            var obj = MeshPreviewDependencyService.ReadEphemeralObject(sourceFile, localReader, info, useLightweight: true);
            if (obj is SkinnedMeshRenderer smr)
            {
                if (smr.m_Mesh != null
                    && !smr.m_Mesh.IsNull
                    && MeshPreviewDependencyService.TryPPtrMatchTarget(sourceFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, mesh, meshAssetId))
                {
                    if (smr.m_Materials is { Length: > 0 })
                    {
                        return smr;
                    }

                    fallbackRenderer ??= smr;
                }
            }
            else if (obj is MeshFilter mf)
            {
                var linkedMr = TryFindMeshRendererForMeshFilter(sourceFile, localReader, mf, mesh, meshAssetId);
                if (linkedMr != null)
                {
                    if (linkedMr.m_Materials is { Length: > 0 })
                    {
                        return linkedMr;
                    }

                    fallbackRenderer ??= linkedMr;
                }
            }
        }

        return fallbackRenderer;
    }

    private static MeshRenderer? TryFindMeshRendererForMeshFilter(
        SerializedFile sourceFile,
        FileReader localReader,
        MeshFilter mf,
        Mesh mesh,
        string meshAssetId)
    {
        if (mf.m_Mesh == null
            || mf.m_Mesh.IsNull
            || !MeshPreviewDependencyService.TryPPtrMatchTarget(sourceFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, mesh, meshAssetId)
            || mf.m_GameObject == null
            || mf.m_GameObject.IsNull
            || mf.m_GameObject.m_FileID != 0)
        {
            return null;
        }

        var go = MeshPreviewDependencyService.ReadEphemeralLocalObject<GameObject>(
            sourceFile,
            localReader,
            mf.m_GameObject.m_PathID,
            ClassIDType.GameObject,
            useLightweight: false);

        if (go?.m_Components == null)
        {
            return null;
        }

        for (int c = 0; c < go.m_Components.Length; c++)
        {
            var compPtr = go.m_Components[c];
            if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0)
            {
                continue;
            }

            if (sourceFile.ObjectInfoDic == null
                || !sourceFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                || compInfo == null
                || ClassIDTypeHelper.FromClassId(compInfo.classID) != ClassIDType.MeshRenderer)
            {
                continue;
            }

            if (MeshPreviewDependencyService.ReadEphemeralObject(sourceFile, localReader, compInfo, useLightweight: false) is MeshRenderer linkedMr)
            {
                return linkedMr;
            }
        }

        return null;
    }

    private List<Material?> ResolveMaterialsFromTargetRenderer(
        Mesh mesh,
        SerializedFile sourceFile,
        Renderer targetRenderer,
        CancellationToken cancellationToken)
    {
        var result = new List<Material?>();
        var rendererFile = targetRenderer.assetsFile ?? sourceFile;
        var resolvedByKey = new Dictionary<string, Material?>(StringComparer.Ordinal);
        var loadedFiles = new List<string?>();

        foreach (var matPtr in targetRenderer.m_Materials)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (matPtr == null || matPtr.IsNull)
            {
                result.Add(null);
                continue;
            }

            var ptrKey = $"{matPtr.m_FileID}:{matPtr.m_PathID}";
            if (!resolvedByKey.TryGetValue(ptrKey, out var resolvedMat))
            {
                resolvedMat = _services.Dependencies.ResolvePPtrOnDemandForPreview(
                    rendererFile,
                    matPtr,
                    expectedType: ClassIDType.Material,
                    localReader: null,
                    cancellationToken: cancellationToken);
                if (resolvedMat == null)
                {
                    var matHandle = FindMaterialHandleForPPtr(targetRenderer, matPtr);
                    resolvedMat = matHandle != null ? Host.ResolveSemanticRelationHandleForPreview(matHandle) as Material : null;
                }

                resolvedByKey[ptrKey] = resolvedMat;
                if (resolvedMat != null)
                {
                    loadedFiles.Add(resolvedMat.assetsFile?.fileName);
                    IndexMaterialTextures(resolvedMat);
                    var mainTex = FindTextureForMaterial(resolvedMat);
                    loadedFiles.Add(mainTex?.assetsFile?.fileName);
                }
            }

            result.Add(resolvedMat);
        }

        if (loadedFiles.Count > 0)
        {
            _services.Coordinator.AddActivePreviewDependencyFiles(loadedFiles);
        }

        if (result.Any(m => m != null))
        {
            lock (Host.PreviewCacheLock)
            {
                var meshToMaterialsCache = Host.MeshToMaterialsCache ??= new WeakPreviewNullableListCache<Mesh, Material>();
                meshToMaterialsCache[mesh] = result;
            }

            return new List<Material?>(result);
        }

        return new List<Material?>();
    }

    public List<Material?> FindMaterialsForMesh(Mesh mesh)
    {
        if (Host.AssetsManager.LazyLoading)
        {
            return FindMaterialsForMeshPreview(mesh);
        }

        if (Host.MeshToMaterialsCache == null)
        {
            var semanticMaterials = TryLoadMaterialsForMeshFromSemanticCache(mesh);
            if (semanticMaterials.Any(m => m != null))
            {
                return semanticMaterials;
            }

            _services.Dependencies.BuildAssetReferenceIndexes();
        }

        var meshToMaterialsCache = Host.MeshToMaterialsCache;
        if (meshToMaterialsCache != null
            && meshToMaterialsCache.TryGetValue(mesh, out var cachedList)
            && cachedList != null
            && cachedList.Any(m => m != null))
        {
            return new List<Material?>(cachedList);
        }

        return new List<Material?>();
    }

    private List<Material?> TryLoadMaterialsForMeshFromSemanticCache(Mesh mesh)
    {
        var materials = new List<Material?>();
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || mesh.assetsFile == null || scanResult == null)
        {
            return materials;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return materials;
        }

        var meshAssetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);
        var materialIds = Host.SqliteCache.LoadMeshMaterialAssetIds(folderPath, signature, meshAssetId);
        if (materialIds.Count == 0)
        {
            return materials;
        }

        // Deduplicate material handles before resolving so repeated submesh slots resolve each Material once.
        var resolvedById = new Dictionary<string, Material?>(StringComparer.Ordinal);
        foreach (var materialId in materialIds)
        {
            if (string.IsNullOrWhiteSpace(materialId))
            {
                materials.Add(null);
                continue;
            }

            if (!resolvedById.TryGetValue(materialId, out var resolvedMat))
            {
                var handle = ResolveMaterialHandleByAssetIdForPreview(materialId);
                resolvedMat = handle != null ? Host.ResolveSemanticRelationHandleForPreview(handle) as Material : null;
                resolvedById[materialId] = resolvedMat;
                if (resolvedMat != null)
                {
                    IndexMaterialTextures(resolvedMat);
                }
            }

            materials.Add(resolvedMat);
        }

        if (materials.Any(material => material != null))
        {
            lock (Host.PreviewCacheLock)
            {
                var meshToMaterialsCache = Host.MeshToMaterialsCache ??= new WeakPreviewNullableListCache<Mesh, Material>();
                meshToMaterialsCache[mesh] = materials;
            }

            return materials;
        }

        return new List<Material?>();
    }

    public AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string? materialAssetId)
    {
        var projectIndex = Host.AssetsManager.ProjectIndex;
        if (string.IsNullOrWhiteSpace(materialAssetId) || projectIndex == null)
        {
            return null;
        }

        var direct = projectIndex.GetHandle(materialAssetId);
        if (direct != null)
        {
            return direct;
        }

        int firstHash = materialAssetId.IndexOf('#');
        int lastHash = materialAssetId.LastIndexOf('#');
        if (firstHash > 0 && lastHash >= firstHash)
        {
            var fileName = materialAssetId.Substring(0, firstHash);
            var pathIdSpan = materialAssetId.AsSpan(lastHash + 1);
            if (long.TryParse(pathIdSpan, out var pathId))
            {
                AssetHandle? uniqueLoaded = null;
                foreach (var loadedFile in _services.Dependencies.GetLoadedFilesSnapshot())
                {
                    if (loadedFile != null
                        && string.Equals(loadedFile.fileName, fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        var originHandle = projectIndex.GetHandle(loadedFile, pathId);
                        if (IsMaterialHandleForPath(originHandle, pathId))
                        {
                            if (uniqueLoaded != null && !string.Equals(uniqueLoaded.UniqueID, originHandle!.UniqueID, StringComparison.Ordinal))
                            {
                                return null;
                            }
                            uniqueLoaded = originHandle;
                        }
                    }
                }

                if (uniqueLoaded != null)
                {
                    return uniqueLoaded;
                }

                AssetHandle? uniqueIndexed = null;
                foreach (var candidate in projectIndex.GetHandlesForFile(fileName, MaterialOnlyReferenceType))
                {
                    if (!IsMaterialHandleForPath(candidate, pathId))
                    {
                        continue;
                    }

                    if (uniqueIndexed != null && !string.Equals(uniqueIndexed.UniqueID, candidate!.UniqueID, StringComparison.Ordinal))
                    {
                        return null;
                    }
                    uniqueIndexed = candidate;
                }

                return uniqueIndexed;
            }
        }

        return null;
    }

    public Texture2D? FindTextureForMaterial(Material material)
    {
        lock (Host.PreviewCacheLock)
        {
            var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
            if (mainTextureCache.TryGetValue(material, out var directCachedTexture) && directCachedTexture != null)
            {
                return directCachedTexture;
            }
        }

        var semanticTexture = TryLoadTextureForMaterialFromSemanticCache(material);
        if (semanticTexture != null)
        {
            return semanticTexture;
        }

        IndexMaterialTextures(material);
        lock (Host.PreviewCacheLock)
        {
            var mainTextureCache = Host.MaterialMainTextureCache;
            return mainTextureCache != null && mainTextureCache.TryGetValue(material, out var indexedTexture)
                ? indexedTexture
                : null;
        }
    }

    public static Texture2D? SelectMainTextureForMaterial(
        Material displayMaterial,
        IReadOnlyDictionary<string, Texture2D?> textureSlots)
    {
        return MaterialPreviewBuilder.SelectMainTexture(displayMaterial, textureSlots);
    }

    public Texture2D? GetMaterialTextureSlot(Material material, string slotName)
    {
        Texture2D? cachedTexture = null;
        lock (Host.PreviewCacheLock)
        {
            var slotsCache = Host.MaterialTextureSlotsCache;
            if (slotsCache != null
                && slotsCache.TryGetSlot(material, slotName, out var foundTex, out _))
            {
                cachedTexture = foundTex;
            }
        }

        if (cachedTexture != null)
        {
            return cachedTexture;
        }

        var semanticTexture = TryLoadTextureForMaterialFromSemanticCache(material, slotName);
        if (semanticTexture != null)
        {
            return semanticTexture;
        }

        IndexMaterialTextures(material);
        bool slotAlreadyIndexed = false;
        lock (Host.PreviewCacheLock)
        {
            var slotsCache = Host.MaterialTextureSlotsCache;
            if (slotsCache != null
                && slotsCache.TryGetSlot(material, slotName, out var indexedTex, out slotAlreadyIndexed))
            {
                if (indexedTex != null)
                {
                    return indexedTex;
                }
            }
        }

        if (!slotAlreadyIndexed)
        {
            var displayMaterial = ResolveMaterialForPreview(material) ?? material;
            var texEnv = (displayMaterial.m_SavedProperties?.m_TexEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>())
                .FirstOrDefault(x => string.Equals(x.Key, slotName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(texEnv.Key))
            {
                var textureRef = texEnv.Value?.m_Texture;
                var resolvedTex = textureRef != null && !textureRef.IsNull
                    ? ResolveTexturePPtrForPreview(displayMaterial, textureRef)
                    : null;
                lock (Host.PreviewCacheLock)
                {
                    var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
                    slotsCache.SetSlot(material, texEnv.Key, resolvedTex);
                }

                return resolvedTex;
            }
        }

        return null;
    }

    public Texture2D? TryLoadTextureForMaterialFromSemanticCache(Material material, string? slotName = null)
    {
        var scanResult = Host.CurrentScanResult;
        if (!Host.AssetsManager.LazyLoading || material.assetsFile == null || scanResult == null)
        {
            return null;
        }

        var folderPath = Host.GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return null;
        }

        var materialAssetId = AssetHandle.BuildUniqueID(material.assetsFile, material.m_PathID);
        var signature = Host.SqliteCache.GetFolderSignature(scanResult);

        // Fast v15 O(1) MaterialCache PK lookup when looking for main texture (works via WAL even during connections build).
        if (string.IsNullOrEmpty(slotName))
        {
            var cachedEntry = Host.SqliteCache.LoadMaterialCacheEntry(folderPath, signature, materialAssetId);
            if (cachedEntry != null && !string.IsNullOrWhiteSpace(cachedEntry.MainTextureAssetId))
            {
                // If an older cache stored a non-diffuse slot (e.g. _BaseEyeHighlightMap or _MaskTexture),
                // do not accept it as the main diffuse texture; re-evaluate using the material's slots.
                if (MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedEntry.MainTextureSlotName))
                {
                    return null;
                }

                var mainHandle = Host.AssetsManager.ProjectIndex.GetHandle(cachedEntry.MainTextureAssetId);
                if (mainHandle != null && Host.ResolveSemanticRelationHandleForPreview(mainHandle) is Texture2D mainTex)
                {
                    lock (Host.PreviewCacheLock)
                    {
                        var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
                        mainTextureCache[material] = mainTex;
                    }

                    return mainTex;
                }
            }
        }

        var texture = TryResolveTextureIdsForMaterialFromSemanticCache(folderPath, signature, material, materialAssetId, slotName);
        if (texture != null)
        {
            return texture;
        }

        var parentMaterialId = GetMaterialParentAssetIdForSemanticCache(material);
        if (!string.IsNullOrEmpty(parentMaterialId)
            && !string.Equals(parentMaterialId, materialAssetId, StringComparison.Ordinal))
        {
            return TryResolveTextureIdsForMaterialFromSemanticCache(folderPath, signature, material, parentMaterialId, slotName);
        }

        return null;
    }

    private Texture2D? TryResolveTextureIdsForMaterialFromSemanticCache(
        string folderPath,
        string signature,
        Material cacheMaterial,
        string materialAssetId,
        string? slotName)
    {
        var textureIds = Host.SqliteCache.LoadMaterialTextureAssetIds(folderPath, signature, materialAssetId, slotName);
        foreach (var textureId in textureIds)
        {
            var handle = Host.AssetsManager.ProjectIndex.GetHandle(textureId);
            if (handle == null)
            {
                continue;
            }

            var asset = Host.ResolveSemanticRelationHandleForPreview(handle);
            if (asset is not Texture2D texture)
            {
                continue;
            }

            if (string.IsNullOrEmpty(slotName))
            {
                lock (Host.PreviewCacheLock)
                {
                    var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
                    mainTextureCache[cacheMaterial] = texture;
                }
            }
            else
            {
                lock (Host.PreviewCacheLock)
                {
                    var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
                    slotsCache.SetSlot(cacheMaterial, slotName, texture);
                }
            }

            return texture;
        }

        return null;
    }

    public string GetMaterialParentAssetIdForSemanticCache(Material material)
    {
        if (material.assetsFile == null || material.m_Parent == null || material.m_Parent.IsNull)
        {
            return string.Empty;
        }

        if (material.m_Parent.TryGet(out var parentMaterial) && parentMaterial?.assetsFile != null)
        {
            return AssetHandle.BuildUniqueID(parentMaterial.assetsFile, parentMaterial.m_PathID);
        }

        var handle = FindMaterialHandleForPPtr(material, material.m_Parent);
        return handle?.UniqueID ?? string.Empty;
    }

    private void IndexMaterialTextures(Material material)
    {
        lock (Host.PreviewCacheLock)
        {
            Host.MaterialPreviewMaterialCache ??= new WeakPreviewObjectCache<Material, Material>();
            var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
            var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();

            if (slotsCache.ContainsKey(material)
                && mainTextureCache.TryGetValue(material, out var existingMain)
                && existingMain != null)
            {
                return;
            }
        }

        var displayMaterial = ResolveMaterialForPreview(material) ?? material;
        Dictionary<string, Texture2D?>? slots;
        Texture2D? mainTexture = null;
        bool hasDisplayMain = false;
        lock (Host.PreviewCacheLock)
        {
            var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
            var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
            hasDisplayMain = slotsCache.TryGetLiveSlots(displayMaterial, out slots)
                && mainTextureCache.TryGetValue(displayMaterial, out mainTexture)
                && mainTexture != null;
        }

        if (!hasDisplayMain)
        {
            slots ??= new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
            mainTexture = ResolveMainDiffuseTextureForMaterial(displayMaterial, slots);

            lock (Host.PreviewCacheLock)
            {
                var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
                var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
                slotsCache.SetSlots(displayMaterial, slots);
                mainTextureCache[displayMaterial] = mainTexture;
            }
        }

        if (!ReferenceEquals(displayMaterial, material))
        {
            lock (Host.PreviewCacheLock)
            {
                var slotsCache = Host.MaterialTextureSlotsCache ??= new WeakPreviewTextureSlotsCache();
                var mainTextureCache = Host.MaterialMainTextureCache ??= new WeakPreviewObjectCache<Material, Texture2D>();
                slotsCache.CopySlots(displayMaterial, material);
                mainTextureCache[material] = mainTextureCache[displayMaterial];
            }
        }
    }

    private Texture2D? ResolveMainDiffuseTextureForMaterial(
        Material displayMaterial,
        Dictionary<string, Texture2D?> slots)
    {
        var texEnvs = displayMaterial.m_SavedProperties?.m_TexEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>();

        // Resolve candidate diffuse slots in priority order and stop as soon as the main diffuse texture resolves,
        // preventing unnecessary external bundle loads for non-diffuse normal/mask/highlight/matcap maps.
        foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var texEnv = texEnvs[i];
                if (!string.Equals(texEnv.Key, preferredSlot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var textureRef = texEnv.Value?.m_Texture;
                if (textureRef == null || textureRef.IsNull)
                {
                    slots[texEnv.Key] = null;
                    continue;
                }

                if (!slots.TryGetValue(texEnv.Key, out var resolvedTex) || resolvedTex == null)
                {
                    resolvedTex = ResolveTexturePPtrForPreview(displayMaterial, textureRef);
                    slots[texEnv.Key] = resolvedTex;
                }

                if (resolvedTex != null)
                {
                    return resolvedTex;
                }
            }
        }

        for (int i = 0; i < texEnvs.Length; i++)
        {
            var texEnv = texEnvs[i];
            if (string.IsNullOrWhiteSpace(texEnv.Key) || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(texEnv.Key))
            {
                continue;
            }

            var textureRef = texEnv.Value?.m_Texture;
            if (textureRef == null || textureRef.IsNull)
            {
                slots[texEnv.Key] = null;
                continue;
            }

            if (!slots.TryGetValue(texEnv.Key, out var resolvedTex) || resolvedTex == null)
            {
                resolvedTex = ResolveTexturePPtrForPreview(displayMaterial, textureRef);
                slots[texEnv.Key] = resolvedTex;
            }

            if (resolvedTex != null)
            {
                return resolvedTex;
            }
        }

        return null;
    }

    public Texture2D? ResolveTexturePPtr(Material material, PPtr<Texture> textureRef)
    {
        return ResolveTexturePPtrForPreview(material, textureRef);
    }

    public Texture2D? ResolveTexturePPtrForPreview(Material material, PPtr<Texture> textureRef)
    {
        if (textureRef == null || textureRef.IsNull)
        {
            return null;
        }

        var directTexture = SemanticGraphService.ResolveTexturePPtrBackground(material, textureRef);
        if (directTexture != null)
        {
            return directTexture;
        }

        if (!Host.AssetsManager.LazyLoading || material.assetsFile == null)
        {
            return null;
        }

        var handle = FindTextureHandleForPPtr(material, textureRef);
        if (handle == null)
        {
            return null;
        }

        return Host.ResolveSemanticRelationHandleForPreview(handle) as Texture2D;
    }

    public AssetHandle? FindTextureHandleForPPtr(Material material, PPtr<Texture> textureRef) =>
        FindPreviewHandle(material.assetsFile, textureRef, ClassIDType.Texture2D);

    public AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> materialRef) =>
        FindPreviewHandle(owner?.assetsFile, materialRef, ClassIDType.Material);

    private AssetHandle? FindPreviewHandle<T>(SerializedFile? owner, PPtr<T>? reference, ClassIDType expectedType)
        where T : AssetStudio.Object
    {
        if (owner == null || reference == null || reference.IsNull)
        {
            return null;
        }

        string id = reference.TryGetAssetsFile(out var target)
            ? AssetHandle.BuildUniqueID(target, reference.m_PathID)
            : Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(owner, reference.m_FileID, reference.m_PathID).AssetUniqueId;
        var handle = Host.AssetsManager.ProjectIndex.GetHandle(id);
        return handle?.Type == expectedType ? handle : null;
    }

    public static void AddCandidateFileName(HashSet<string> candidates, string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return;
        }

        candidates.Add(fileNameOrPath);
        var safeName = Path.GetFileName(fileNameOrPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(safeName))
        {
            candidates.Add(safeName);
        }
    }

    public global::OpenTK.Mathematics.Vector4 GetMeshMaterialBaseColor(Material? material)
    {
        var displayMaterial = material == null ? null : ResolveMaterialForPreview(material) ?? material;
        var colors = displayMaterial?.m_SavedProperties?.m_Colors;
        if (colors == null || colors.Length == 0)
        {
            return global::OpenTK.Mathematics.Vector4.One;
        }

        string[] preferredNames = { "_BaseColor", "_Color", "_TintColor", "_MainColor", "Color" };
        foreach (var preferred in preferredNames)
        {
            var match = colors.FirstOrDefault(x => string.Equals(x.Key, preferred, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(match.Key))
            {
                return MeshPreviewGeometryHelpers.ToPreviewTint(match.Value);
            }
        }

        var fallback = colors.FirstOrDefault(x =>
            !string.IsNullOrEmpty(x.Key)
            && x.Key.Contains("color", StringComparison.OrdinalIgnoreCase)
            && !x.Key.Contains("emission", StringComparison.OrdinalIgnoreCase)
            && !x.Key.Contains("spec", StringComparison.OrdinalIgnoreCase));

        return string.IsNullOrEmpty(fallback.Key)
            ? global::OpenTK.Mathematics.Vector4.One
            : MeshPreviewGeometryHelpers.ToPreviewTint(fallback.Value);
    }

    private static bool IsMaterialHandleForPath(AssetHandle? handle, long pathId)
    {
        return handle != null && handle.PathID == pathId && handle.Type == ClassIDType.Material;
    }

    public static int ScoreMaterials(List<Material?> mats)
    {
        return SemanticGraphService.ScoreMaterialsStatic(mats);
    }
}
