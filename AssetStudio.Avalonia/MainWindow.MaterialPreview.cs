using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void PreviewMaterial(AssetItem assetItem, Material m_Material, bool forceInteractivePbrForLiveEdit = false)
    {
        HideAnimationPlayback();
        if (forceInteractivePbrForLiveEdit && PreviewSession.ShaderPreview.IsActive)
        {
            PreviewSession.ShaderPreview.Clear();
        }
        if (GLPreviewControl != null)
        {
            GLPreviewControl.StopAnimation();
            GLPreviewControl.IsVisible = false;
        }

        if (TextureGLPreview != null)
        {
            TextureGLPreview.IsVisible = false;
        }

        currentPreviewTexture = null;
        var currentId = Interlocked.Increment(ref texturePreviewIdCounter);
        var token = BeginAsyncPreviewRequest(out var requestId, out _);
        var initialText = $"Material: {m_Material.m_Name}\n\nLoading material preview...";
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Material,
            assetItem,
            isLoading: true,
            loadingStatusText: "Loading material preview...");
        PreviewSession.TextContent = initialText;
        TextPreviewBox.Text = initialText;
        TextPreviewBox.IsVisible = true;
        ImagePreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        ClearPreviewInfoOverlay();
        StatusStripUpdate("Loading material preview...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                // Cache-first lookup via v15 MaterialCache / MaterialTextures (WAL read works even during connections build).
                MaterialCacheEntryInfo? cachedEntry = null;
                var folderPath = GetCurrentCacheFolderPath();
                var materialAssetId = m_Material.assetsFile != null
                    ? AssetHandle.BuildUniqueID(m_Material.assetsFile, m_Material.m_PathID)
                    : string.Empty;
                if (assetsManager.LazyLoading
                    && currentScanResult != null
                    && !string.IsNullOrWhiteSpace(materialAssetId)
                    && !string.IsNullOrWhiteSpace(folderPath))
                {
                    var signature = _sqliteCache.GetFolderSignature(currentScanResult);
                    cachedEntry = _sqliteCache.LoadMaterialCacheEntry(folderPath, signature, materialAssetId);
                }

                // Resolve ONLY the target material's own parent chain and texture slots on cache miss.
                if (cachedEntry == null || string.IsNullOrWhiteSpace(cachedEntry.MainTextureAssetId))
                {
                    try
                    {
                        EnsureMaterialPreviewDependenciesLoaded(m_Material, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to prepare material preview dependencies for {m_Material.m_Name}: {ex.Message}");
                    }
                }

                token.ThrowIfCancellationRequested();
                var previewData = BuildMaterialPreviewData(m_Material);
                if (!IsPreviewRequestCurrent(requestId, currentId, token))
                {
                    return;
                }

                // Lazy backfill into v15 MaterialCache + MaterialTextures on cache miss so future material & mesh previews reuse it in O(1).
                if (assetsManager.LazyLoading
                    && currentScanResult != null
                    && !string.IsNullOrWhiteSpace(materialAssetId)
                    && (cachedEntry == null || (string.IsNullOrWhiteSpace(cachedEntry.MainTextureAssetId) && previewData.PreviewTexture != null)))
                {
                    EnqueueMaterialLazyBackfill(m_Material, previewData.PreviewTexture);
                }

                if (!forceInteractivePbrForLiveEdit && ShaderPreviewService.UsesShaderPreview(m_Material.version))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!IsPreviewRequestCurrent(requestId, currentId, token) || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                        {
                            return;
                        }
                        var projectPipelineHint = GetDetectedProjectRenderPipelineHint();
                        OpenMaterialShaderPreview(
                            previewData.InfoText,
                            shaderToken => PrepareShaderScene(
                                ResolveShaderPreviewReference(m_Material.m_Shader, m_Material.assetsFile ??
                                    throw new InvalidOperationException("The material has no serialized source."), shaderToken), m_Material, shaderToken, projectPipelineHint),
                            shaderName: previewData.ResolvedShaderName,
                            unityVersion: m_Material.version,
                            isMaterial: true,
                            fallbackOnD3D11Error: m_Material.version is [7000, 0, ..] && previewData.ResolvedShaderName == "GUI/Text Shader"
                                ? null : d3d11Error =>
                            {
                                var fallbackId = Interlocked.Increment(ref texturePreviewIdCounter);
                                var fallbackToken = BeginAsyncPreviewRequest(out var fallbackRequestId, out _);
                                _ = Task.Run(() => RenderMaterialFallbackPreview(
                                    assetItem,
                                    m_Material,
                                    previewData,
                                    cachedEntry,
                                    fallbackId,
                                    d3d11Error,
                                    fallbackRequestId,
                                    fallbackToken), fallbackToken);
                            });
                    });
                    return;
                }

                RenderMaterialFallbackPreview(assetItem, m_Material, previewData, cachedEntry, currentId, d3d11FailureReason: null, requestId, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsPreviewRequestCurrent(requestId, currentId, token) && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        TextPreviewBox.Text = $"Material: {m_Material.m_Name}\n\n[Error loading material preview: {ex.Message}]";
                        TextPreviewBox.IsVisible = true;
                        ImagePreviewBox.IsVisible = false;
                        ClearPreviewInfoOverlay();
                        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                        ClearPreviewCacheBadge();
                        StatusStripUpdate("Material preview error.");
                    }
                });
            }
        }, token);
    }

    private const int MaxPbrSecondaryTextureDimension = 512;

    private void RenderMaterialFallbackPreview(
        AssetItem assetItem,
        Material m_Material,
        MaterialPreviewData previewData,
        MaterialCacheEntryInfo? cachedEntry,
        long currentId,
        string? d3d11FailureReason,
        long requestId = 0,
        CancellationToken cancellationToken = default)
    {
        TexturePreviewImageResult? previewImage = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pbrSurface = previewData.PbrSurface
                ?? MaterialPbrApproximationResolver.Resolve(m_Material, previewData.ResolvedShaderName);

            bool canRenderVisual = pbrSurface.CanRenderVisualPreview || previewData.PreviewTexture != null;
            if (!canRenderVisual)
            {
                var basicDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                    pbrSurface,
                    m_Material.version,
                    OperatingSystem.IsWindows(),
                    d3d11Rendered: false,
                    isMaterialPreview: true,
                    d3d11FailureReason: d3d11FailureReason,
                    hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);

                Dispatcher.UIThread.Post(() =>
                {
                    if (currentId != texturePreviewIdCounter || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        return;
                    }

                    PreviewSession.IsLoading = false;
                    PreviewSession.UpdateShaderPreviewDiagnostic(basicDiag);
                    TextPreviewBox.Text = basicDiag.BuildOverlayHeader() + "\n\n" + previewData.InfoText;
                    TextPreviewBox.IsVisible = true;
                    ImagePreviewBox.IsVisible = false;
                    ClearPreviewInfoOverlay();
                    if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                    ClearPreviewCacheBadge();
                    StatusStripUpdate($"Material loaded ({basicDiag.BadgeLabel} — no previewable surface).");
                });
                return;
            }

            SetActivePreviewDependencyFiles(
                m_Material,
                previewData.PreviewTexture,
                previewData.NormalTexture,
                previewData.MaskOrMetallicRoughnessTexture,
                previewData.OcclusionTexture,
                previewData.EmissionTexture,
                previewData.SpecularTexture);

            MaterialPbrTexturePayload? baseColorPayload = null;
            bool materialPreviewWasDownscaled = false;
            bool materialPreviewFromCache = false;
            int materialPreviewWidth = 0;
            int materialPreviewHeight = 0;
            bool baseDecodeUnavailable = false;

            if (previewData.PreviewTexture != null)
            {
                var cachedTexId = previewData.PreviewTexture.assetsFile != null
                    ? AssetHandle.BuildUniqueID(previewData.PreviewTexture.assetsFile, previewData.PreviewTexture.m_PathID)
                    : cachedEntry?.MainTextureAssetId ?? string.Empty;
                previewImage = !string.IsNullOrWhiteSpace(cachedTexId)
                    ? TryLoadCachedTexturePreviewThumbnailByAssetId(cachedTexId, MaxCachedPreviewTextureDimension)
                    : null;
                previewImage ??= LoadTexturePreviewThumbnail(previewData.PreviewTexture, MaxCachedPreviewTextureDimension);
                var image = previewImage?.Image;
                if (image != null)
                {
                    materialPreviewWasDownscaled = previewImage!.Downscaled;
                    materialPreviewFromCache = previewImage.FromCache;
                    materialPreviewWidth = image.Width;
                    materialPreviewHeight = image.Height;

                    int validChannel = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        if (textureChannels[i])
                        {
                            validChannel++;
                        }
                    }

                    if (validChannel != 4)
                    {
                        ApplyPreviewChannelMask(image, textureChannels, validChannel);
                    }
                    else if (pbrSurface.AlphaMode == MaterialPbrAlphaMode.Opaque)
                    {
                        MakeAlphaOnlyTextureVisible(image);
                    }

                    baseColorPayload = MaterialPbrTexturePayload.FromSkBitmap(image);
                }
                else
                {
                    baseDecodeUnavailable = true;
                }

                previewImage?.Dispose();
                previewImage = null;
            }

            if (baseColorPayload == null && !pbrSurface.CanRenderVisualPreview)
            {
                var basicDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                    pbrSurface,
                    m_Material.version,
                    OperatingSystem.IsWindows(),
                    d3d11Rendered: false,
                    isMaterialPreview: true,
                    d3d11FailureReason: d3d11FailureReason,
                    hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);

                Dispatcher.UIThread.Post(() =>
                {
                    if (currentId != texturePreviewIdCounter || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        return;
                    }

                    PreviewSession.IsLoading = false;
                    PreviewSession.UpdateShaderPreviewDiagnostic(basicDiag);
                    TextPreviewBox.Text = basicDiag.BuildOverlayHeader() + "\n\n" + previewData.InfoText;
                    TextPreviewBox.IsVisible = true;
                    ImagePreviewBox.IsVisible = false;
                    ClearPreviewInfoOverlay();
                    if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                    ClearPreviewCacheBadge();
                    StatusStripUpdate($"Material loaded ({basicDiag.BadgeLabel} — texture decode unavailable).");
                });
                return;
            }

            // Decode auxiliary PBR maps (Normal, Mask/MetallicRoughness/Specular, Occlusion, Emission).
            cancellationToken.ThrowIfCancellationRequested();
            var normalPayload = TryLoadSecondaryPbrTexturePayload(previewData.NormalTexture);
            cancellationToken.ThrowIfCancellationRequested();
            var maskSourceTex = previewData.MaskOrMetallicRoughnessTexture ?? previewData.SpecularTexture;
            var maskPayload = TryLoadSecondaryPbrTexturePayload(maskSourceTex);
            cancellationToken.ThrowIfCancellationRequested();
            var occlusionPayload = TryLoadSecondaryPbrTexturePayload(previewData.OcclusionTexture);
            cancellationToken.ThrowIfCancellationRequested();
            var emissionPayload = TryLoadSecondaryPbrTexturePayload(previewData.EmissionTexture);
            cancellationToken.ThrowIfCancellationRequested();

            MaterialPbrTexturePayload[] hdrpMaps = [];
            if (pbrSurface.HdrpLit is { Maps.Length: > 0 } lit)
            {
                var textures = MaterialPbrApproximationResolver.CollectEffectiveTexEnvs(m_Material);
                hdrpMaps = Array.ConvertAll(lit.Maps, map =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (textures.TryGetValue(map.Property, out var tex) &&
                        tex.m_Texture.TryGet(out var value) && value is Texture2D texture &&
                        TryLoadSecondaryPbrTexturePayload(texture) is { } payload)
                        return payload;
                    throw new InvalidOperationException($"Cannot read HDRP texture {map.Property}.");
                });
            }

            var pbrPayload = new MaterialPbrPreviewPayload(
                pbrSurface,
                baseColor: baseColorPayload,
                normal: normalPayload,
                maskOrMetallicRoughness: maskPayload,
                occlusion: occlusionPayload,
                emission: emissionPayload,
                materialSourceFileName: m_Material.assetsFile?.fileName ?? string.Empty,
                materialPathId: m_Material.m_PathID)
            {
                HdrpMaps = hdrpMaps,
                DiffusionProfile = pbrSurface.HdrpLit is { Feature: HdrpLitFeature.Subsurface or HdrpLitFeature.Translucent, DiffusionProfileHash: > 0 } sss
                    ? SceneCameraReader.ReadMaterialDiffusionProfile(
                        m_Material.assetsFile ?? throw new InvalidOperationException("HDRP material has no serialized source."),
                        sss.DiffusionProfileHash, cancellationToken)
                    : null,
                MaterialAssetId = m_Material.assetsFile == null ? string.Empty : AssetHandle.BuildUniqueID(m_Material.assetsFile, m_Material.m_PathID)
            };

            var pbrDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                pbrSurface,
                m_Material.version,
                OperatingSystem.IsWindows(),
                d3d11Rendered: false,
                isMaterialPreview: true,
                d3d11FailureReason: d3d11FailureReason,
                hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);

            var postedPreviewTexture = previewData.PreviewTexture;
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested
                        || (requestId != 0 && !_previewRequestCoordinator.IsCurrent(requestId))
                        || currentId != texturePreviewIdCounter
                        || (!ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem)
                            && !ReferenceEquals(_dockedMaterialEditorItem, assetItem)))
                    {
                        return;
                    }

                    PreviewSession.IsLoading = false;
                    PreviewSession.UpdateShaderPreviewDiagnostic(pbrDiag);
                    currentPreviewTexture = postedPreviewTexture;
                    if (pbrSurface.HdrpLit != null)
                    {
                        OpenMaterialShaderPreview(previewData.InfoText, _ => HdrpLitPreview.CreateScene(pbrPayload),
                            pbrSurface.ShaderName, m_Material.version, isMaterial: true);
                        return;
                    }
                    if (GLPreviewControl != null)
                    {
                        GLPreviewControl.SetMaterialPbrPreview(pbrPayload);
                        GLPreviewControl.IsVisible = true;
                        HidePreviewGeometryControls();
                        GLPreviewControl.Focus();
                        ReapplyDockedMaterialEditorLivePreviewIfActive(assetItem);
                    }

                    ImagePreviewBox.IsVisible = false;
                    TextPreviewBox.IsVisible = false;
                    PreviewLabel.IsVisible = false;

                    var previewInfoText = pbrDiag.BuildOverlayHeader() + "\n\n" + previewData.InfoText;
                    if (baseDecodeUnavailable)
                    {
                        previewInfoText += "\nBase color texture decode unavailable; rendering scalar PBR approximation.";
                    }
                    if (materialPreviewWasDownscaled)
                    {
                        previewInfoText += $"\nPreview texture downscaled to {materialPreviewWidth}x{materialPreviewHeight}";
                    }
                    if (materialPreviewFromCache)
                    {
                        previewInfoText += "\nPreview texture loaded from cache";
                    }

                    SetPreviewInfoOverlay(previewInfoText);

                    if (postedPreviewTexture != null && !baseDecodeUnavailable)
                    {
                        UpdatePreviewCacheBadge(fromCache: materialPreviewFromCache, sourceKind: "material");
                        StatusStripUpdate($"Material preview loaded ({pbrDiag.BadgeLabel} - {pbrSurface.SubFamilyLabel}): {postedPreviewTexture.m_Name}");
                    }
                    else
                    {
                        ClearPreviewCacheBadge();
                        StatusStripUpdate($"Material preview loaded ({pbrDiag.BadgeLabel} - {pbrSurface.SubFamilyLabel}): {m_Material.m_Name}");
                    }
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Error, $"Material preview UI failed for {m_Material.m_Name}: {ex}");
                    if (currentId == texturePreviewIdCounter)
                    {
                        TextPreviewBox.Text = previewData.InfoText + "\n[Error showing preview texture: " + ex.Message + "]";
                        TextPreviewBox.IsVisible = true;
                        ImagePreviewBox.IsVisible = false;
                        ClearPreviewInfoOverlay();
                        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                        ClearPreviewCacheBadge();
                        StatusStripUpdate("Material preview UI error.");
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && (requestId == 0 || _previewRequestCoordinator.IsCurrent(requestId))
                    && currentId == texturePreviewIdCounter
                    && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                {
                    PreviewSession.IsLoading = false;
                    TextPreviewBox.Text = $"Material: {m_Material.m_Name}\n\n[Error loading material preview: {ex.Message}]";
                    TextPreviewBox.IsVisible = true;
                    ImagePreviewBox.IsVisible = false;
                    ClearPreviewInfoOverlay();
                    if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                    ClearPreviewCacheBadge();
                    StatusStripUpdate("Material preview error.");
                }
            });
        }
        finally
        {
            previewImage?.Dispose();
        }
    }

    private MaterialPbrTexturePayload? TryLoadSecondaryPbrTexturePayload(Texture2D? texture)
    {
        if (texture == null)
        {
            return null;
        }

        try
        {
            using var result = LoadTexturePreviewThumbnail(texture, MaxPbrSecondaryTextureDimension);
            return MaterialPbrTexturePayload.FromSkBitmap(result?.Image);
        }
        catch
        {
            return null;
        }
    }

    private MaterialPreviewData BuildMaterialPreviewData(Material material)
    {
        return new MaterialPreviewBuilder(
            assetsManager,
            ResolveMaterialForPreview,
            GetMaterialTextureSlot,
            FindTextureForMaterial).Build(material);
    }

    private void EnqueueMaterialLazyBackfill(Material material, Texture2D? resolvedMainTexture)
    {
        if (material.assetsFile == null || currentScanResult == null)
        {
            return;
        }

        var folderPath = GetCurrentCacheFolderPath();
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        var materialId = AssetHandle.BuildUniqueID(material.assetsFile, material.m_PathID);
        var displayMaterial = ResolveMaterialForPreview(material) ?? material;
        var previewMaterialId = displayMaterial.assetsFile != null
            ? AssetHandle.BuildUniqueID(displayMaterial.assetsFile, displayMaterial.m_PathID)
            : materialId;
        var mainSlotName = AssetStudio.Modding.SemanticGraphService.SelectMainTextureSlotNameForRelations(displayMaterial) ?? string.Empty;
        var mainTexId = resolvedMainTexture?.assetsFile != null
            ? AssetHandle.BuildUniqueID(resolvedMainTexture.assetsFile, resolvedMainTexture.m_PathID)
            : string.Empty;

        var backfill = new SemanticAssetRelations();
        var slotIndex = 0;
        foreach (var texEnv in displayMaterial.m_SavedProperties?.m_TexEnvs ?? Array.Empty<System.Collections.Generic.KeyValuePair<string, UnityTexEnv>>())
        {
            var texRef = texEnv.Value?.m_Texture;
            var texHandle = texRef != null && !texRef.IsNull
                ? FindTextureHandleForPPtr(displayMaterial, texRef)
                : null;
            var texId = texHandle?.UniqueID ?? string.Empty;
            var isMain = string.Equals(texEnv.Key, mainSlotName, StringComparison.OrdinalIgnoreCase);
            if (isMain && string.IsNullOrEmpty(mainTexId) && !string.IsNullOrEmpty(texId))
            {
                mainTexId = texId;
            }

            var scale = texEnv.Value?.m_Scale ?? new Vector2(1f, 1f);
            var offset = texEnv.Value?.m_Offset ?? new Vector2(0f, 0f);
            backfill.MaterialTextures.Add(new SemanticMaterialTextureRelation(
                materialId,
                previewMaterialId,
                texEnv.Key,
                slotIndex++,
                texId,
                texRef?.m_FileID ?? 0,
                texRef?.m_PathID ?? 0,
                !string.IsNullOrEmpty(texId),
                isMain,
                float.IsFinite(scale.X) ? scale.X : 1f,
                float.IsFinite(scale.Y) ? scale.Y : 1f,
                float.IsFinite(offset.X) ? offset.X : 0f,
                float.IsFinite(offset.Y) ? offset.Y : 0f,
                "lazy_backfill"));
        }

        var (r, g, b, a) = AssetStudio.Modding.SemanticGraphService.ExtractMaterialBaseColor(displayMaterial);
        var shaderName = displayMaterial.m_Shader != null && displayMaterial.m_Shader.TryGet(out var sh) && sh != null
            ? (sh.m_ParsedForm?.m_Name ?? sh.m_Name ?? string.Empty)
            : string.Empty;
        var parentId = !string.Equals(previewMaterialId, materialId, StringComparison.Ordinal)
            ? previewMaterialId
            : GetMaterialParentAssetIdForSemanticCache(material);

        backfill.MaterialCaches.Add(new SemanticMaterialCacheEntry(
            materialId,
            material.m_Name ?? string.Empty,
            parentId,
            mainTexId,
            mainSlotName,
            r,
            g,
            b,
            a,
            shaderName,
            slotIndex,
            "lazy_backfill"));

        EnqueueLazySemanticRelationsBackfill(backfill);
    }
}
