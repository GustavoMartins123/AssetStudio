#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview;

internal sealed record MaterialPreviewHostCallbacks(
    AssetsManager AssetsManager,
    SQLiteProjectIndexCache SqliteCache,
    ProjectScanResult? CurrentScanResult,
    string? CacheFolderPath,
    bool[] TextureChannels,
    int MaxCachedPreviewTextureDimension,
    Action<Material, CancellationToken> EnsureDependenciesLoaded,
    Func<Material, Material?> ResolveMaterialForPreview,
    Func<Material, string, Texture2D?> GetMaterialTextureSlot,
    Func<Material, Texture2D?> FindTextureForMaterial,
    Func<Material, PPtr<Texture>, AssetHandle?> FindTextureHandleForPPtr,
    Func<Material, string> GetMaterialParentAssetIdForSemanticCache,
    Action<SemanticAssetRelations?> EnqueueLazySemanticRelationsBackfill,
    Action<UnityObject?[]> SetActivePreviewDependencyFiles,
    Func<string, int, TexturePreviewImageResult?> TryLoadCachedTexturePreviewThumbnailByAssetId,
    Func<Texture2D, int, TexturePreviewImageResult?> LoadTexturePreviewThumbnail,
    Action<SKBitmap, bool[], int> ApplyPreviewChannelMask,
    Action<SKBitmap> MakeAlphaOnlyTextureVisible);

internal enum MaterialFallbackRenderOutcomeKind
{
    TextOnly,
    HdrpShaderScene,
    InteractivePbr
}

internal sealed record MaterialPreparationResult(
    MaterialPreviewData PreviewData,
    MaterialCacheEntryInfo? CachedEntry,
    bool ShouldOpenShaderPreview,
    bool AllowD3D11Fallback);

internal sealed record MaterialFallbackPreviewResult(
    MaterialFallbackRenderOutcomeKind Kind,
    ShaderPreviewDiagnosticInfo Diagnostic,
    string InfoText,
    string StatusText,
    string? OverlayInfoText = null,
    MaterialPbrPreviewPayload? PbrPayload = null,
    Texture2D? PreviewTexture = null,
    bool BaseDecodeUnavailable = false,
    bool MaterialPreviewFromCache = false,
    ShaderExecutionMode ExecutionMode = ShaderExecutionMode.ApproximateInterpretation,
    IReadOnlyList<ShaderVariantDiagnosticReport>? VariantDiagnostics = null);

internal sealed record ShaderFallbackPreparationResult(
    MaterialPbrSurface PbrSurface,
    ShaderPreviewDiagnosticInfo Diagnostic,
    string OverlayInfo,
    string StatusText,
    ShaderExecutionMode ExecutionMode = ShaderExecutionMode.ApproximateInterpretation,
    IReadOnlyList<ShaderVariantDiagnosticReport>? VariantDiagnostics = null);

internal enum ShaderPreviewChangeActionKind
{
    None,
    HideAnimationPlaybackOnly,
    ApplyStatus,
    InvokeFallback,
    ApplyError
}

internal sealed record ShaderPreviewChangeAction(
    ShaderPreviewChangeActionKind Kind,
    bool HideAnimationPlayback = false,
    ShaderPreviewDiagnosticInfo? Diagnostic = null,
    string? OverlayOrReportText = null,
    string? StatusText = null,
    bool ReapplyDockedMaterialEditor = false,
    bool StartAnimation = false,
    int AnimationFrames = 0,
    int AnimationFps = 0,
    Action<string>? FallbackHandler = null,
    string? ErrorText = null,
    ShaderExecutionMode ExecutionMode = ShaderExecutionMode.OriginalNative,
    IReadOnlyList<ShaderVariantDiagnosticReport>? VariantDiagnostics = null);

internal sealed record ComputeShaderInspectionOutcome(
    ComputeShaderInspectionReport Report,
    string StatusSummary,
    Exception? Exception = null);

internal sealed class MaterialShaderPreviewCoordinator
{
    internal const int ShaderAnimationFrames = 120;

    private static readonly UTF8Encoding ComputeExportUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private string _shaderPreviewInfo = string.Empty;
    private string _shaderPreviewShaderName = string.Empty;
    private int[]? _shaderPreviewUnityVersion;
    private bool _shaderPreviewIsMaterial;
    private Action<string>? _shaderPreviewFallbackHandler;

    internal void StartMaterialPreview(
        Material material,
        bool forceInteractivePbrForLiveEdit,
        MaterialPreviewHostCallbacks host,
        Func<bool> isRequestCurrent,
        Func<bool> isAssetSelected,
        Action<Action> dispatchToUi,
        Action<MaterialPreparationResult> openShaderPreviewOnUi,
        Action<MaterialFallbackPreviewResult> applyFallbackOnUi,
        Action<string, string, bool> showErrorOnUi,
        CancellationToken token)
    {
        StartMaterialPreview(
            material,
            forceInteractivePbrForLiveEdit,
            host,
            isRequestCurrent,
            isAssetSelected,
            dispatchToUi,
            openShaderPreviewOnUi,
            applyFallbackOnUi,
            showErrorOnUi,
            ExecutionContextToken.Empty,
            readCurrentExecutionContext: null,
            token);
    }

    internal void StartMaterialPreview(
        Material material,
        bool forceInteractivePbrForLiveEdit,
        MaterialPreviewHostCallbacks host,
        Func<bool> isRequestCurrent,
        Func<bool> isAssetSelected,
        Action<Action> dispatchToUi,
        Action<MaterialPreparationResult> openShaderPreviewOnUi,
        Action<MaterialFallbackPreviewResult> applyFallbackOnUi,
        Action<string, string, bool> showErrorOnUi,
        ExecutionContextToken executionContext,
        Func<ExecutionContextToken>? readCurrentExecutionContext,
        CancellationToken token)
    {
        bool IsStillCurrent() => isRequestCurrent() && IsExecutionContextCurrent(executionContext, readCurrentExecutionContext, token);

        AsyncTaskObserver.Observe(Task.Run(() =>
        {
            try
            {
                var prepared = PrepareMaterialPreview(material, forceInteractivePbrForLiveEdit, host, IsStillCurrent, token);
                if (prepared == null)
                {
                    return;
                }

                if (prepared.ShouldOpenShaderPreview)
                {
                    dispatchToUi(() =>
                    {
                        if (IsStillCurrent() && isAssetSelected())
                        {
                            openShaderPreviewOnUi(prepared);
                        }
                    });
                    return;
                }

                ExecuteMaterialFallbackPreview(
                    material,
                    prepared.PreviewData,
                    prepared.CachedEntry,
                    d3d11FailureReason: null,
                    host,
                    isErrorTargetCurrent: () => IsStillCurrent() && isAssetSelected(),
                    dispatchToUi,
                    applyFallbackOnUi,
                    showErrorOnUi,
                    token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Material preview failed for {material.m_Name}: {ex.Message}");
                dispatchToUi(() =>
                {
                    if (IsStillCurrent() && isAssetSelected())
                    {
                        showErrorOnUi(
                            $"Material: {material.m_Name}\n\n[Error loading material preview: {ex.Message}]",
                            "Material preview error.",
                            false);
                    }
                });
            }
        }, token), "MaterialShaderPreviewCoordinator.StartMaterialPreview");
    }

    private static bool IsExecutionContextCurrent(
        ExecutionContextToken executionContext,
        Func<ExecutionContextToken>? readCurrentExecutionContext,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (readCurrentExecutionContext == null || executionContext.IsEmpty)
        {
            return true;
        }

        return executionContext.HasTab
            ? ExecutionContextValidator.IsTabCurrent(executionContext, readCurrentExecutionContext, cancellationToken)
            : ExecutionContextValidator.IsSessionCurrent(executionContext, readCurrentExecutionContext, cancellationToken);
    }

    internal Action<string>? CreateD3D11MaterialFallbackHandler(
        Material material,
        MaterialPreparationResult prepared,
        Func<MaterialPreviewHostCallbacks> createHost,
        Func<(long FallbackId, long RequestId, CancellationToken Token)> beginFallbackRequest,
        Func<long, long, CancellationToken, bool> isErrorTargetCurrent,
        Action<Action> dispatchToUi,
        Action<MaterialFallbackPreviewResult, long, long, CancellationToken> applyFallbackOnUi,
        Action<string, string, bool> showErrorOnUi)
    {
        if (!prepared.AllowD3D11Fallback)
        {
            return null;
        }

        return d3d11Error =>
        {
            var (fallbackId, fallbackRequestId, fallbackToken) = beginFallbackRequest();
            StartMaterialFallbackPreviewAsync(
                material,
                prepared.PreviewData,
                prepared.CachedEntry,
                d3d11Error,
                createHost(),
                isErrorTargetCurrent: () => isErrorTargetCurrent(fallbackId, fallbackRequestId, fallbackToken),
                dispatchToUi: dispatchToUi,
                applyFallbackOnUi: result => applyFallbackOnUi(result, fallbackId, fallbackRequestId, fallbackToken),
                showErrorOnUi: showErrorOnUi,
                token: fallbackToken);
        };
    }

    internal void ApplyShaderLabFallback(
        AssetItem item,
        Shader shader,
        string shaderName,
        string? d3d11FailureReason,
        PreviewSessionViewModel previewSession,
        bool hasGlControl,
        Action<MaterialPbrPreviewPayload, string, string> renderPbrOnUi,
        Action hideGlAndOverlayOnUi,
        Func<(long RequestId, long PreviewVersion, CancellationToken Token)> beginAsyncRequest,
        Func<long, long, CancellationToken, bool> isCurrent,
        Func<bool> isSelected,
        Action<Action> dispatchToUi,
        Action<string, string> applyTextOnUi)
    {
        var prepared = PrepareShaderFallback(shader, shaderName, d3d11FailureReason);
        previewSession.UpdateShaderPreviewDiagnostic(prepared.Diagnostic);

        if (prepared.PbrSurface.CanRenderVisualPreview && hasGlControl)
        {
            previewSession.IsLoading = false;
            renderPbrOnUi(new MaterialPbrPreviewPayload(prepared.PbrSurface), prepared.OverlayInfo, prepared.StatusText);
            return;
        }

        hideGlAndOverlayOnUi();
        var (requestId, previewVersion, token) = beginAsyncRequest();
        StartShaderLabTextFallback(
            item,
            shader,
            shaderName,
            prepared.Diagnostic,
            previewSession,
            isCurrent: () => isCurrent(requestId, previewVersion, token),
            isSelected: isSelected,
            dispatchToUi: dispatchToUi,
            applyTextOnUi: applyTextOnUi,
            token: token);
    }

    internal void HandleShaderPreviewChanged(
        PreviewSessionViewModel previewSession,
        string? propertyName,
        Action hideAnimationPlayback,
        Action stopAndHideGl,
        Action<string, string, bool, bool, int, int> applyStatusUi,
        Action<string, string> applyErrorTextUi)
    {
        var action = EvaluateShaderPreviewPropertyChanged(previewSession.ShaderPreview, propertyName);
        switch (action.Kind)
        {
            case ShaderPreviewChangeActionKind.HideAnimationPlaybackOnly:
                hideAnimationPlayback();
                break;

            case ShaderPreviewChangeActionKind.ApplyStatus:
                previewSession.IsLoading = false;
                previewSession.UpdateShaderPreviewDiagnostic(action.Diagnostic);
                applyStatusUi(
                    action.OverlayOrReportText ?? string.Empty,
                    action.StatusText ?? string.Empty,
                    action.ReapplyDockedMaterialEditor,
                    action.StartAnimation,
                    action.AnimationFrames,
                    action.AnimationFps);
                break;

            case ShaderPreviewChangeActionKind.InvokeFallback:
                previewSession.IsLoading = false;
                stopAndHideGl();
                hideAnimationPlayback();
                action.FallbackHandler?.Invoke(action.ErrorText ?? string.Empty);
                break;

            case ShaderPreviewChangeActionKind.ApplyError:
                previewSession.IsLoading = false;
                stopAndHideGl();
                hideAnimationPlayback();
                previewSession.UpdateShaderPreviewDiagnostic(action.Diagnostic);
                previewSession.ShowTextPreview(action.OverlayOrReportText ?? string.Empty, previewSession.ActiveKind, previewSession.ActiveAsset);
                applyErrorTextUi(previewSession.TextContent, action.StatusText ?? string.Empty);
                break;
        }
    }

    internal void StartMaterialFallbackPreviewAsync(
        Material material,
        MaterialPreviewData previewData,
        MaterialCacheEntryInfo? cachedEntry,
        string? d3d11FailureReason,
        MaterialPreviewHostCallbacks host,
        Func<bool> isErrorTargetCurrent,
        Action<Action> dispatchToUi,
        Action<MaterialFallbackPreviewResult> applyFallbackOnUi,
        Action<string, string, bool> showErrorOnUi,
        CancellationToken token)
    {
        AsyncTaskObserver.Observe(Task.Run(() => ExecuteMaterialFallbackPreview(
            material,
            previewData,
            cachedEntry,
            d3d11FailureReason,
            host,
            isErrorTargetCurrent,
            dispatchToUi,
            applyFallbackOnUi,
            showErrorOnUi,
            token), token), "MaterialShaderPreviewCoordinator.MaterialFallbackPreview");
    }

    internal MaterialPreparationResult? PrepareMaterialPreview(
        Material material,
        bool forceInteractivePbrForLiveEdit,
        MaterialPreviewHostCallbacks host,
        Func<bool> isRequestStillCurrent,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var materialAssetId = material.assetsFile != null
            ? AssetHandle.BuildUniqueID(material.assetsFile, material.m_PathID)
            : string.Empty;
        var cachedEntry = TryLoadMaterialCacheEntry(materialAssetId, host);

        if (cachedEntry == null || string.IsNullOrWhiteSpace(cachedEntry.MainTextureAssetId))
        {
            TryPrepareMaterialDependencies(material, host, token);
        }

        token.ThrowIfCancellationRequested();
        var previewData = BuildMaterialPreviewData(material, host);
        if (!isRequestStillCurrent())
        {
            return null;
        }

        TryEnqueueMaterialLazyBackfill(material, materialAssetId, cachedEntry, previewData.PreviewTexture, host);

        bool shouldOpenShaderPreview = !forceInteractivePbrForLiveEdit
            && ShaderPreviewService.UsesShaderPreview(material.version);
        bool allowD3D11Fallback = GraphicsRouting.Current.Policy != ShaderTranslationPolicy.Require
            && !(material.version is [7000, 0, ..]
            && previewData.ResolvedShaderName == "GUI/Text Shader");

        return new MaterialPreparationResult(previewData, cachedEntry, shouldOpenShaderPreview, allowD3D11Fallback);
    }

    internal MaterialFallbackPreviewResult BuildMaterialFallbackPreview(
        Material material,
        MaterialPreviewData previewData,
        MaterialCacheEntryInfo? cachedEntry,
        string? d3d11FailureReason,
        MaterialPreviewHostCallbacks host,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pbrSurface = previewData.PbrSurface
            ?? MaterialPbrApproximationResolver.Resolve(material, previewData.ResolvedShaderName);

        if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require)
            return new MaterialFallbackPreviewResult(MaterialFallbackRenderOutcomeKind.TextOnly,
                ClassifyMaterialSurface(pbrSurface, material.version, d3d11FailureReason), previewData.InfoText,
                d3d11FailureReason ?? "The required shader translation is unavailable for this material.");
        bool canRenderVisual = pbrSurface.CanRenderVisualPreview || previewData.PreviewTexture != null;
        if (!canRenderVisual)
        {
            var basicDiag = ClassifyMaterialSurface(pbrSurface, material.version, d3d11FailureReason);
            return new MaterialFallbackPreviewResult(
                MaterialFallbackRenderOutcomeKind.TextOnly,
                basicDiag,
                previewData.InfoText,
                $"Material loaded ({basicDiag.BadgeLabel} — no previewable surface).");
        }

        host.SetActivePreviewDependencyFiles(
        [
            material,
            previewData.PreviewTexture,
            previewData.NormalTexture,
            previewData.MaskOrMetallicRoughnessTexture,
            previewData.OcclusionTexture,
            previewData.EmissionTexture,
            previewData.SpecularTexture,
            previewData.DetailAlbedoTexture,
            previewData.DetailNormalTexture,
            previewData.HeightTexture
        ]);

        var baseDecode = DecodeBaseColorTexture(previewData.PreviewTexture, cachedEntry, pbrSurface, host);
        if (baseDecode.Payload == null && !pbrSurface.CanRenderVisualPreview)
        {
            var basicDiag = ClassifyMaterialSurface(pbrSurface, material.version, d3d11FailureReason);
            return new MaterialFallbackPreviewResult(
                MaterialFallbackRenderOutcomeKind.TextOnly,
                basicDiag,
                previewData.InfoText,
                $"Material loaded ({basicDiag.BadgeLabel} — texture decode unavailable).");
        }

        var pbrPayload = BuildPbrPreviewPayload(material, previewData, pbrSurface, baseDecode.Payload, host, cancellationToken);
        var pbrDiag = ClassifyMaterialSurface(pbrSurface, material.version, d3d11FailureReason);

        if (pbrSurface.HdrpLit != null)
        {
            return new MaterialFallbackPreviewResult(
                MaterialFallbackRenderOutcomeKind.HdrpShaderScene,
                pbrDiag,
                previewData.InfoText,
                string.Empty,
                PbrPayload: pbrPayload,
                PreviewTexture: previewData.PreviewTexture,
                BaseDecodeUnavailable: baseDecode.DecodeUnavailable,
                MaterialPreviewFromCache: baseDecode.FromCache);
        }

        var overlayInfoText = FormatPbrOverlayInfoText(pbrDiag, previewData.InfoText, baseDecode);
        var statusTargetName = previewData.PreviewTexture != null && !baseDecode.DecodeUnavailable
            ? previewData.PreviewTexture.m_Name
            : material.m_Name;
        var statusText = $"Material preview loaded ({pbrDiag.BadgeLabel} - {pbrSurface.SubFamilyLabel}): {statusTargetName}";

        return new MaterialFallbackPreviewResult(
            MaterialFallbackRenderOutcomeKind.InteractivePbr,
            pbrDiag,
            previewData.InfoText,
            statusText,
            OverlayInfoText: overlayInfoText,
            PbrPayload: pbrPayload,
            PreviewTexture: previewData.PreviewTexture,
            BaseDecodeUnavailable: baseDecode.DecodeUnavailable,
            MaterialPreviewFromCache: baseDecode.FromCache);
    }

    internal MaterialPreviewData BuildMaterialPreviewData(Material material, MaterialPreviewHostCallbacks host)
    {
        return new MaterialPreviewBuilder(
            host.AssetsManager,
            host.ResolveMaterialForPreview,
            host.GetMaterialTextureSlot,
            host.FindTextureForMaterial).Build(material);
    }

    internal SemanticAssetRelations? BuildMaterialLazyBackfillRelations(
        Material material,
        Texture2D? resolvedMainTexture,
        MaterialPreviewHostCallbacks host)
    {
        if (material.assetsFile == null || host.CurrentScanResult == null || string.IsNullOrWhiteSpace(host.CacheFolderPath))
        {
            return null;
        }

        var materialId = AssetHandle.BuildUniqueID(material.assetsFile, material.m_PathID);
        var displayMaterial = host.ResolveMaterialForPreview(material) ?? material;
        var previewMaterialId = displayMaterial.assetsFile != null
            ? AssetHandle.BuildUniqueID(displayMaterial.assetsFile, displayMaterial.m_PathID)
            : materialId;
        var mainSlotName = AssetStudio.Modding.SemanticGraphService.SelectMainTextureSlotNameForRelations(displayMaterial) ?? string.Empty;
        var mainTexId = resolvedMainTexture?.assetsFile != null
            ? AssetHandle.BuildUniqueID(resolvedMainTexture.assetsFile, resolvedMainTexture.m_PathID)
            : string.Empty;

        var backfill = new SemanticAssetRelations();
        var slotIndex = AppendMaterialTextureBackfillRelations(
            backfill,
            displayMaterial,
            materialId,
            previewMaterialId,
            mainSlotName,
            ref mainTexId,
            host);

        var (r, g, b, a) = AssetStudio.Modding.SemanticGraphService.ExtractMaterialBaseColor(displayMaterial);
        var shaderName = displayMaterial.m_Shader != null && displayMaterial.m_Shader.TryGet(out var sh) && sh != null
            ? (sh.m_ParsedForm?.m_Name ?? sh.m_Name ?? string.Empty)
            : string.Empty;
        var parentId = !string.Equals(previewMaterialId, materialId, StringComparison.Ordinal)
            ? previewMaterialId
            : host.GetMaterialParentAssetIdForSemanticCache(material);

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

        return backfill;
    }

    internal static string ResolveShaderDisplayName(AssetItem item, Shader shader)
    {
        if (shader.m_ParsedForm?.m_Name is { } parsedName && !string.IsNullOrWhiteSpace(parsedName))
        {
            return parsedName;
        }

        if (!string.IsNullOrWhiteSpace(shader.m_Name))
        {
            return shader.m_Name;
        }

        return item.Name;
    }

    internal static bool UsesShaderPreview(int[] version)
        => ShaderPreviewService.UsesShaderPreview(version);

    internal static ShaderFallbackPreparationResult PrepareShaderFallback(
        Shader shader,
        string shaderName,
        string? d3d11FailureReason)
    {
        var pbrSurface = MaterialPbrApproximationResolver.ResolveFromShaderDefaults(shader, shaderName);
        var diagnostic = ShaderConversionClassifier.ClassifyPreviewFromSurface(
            pbrSurface,
            shader.version,
            OperatingSystem.IsWindows(),
            d3d11Rendered: false,
            isMaterialPreview: false,
            d3d11FailureReason: d3d11FailureReason,
            hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);

        var overlayInfo = diagnostic.BuildOverlayHeader()
            + Environment.NewLine
            + $"Execution mode: {ShaderExecutionMode.ApproximateInterpretation}"
            + (string.IsNullOrWhiteSpace(d3d11FailureReason) ? string.Empty : $"{Environment.NewLine}Fallback reason: {d3d11FailureReason}")
            + Environment.NewLine
            + Environment.NewLine
            + $"Shader: {shaderName}"
            + Environment.NewLine
            + pbrSurface.BuildSummaryBlock()
            + Environment.NewLine
            + Environment.NewLine
            + "Open the Dump tab to inspect full ShaderLab disassembly.";
        var statusText = $"Shader preview loaded ({diagnostic.BadgeLabel} - {pbrSurface.SubFamilyLabel}): {shaderName}";
        var variantReports = string.IsNullOrWhiteSpace(d3d11FailureReason)
            ? Array.Empty<ShaderVariantDiagnosticReport>()
            :
            [
                new ShaderVariantDiagnosticReport(
                    ShaderName: shaderName,
                    SubShaderIndex: -1,
                    PassName: string.Empty,
                    LightMode: string.Empty,
                    ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
                    SourceIrFormat: string.Empty,
                    TargetBackend: string.Empty,
                    MatchedKeywords: Array.Empty<string>(),
                    LocalKeywords: Array.Empty<string>(),
                    GlobalKeywords: Array.Empty<string>(),
                    DroppedKeywords: Array.Empty<string>(),
                    ShaderRequirements: 0,
                    Platform: string.Empty,
                    Incompatibilities:
                    [
                        new ShaderVariantIncompatibility(
                            ShaderResourceIncompatibilityKind.ValidationFailed,
                            shaderName,
                            Stage: "ShaderFallback",
                            Detail: d3d11FailureReason)
                    ],
                    Notes: [d3d11FailureReason])
            ];
        return new ShaderFallbackPreparationResult(
            pbrSurface,
            diagnostic,
            overlayInfo,
            statusText,
            ShaderExecutionMode.ApproximateInterpretation,
            variantReports);
    }

    internal static void StartShaderLabTextFallback(
        AssetItem item,
        Shader shader,
        string shaderName,
        ShaderPreviewDiagnosticInfo diagnostic,
        PreviewSessionViewModel previewSession,
        Func<bool> isCurrent,
        Func<bool> isSelected,
        Action<Action> dispatchToUi,
        Action<string, string> applyTextOnUi,
        CancellationToken token)
    {
        AsyncTaskObserver.Observe(Task.Run(() =>
        {
            try
            {
                var report = BuildShaderLabFallbackReport(
                    shader,
                    diagnostic,
                    PreviewSessionViewModel.MaxPreviewTextChars,
                    token);
                if (!isCurrent())
                {
                    return;
                }

                dispatchToUi(() =>
                {
                    if (!isCurrent() || !isSelected())
                    {
                        return;
                    }

                    previewSession.IsLoading = false;
                    previewSession.ShowTextPreview(report, PreviewSurfaceKind.Shader, item, truncate: false);
                    applyTextOnUi(previewSession.TextContent, $"Shader loaded ({diagnostic.BadgeLabel}): {shaderName}");
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"ShaderLab fallback text preview failed for {shaderName}: {ex.Message}");
            }
        }, token), "MaterialShaderPreviewCoordinator.ShaderLabTextFallback");
    }

    internal static string BuildShaderLabFallbackReport(
        Shader shader,
        ShaderPreviewDiagnosticInfo diagnostic,
        int maxPreviewTextChars,
        CancellationToken token)
    {
        string shaderLab;
        try
        {
            token.ThrowIfCancellationRequested();
            shaderLab = shader.ConvertPreview(maxPreviewTextChars, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            shaderLab = $"[ShaderLab conversion error: {ex.Message}]";
        }

        return diagnostic.BuildOverlayHeader()
            + Environment.NewLine
            + "--------------------------------------------------"
            + Environment.NewLine
            + Environment.NewLine
            + shaderLab;
    }

    internal void BeginShaderPreviewSession(
        string info,
        string? shaderName,
        int[]? unityVersion,
        bool isMaterial,
        Action<string>? fallbackOnD3D11Error)
    {
        _shaderPreviewInfo = info;
        _shaderPreviewShaderName = shaderName ?? string.Empty;
        _shaderPreviewUnityVersion = unityVersion;
        _shaderPreviewIsMaterial = isMaterial;
        _shaderPreviewFallbackHandler = fallbackOnD3D11Error;
    }

    internal ShaderPreviewChangeAction EvaluateShaderPreviewPropertyChanged(
        ShaderPreviewViewModel preview,
        string? propertyName)
    {
        if (propertyName == nameof(ShaderPreviewViewModel.IsActive) && !preview.IsActive)
        {
            return new ShaderPreviewChangeAction(
                ShaderPreviewChangeActionKind.HideAnimationPlaybackOnly,
                HideAnimationPlayback: true);
        }

        if (propertyName == nameof(ShaderPreviewViewModel.Status) && preview.Status is { } shaderName)
        {
            return BuildStatusChangeAction(preview, shaderName);
        }

        if (propertyName == nameof(ShaderPreviewViewModel.Error) && preview.Error is { } error)
        {
            return BuildErrorChangeAction(error);
        }

        return new ShaderPreviewChangeAction(ShaderPreviewChangeActionKind.None);
    }

    internal static RenderPipelineKind? DetectProjectRenderPipelineHint(
        bool hasSceneEnvironment,
        bool sceneUsesUniversalPipeline,
        string? sceneActiveRenderPipeline,
        string? projectSessionPipeline,
        string? currentAnalysisReportPipeline,
        string? currentAnalysisResultPipeline,
        RenderPipelineDescriptor? sceneDescriptor = null,
        RenderPipelineDescriptor? projectDescriptor = null,
        string? activeSceneSourcePath = null,
        string? assetSourcePath = null)
    {
        bool sceneMatchesAssetPlayer = string.IsNullOrWhiteSpace(activeSceneSourcePath)
            || string.IsNullOrWhiteSpace(assetSourcePath)
            || UnityPlayerScope.IsSamePlayer(activeSceneSourcePath, assetSourcePath);
        if (!sceneMatchesAssetPlayer)
        {
            hasSceneEnvironment = false;
            sceneUsesUniversalPipeline = false;
            sceneActiveRenderPipeline = null;
            sceneDescriptor = null;
        }

        if (projectDescriptor is { QualityOverrideActive: true, Family: not RenderPipelineFamily.Unknown }
            && sceneDescriptor is not { QualityOverrideActive: true, Family: not RenderPipelineFamily.Unknown })
        {
            return MapPipelineFamily(projectDescriptor.Family);
        }

        if (sceneDescriptor is { Family: not RenderPipelineFamily.Unknown })
        {
            return MapPipelineFamily(sceneDescriptor.Family);
        }

        if (hasSceneEnvironment)
        {
            if (RenderPipelineDetector.TryParseProjectPipelineHint(sceneActiveRenderPipeline, out var scenePipeline))
            {
                return scenePipeline;
            }

            if (sceneUsesUniversalPipeline)
            {
                return RenderPipelineKind.Urp;
            }
        }

        if (projectDescriptor is { Family: not RenderPipelineFamily.Unknown })
        {
            return MapPipelineFamily(projectDescriptor.Family);
        }

        string? detectedPipeline = FirstNonEmpty(
            projectSessionPipeline,
            currentAnalysisReportPipeline,
            currentAnalysisResultPipeline);
        if (RenderPipelineDetector.TryParseProjectPipelineHint(detectedPipeline, out var projectPipeline))
        {
            return projectPipeline;
        }

        return null;
    }

    internal static RenderPipelineKind? MapPipelineFamily(RenderPipelineFamily family) => family switch
    {
        RenderPipelineFamily.BuiltIn => RenderPipelineKind.BuiltIn,
        RenderPipelineFamily.Lwrp or RenderPipelineFamily.Urp => RenderPipelineKind.Urp,
        RenderPipelineFamily.Hdrp => RenderPipelineKind.Hdrp,
        RenderPipelineFamily.CustomSrp => RenderPipelineKind.CustomSrp,
        _ => null
    };

    internal static ShaderPreviewScene PrepareShaderScene(
        AssetsManager assetsManager,
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, UnityObject?> resolveAsset,
        CancellationToken token,
        RenderPipelineKind? projectPipelineHint = null)
    {
        using var evictionSuspension = assetsManager.LruCache.SuspendEviction();
        return ShaderPreviewService.Prepare(
            shader,
            material,
            loadExternalSources,
            resolveAsset,
            token,
            fallbackPipelineHint: projectPipelineHint);
    }

    internal static ShaderPreviewScene PrepareMaterialShaderScene(
        AssetsManager assetsManager,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, UnityObject?> resolveAsset,
        CancellationToken token,
        RenderPipelineKind? projectPipelineHint = null)
    {
        var source = material.assetsFile
            ?? throw new InvalidOperationException("The material has no serialized source.");
        var shader = ResolveShaderPreviewReference(
            material.m_Shader,
            source,
            loadExternalSources,
            resolveAsset,
            token);
        return PrepareShaderScene(
            assetsManager,
            shader,
            material,
            loadExternalSources,
            resolveAsset,
            token,
            projectPipelineHint);
    }

    internal static T ResolveShaderPreviewReference<T>(
        PPtr<T> reference,
        SerializedFile source,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, UnityObject?> resolveAsset,
        CancellationToken token)
        where T : UnityObject
    {
        return ShaderPreviewService.ResolveReference(
            reference,
            source,
            loadExternalSources,
            resolveAsset,
            token);
    }

    internal static ShaderPreviewScene CreateHdrpLitPreviewScene(MaterialPbrPreviewPayload payload)
        => HdrpLitPreview.CreateScene(payload);

    internal static void StartComputeShaderInspection(
        AssetItem assetItem,
        UnityObject asset,
        PreviewSessionViewModel previewSession,
        Func<bool> isCurrentAndSelected,
        Action<Action> dispatchToUi,
        Action<string> copyTextAction,
        Func<string, string, Task> exportFileAction,
        Action<string> applyUiOnLoaded,
        Action<string> logError,
        CancellationToken token)
    {
        AsyncTaskObserver.Observe(Task.Run(() =>
        {
            try
            {
                var outcome = InspectComputeShader(assetItem, asset, token);
                if (outcome.Exception != null)
                {
                    logError($"ComputeShader inspection failed for {assetItem.Name}: {outcome.Exception}");
                }

                dispatchToUi(() =>
                {
                    if (!isCurrentAndSelected())
                    {
                        return;
                    }

                    previewSession.ShowComputeShaderPreview(assetItem, outcome.Report, copyTextAction, exportFileAction);
                    applyUiOnLoaded(outcome.StatusSummary);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"ComputeShader preview dispatch failed for {assetItem.Name}: {ex}");
            }
        }, token), "MaterialShaderPreviewCoordinator.ComputeShaderInspection");
    }

    internal static async Task CopyComputeShaderTextAsync(
        string text,
        Func<bool> isClosing,
        IDialogService dialogService,
        Action<string> statusUpdate)
    {
        if (string.IsNullOrEmpty(text) || isClosing())
        {
            return;
        }

        if (await dialogService.CopyTextToClipboardAsync(text))
        {
            statusUpdate("Copied ComputeShader text to clipboard.");
        }
    }

    internal static async Task ExportComputeShaderFileAsync(
        string suggestedFileName,
        string content,
        string? exportFolderPath,
        Func<bool> isClosing,
        IDialogService dialogService,
        Action<Action> dispatchToUi,
        Action<string> saveExportFolder,
        Action<string> statusUpdate)
    {
        if (isClosing())
        {
            return;
        }

        var savePath = await dialogService.PickSaveFileAsync(
            CreateComputeShaderSaveRequest(suggestedFileName, exportFolderPath));
        if (string.IsNullOrWhiteSpace(savePath) || isClosing())
        {
            return;
        }

        await WriteComputeShaderFileAsync(savePath, content).ConfigureAwait(false);
        dispatchToUi(() =>
        {
            var dir = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                saveExportFolder(dir);
            }

            statusUpdate($"Exported ComputeShader to {savePath}");
        });
    }

    internal static ComputeShaderInspectionOutcome InspectComputeShader(
        AssetItem assetItem,
        UnityObject asset,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var report = ComputeShaderInspector.TryInspect(asset);
            token.ThrowIfCancellationRequested();

            string summary = report.Success
                ? (report.IsIncludeOnly
                    ? $"ComputeShader loaded (include-only): {report.Name}"
                    : $"ComputeShader loaded: {report.Name} ({report.Variants.Count} platform(s), {report.TotalUniqueVariantCount} variant(s))")
                : $"ComputeShader loaded with parse errors: {report.Name}";
            return new ComputeShaderInspectionOutcome(report, summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errorReport = new ComputeShaderInspectionReport(
                Success: false,
                Name: assetItem.Name,
                UnityVersion: asset.version ?? Array.Empty<int>(),
                EffectiveUnityVersion: asset.version ?? Array.Empty<int>(),
                ParsedWithTypeTreeFallback: false,
                BytesConsumed: 0L,
                TotalPayloadBytes: 0L,
                TrailingBytes: 0L,
                Variants: Array.Empty<ComputeShaderVariantReport>(),
                Diagnostics:
                [
                    new ComputeShaderDiagnostic(
                        ComputeShaderDiagnosticSeverity.Error,
                        "ComputeShaderInspectionException",
                        ex.Message)
                ]);
            return new ComputeShaderInspectionOutcome(
                errorReport,
                $"ComputeShader preview error: {ex.Message}",
                ex);
        }
    }

    internal static SaveFilePickerRequest CreateComputeShaderSaveRequest(
        string suggestedFileName,
        string? exportFolderPath)
    {
        return new SaveFilePickerRequest(
            title: "Export Reconstructed ComputeShader",
            suggestedFileName: suggestedFileName,
            defaultExtension: "compute",
            suggestedStartDirectory: exportFolderPath,
            fileTypeFilters:
            [
                new FileTypeFilterSpec("Unity Compute Shader (.compute)", "*.compute"),
                new FileTypeFilterSpec("HLSL Shader (.hlsl)", "*.hlsl"),
                new FileTypeFilterSpec("All files", "*.*")
            ]);
    }

    internal static Task WriteComputeShaderFileAsync(string savePath, string content)
        => WriteComputeShaderFileAsync(savePath, content, CancellationToken.None);

    internal static async Task WriteComputeShaderFileAsync(
        string savePath,
        string content,
        CancellationToken cancellationToken)
    {
        using var writeLease = await ResourceAccessCoordinator.Shared
            .AcquireWriteAsync(ResourceAccessCoordinator.ExportFileKey(savePath), cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(savePath, content, ComputeExportUtf8NoBom, cancellationToken).ConfigureAwait(false);
    }

    private void ExecuteMaterialFallbackPreview(
        Material material,
        MaterialPreviewData previewData,
        MaterialCacheEntryInfo? cachedEntry,
        string? d3d11FailureReason,
        MaterialPreviewHostCallbacks host,
        Func<bool> isErrorTargetCurrent,
        Action<Action> dispatchToUi,
        Action<MaterialFallbackPreviewResult> applyFallbackOnUi,
        Action<string, string, bool> showErrorOnUi,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = BuildMaterialFallbackPreview(
                material,
                previewData,
                cachedEntry,
                d3d11FailureReason,
                host,
                cancellationToken);
            dispatchToUi(() => applyFallbackOnUi(result));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            dispatchToUi(() =>
            {
                if (isErrorTargetCurrent())
                {
                    showErrorOnUi(
                        $"Material: {material.m_Name}\n\n[Error loading material preview: {ex.Message}]",
                        "Material preview error.",
                        true);
                }
            });
        }
    }

    private readonly record struct BaseColorDecodeResult(
        MaterialPbrTexturePayload? Payload,
        bool WasDownscaled,
        bool FromCache,
        int Width,
        int Height,
        bool DecodeUnavailable);

    private static MaterialCacheEntryInfo? TryLoadMaterialCacheEntry(
        string materialAssetId,
        MaterialPreviewHostCallbacks host)
    {
        if (!host.AssetsManager.LazyLoading
            || host.CurrentScanResult == null
            || string.IsNullOrWhiteSpace(materialAssetId)
            || string.IsNullOrWhiteSpace(host.CacheFolderPath))
        {
            return null;
        }

        var signature = host.SqliteCache.GetFolderSignature(host.CurrentScanResult);
        return host.SqliteCache.LoadMaterialCacheEntry(host.CacheFolderPath, signature, materialAssetId);
    }

    private static void TryPrepareMaterialDependencies(
        Material material,
        MaterialPreviewHostCallbacks host,
        CancellationToken token)
    {
        IDisposable? readLease = null;
        try
        {
            var sourcePath = !string.IsNullOrWhiteSpace(material.assetsFile?.originalPath)
                ? material.assetsFile!.originalPath
                : material.assetsFile?.fullName;
            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                readLease = ResourceAccessCoordinator.Shared.AcquireRead(ResourceAccessCoordinator.FileKey(sourcePath), token);
            }

            host.EnsureDependenciesLoaded(material, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to prepare material preview dependencies for {material.m_Name}: {ex.Message}");
        }
        finally
        {
            readLease?.Dispose();
        }
    }

    private void TryEnqueueMaterialLazyBackfill(
        Material material,
        string materialAssetId,
        MaterialCacheEntryInfo? cachedEntry,
        Texture2D? previewTexture,
        MaterialPreviewHostCallbacks host)
    {
        if (!host.AssetsManager.LazyLoading
            || host.CurrentScanResult == null
            || string.IsNullOrWhiteSpace(materialAssetId))
        {
            return;
        }

        bool needsBackfill = cachedEntry == null
            || (string.IsNullOrWhiteSpace(cachedEntry.MainTextureAssetId) && previewTexture != null);
        if (!needsBackfill)
        {
            return;
        }

        var backfill = BuildMaterialLazyBackfillRelations(material, previewTexture, host);
        if (backfill != null)
        {
            host.EnqueueLazySemanticRelationsBackfill(backfill);
        }
    }

    private static int AppendMaterialTextureBackfillRelations(
        SemanticAssetRelations backfill,
        Material displayMaterial,
        string materialId,
        string previewMaterialId,
        string mainSlotName,
        ref string mainTexId,
        MaterialPreviewHostCallbacks host)
    {
        var slotIndex = 0;
        var texEnvs = displayMaterial.m_SavedProperties?.m_TexEnvs
            ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>();
        foreach (var texEnv in texEnvs)
        {
            var texRef = texEnv.Value?.m_Texture;
            var texHandle = texRef != null && !texRef.IsNull
                ? host.FindTextureHandleForPPtr(displayMaterial, texRef)
                : null;
            var texId = texHandle?.UniqueID ?? string.Empty;
            var isMain = string.Equals(texEnv.Key, mainSlotName, StringComparison.OrdinalIgnoreCase);
            if (isMain && string.IsNullOrEmpty(mainTexId) && !string.IsNullOrEmpty(texId))
            {
                mainTexId = texId;
            }

            var scale = texEnv.Value?.m_Scale ?? new AssetStudio.Vector2(1f, 1f);
            var offset = texEnv.Value?.m_Offset ?? new AssetStudio.Vector2(0f, 0f);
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

        return slotIndex;
    }

    private static BaseColorDecodeResult DecodeBaseColorTexture(
        Texture2D? previewTexture,
        MaterialCacheEntryInfo? cachedEntry,
        MaterialPbrSurface pbrSurface,
        MaterialPreviewHostCallbacks host)
    {
        if (previewTexture == null)
        {
            return default;
        }

        TexturePreviewImageResult? previewImage = null;
        try
        {
            var cachedTexId = previewTexture.assetsFile != null
                ? AssetHandle.BuildUniqueID(previewTexture.assetsFile, previewTexture.m_PathID)
                : cachedEntry?.MainTextureAssetId ?? string.Empty;
            previewImage = !string.IsNullOrWhiteSpace(cachedTexId)
                ? host.TryLoadCachedTexturePreviewThumbnailByAssetId(cachedTexId, host.MaxCachedPreviewTextureDimension)
                : null;
            previewImage ??= host.LoadTexturePreviewThumbnail(previewTexture, host.MaxCachedPreviewTextureDimension);

            if (previewImage is not { Image: { } image })
            {
                return new BaseColorDecodeResult(null, false, false, 0, 0, DecodeUnavailable: true);
            }

            int validChannel = 0;
            for (int i = 0; i < 4; i++)
            {
                if (host.TextureChannels[i])
                {
                    validChannel++;
                }
            }

            if (validChannel != 4)
            {
                host.ApplyPreviewChannelMask(image, host.TextureChannels, validChannel);
            }
            else if (pbrSurface.AlphaMode == MaterialPbrAlphaMode.Opaque)
            {
                host.MakeAlphaOnlyTextureVisible(image);
            }

            var payload = MaterialPbrTexturePayload.FromSkBitmap(image);
            return new BaseColorDecodeResult(
                payload,
                previewImage.Downscaled,
                previewImage.FromCache,
                image.Width,
                image.Height,
                DecodeUnavailable: false);
        }
        finally
        {
            previewImage?.Dispose();
        }
    }

    private static MaterialPbrPreviewPayload BuildPbrPreviewPayload(
        Material material,
        MaterialPreviewData previewData,
        MaterialPbrSurface pbrSurface,
        MaterialPbrTexturePayload? baseColorPayload,
        MaterialPreviewHostCallbacks host,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reconstructed = previewData.ReconstructedMaterial ?? pbrSurface.Reconstructed;
        var normalPayload = TryLoadSecondaryPbrTexturePayload(
            previewData.NormalTexture,
            host,
            isNormalMap: true,
            normalDescriptor: reconstructed?.PrimaryNormalMap);
        cancellationToken.ThrowIfCancellationRequested();
        var maskSourceTex = previewData.MaskOrMetallicRoughnessTexture
            ?? (pbrSurface.Workflow == MaterialPbrWorkflow.SpecularGlossiness ? previewData.SpecularTexture : null);
        var maskPayload = TryLoadSecondaryPbrTexturePayload(maskSourceTex, host);
        cancellationToken.ThrowIfCancellationRequested();
        var occlusionPayload = TryLoadSecondaryPbrTexturePayload(previewData.OcclusionTexture, host);
        cancellationToken.ThrowIfCancellationRequested();
        var emissionPayload = TryLoadSecondaryPbrTexturePayload(previewData.EmissionTexture, host);
        cancellationToken.ThrowIfCancellationRequested();
        var detailAlbedoPayload = TryLoadSecondaryPbrTexturePayload(previewData.DetailAlbedoTexture, host);
        cancellationToken.ThrowIfCancellationRequested();
        var detailNormalPayload = TryLoadSecondaryPbrTexturePayload(
            previewData.DetailNormalTexture,
            host,
            isNormalMap: true,
            normalDescriptor: reconstructed?.DetailNormalMap);
        cancellationToken.ThrowIfCancellationRequested();
        var heightPayload = TryLoadSecondaryPbrTexturePayload(previewData.HeightTexture, host);
        cancellationToken.ThrowIfCancellationRequested();

        var hdrpMaps = LoadHdrpLitMaps(material, pbrSurface, host, cancellationToken);
        var diffusionProfile = pbrSurface.HdrpLit is
            { Feature: HdrpLitFeature.Subsurface or HdrpLitFeature.Translucent, DiffusionProfileHash: > 0 } sss
            ? SceneCameraReader.ReadMaterialDiffusionProfile(
                material.assetsFile ?? throw new InvalidOperationException("HDRP material has no serialized source."),
                sss.DiffusionProfileHash,
                cancellationToken)
            : (Scene3DHdrpDiffusionProfile?)null;

        return new MaterialPbrPreviewPayload(
            pbrSurface,
            baseColor: baseColorPayload,
            normal: normalPayload,
            maskOrMetallicRoughness: maskPayload,
            occlusion: occlusionPayload,
            emission: emissionPayload,
            materialSourceFileName: material.assetsFile?.fileName ?? string.Empty,
            materialPathId: material.m_PathID)
        {
            HdrpMaps = hdrpMaps,
            DiffusionProfile = diffusionProfile,
            MaterialAssetId = material.assetsFile == null
                ? string.Empty
                : AssetHandle.BuildUniqueID(material.assetsFile, material.m_PathID),
            DetailAlbedo = detailAlbedoPayload,
            DetailNormal = detailNormalPayload,
            Height = heightPayload
        };
    }

    private static MaterialPbrTexturePayload[] LoadHdrpLitMaps(
        Material material,
        MaterialPbrSurface pbrSurface,
        MaterialPreviewHostCallbacks host,
        CancellationToken cancellationToken)
    {
        if (pbrSurface.HdrpLit is not { Maps.Length: > 0 } lit)
        {
            return [];
        }

        var textures = MaterialPbrApproximationResolver.CollectEffectiveTexEnvs(material);
        return Array.ConvertAll(lit.Maps, map =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (textures.TryGetValue(map.Property, out var tex)
                && tex.m_Texture.TryGet(out var value)
                && value is Texture2D texture
                && TryLoadSecondaryPbrTexturePayload(texture, host) is { } payload)
            {
                return payload;
            }

            throw new InvalidOperationException($"Cannot read HDRP texture {map.Property}.");
        });
    }

    private static MaterialPbrTexturePayload? TryLoadSecondaryPbrTexturePayload(
        Texture2D? texture,
        MaterialPreviewHostCallbacks host,
        bool isNormalMap = false,
        NormalMapDescriptor? normalDescriptor = null)
    {
        if (texture == null)
        {
            return null;
        }

        try
        {
            int maxDim = host.MaxCachedPreviewTextureDimension > 0
                ? host.MaxCachedPreviewTextureDimension
                : Math.Max(1, Math.Max(texture.m_Width, texture.m_Height));

            if (isNormalMap)
            {
                using var rawImage = texture.ConvertToImage(flip: true, unpackNormalMap: false);
                if (rawImage == null)
                {
                    return null;
                }

                if (normalDescriptor?.Space != NormalMapSpace.ObjectSpace)
                {
                    var effectiveDescriptor = normalDescriptor != null
                        ? normalDescriptor with
                        {
                            Scale = 1f,
                            VerticalOrientation = NormalMapVerticalOrientation.OpenGLPositiveY,
                            SourceFormat = texture.m_TextureFormat
                        }
                        : NormalMapReconstruction.Classify(
                            texture.m_TextureFormat,
                            texture.m_Name,
                            normalScale: 1f,
                            explicitOrientation: NormalMapVerticalOrientation.OpenGLPositiveY);
                    Texture2DConverter.UnpackNormalMapBgra32(
                        rawImage.GetPixelSpan(),
                        effectiveDescriptor,
                        forceUnpack: true);
                }

                int maxSide = Math.Max(rawImage.Width, rawImage.Height);
                if (maxSide > maxDim)
                {
                    float scale = maxDim / (float)maxSide;
                    int width = Math.Max(1, (int)Math.Round(rawImage.Width * scale));
                    int height = Math.Max(1, (int)Math.Round(rawImage.Height * scale));
                    var resizedInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    using var resized = rawImage.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    return MaterialPbrTexturePayload.FromSkBitmap(resized ?? rawImage);
                }

                return MaterialPbrTexturePayload.FromSkBitmap(rawImage);
            }

            using var result = host.LoadTexturePreviewThumbnail(texture, maxDim);
            return MaterialPbrTexturePayload.FromSkBitmap(result?.Image);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to decode secondary PBR texture '{texture.m_Name}': {ex.Message}");
            return null;
        }
    }

    private static ShaderPreviewDiagnosticInfo ClassifyMaterialSurface(
        MaterialPbrSurface pbrSurface,
        int[]? unityVersion,
        string? d3d11FailureReason)
    {
        return ShaderConversionClassifier.ClassifyPreviewFromSurface(
            pbrSurface,
            unityVersion,
            OperatingSystem.IsWindows(),
            d3d11Rendered: false,
            isMaterialPreview: true,
            d3d11FailureReason: d3d11FailureReason,
            hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);
    }

    private static string FormatPbrOverlayInfoText(
        ShaderPreviewDiagnosticInfo diagnostic,
        string infoText,
        BaseColorDecodeResult baseDecode)
    {
        var text = diagnostic.BuildOverlayHeader() + "\n\n" + infoText;
        if (baseDecode.DecodeUnavailable)
        {
            text += "\nBase color texture decode unavailable; rendering scalar PBR approximation.";
        }

        if (baseDecode.WasDownscaled)
        {
            text += $"\nPreview texture downscaled to {baseDecode.Width}x{baseDecode.Height}";
        }

        if (baseDecode.FromCache)
        {
            text += "\nPreview texture loaded from cache";
        }

        return text;
    }

    private ShaderPreviewChangeAction BuildStatusChangeAction(ShaderPreviewViewModel preview, string shaderName)
    {
        bool renderedWithOpenGl = preview.BackendKind == ShaderPreviewBackendKind.OpenGL;
        var diagnostic = preview.HdrpLitSurface is { } surface
            ? ShaderConversionClassifier.ClassifyPreviewFromSurface(
                surface,
                _shaderPreviewUnityVersion,
                OperatingSystem.IsWindows(),
                d3d11Rendered: false,
                isMaterialPreview: true,
                renderedBackendName: preview.BackendName,
                renderPipelineLabel: "HDRP")
            : ShaderConversionClassifier.ClassifyPreview(
                string.IsNullOrWhiteSpace(shaderName) ? _shaderPreviewShaderName : shaderName,
                _shaderPreviewUnityVersion,
                OperatingSystem.IsWindows(),
                d3d11Rendered: !renderedWithOpenGl,
                hasPreviewTexture: false,
                isMaterialPreview: _shaderPreviewIsMaterial,
                hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable,
                renderedBackendName: preview.BackendName,
                renderedWithOpenGl: renderedWithOpenGl);

        var executionMode = preview.HdrpLitSurface != null
            ? ShaderExecutionMode.ApproximateInterpretation
            : ResolveSceneExecutionMode(preview);

        var overlayText = diagnostic.BuildOverlayHeader()
            + Environment.NewLine
            + $"Execution mode: {executionMode}"
            + (string.IsNullOrWhiteSpace(preview.FallbackReason)
                ? string.Empty
                : $"{Environment.NewLine}Fallback reason: {preview.FallbackReason}")
            + Environment.NewLine + Environment.NewLine
            + _shaderPreviewInfo
            + Environment.NewLine + Environment.NewLine
            + preview.PassDetails;

        return new ShaderPreviewChangeAction(
            ShaderPreviewChangeActionKind.ApplyStatus,
            Diagnostic: diagnostic,
            OverlayOrReportText: overlayText,
            StatusText: $"Shader preview loaded ({diagnostic.BadgeLabel}): {shaderName}",
            ReapplyDockedMaterialEditor: _shaderPreviewIsMaterial,
            StartAnimation: preview.IsAnimated,
            AnimationFrames: ShaderAnimationFrames,
            AnimationFps: ShaderPreviewService.FramesPerSecond,
            ExecutionMode: executionMode,
            VariantDiagnostics: preview.VariantDiagnostics);
    }

    private static ShaderExecutionMode ResolveSceneExecutionMode(ShaderPreviewViewModel preview)
    {
        if (preview.ExecutionMode is { } sceneMode)
        {
            if (sceneMode == ShaderExecutionMode.OriginalNative
                && preview.BackendKind.HasValue
                && preview.BackendKind != ShaderPreviewBackendKind.Direct3D11)
            {
                return ShaderExecutionMode.CompatibleTranslation;
            }
            if (sceneMode == ShaderExecutionMode.OriginalNative
                && preview.FallbackKind == ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback)
            {
                return ShaderExecutionMode.CompatibleTranslation;
            }
            return sceneMode;
        }

        if (preview.FallbackKind == ShaderPreviewFallbackKind.ApproximatedPbr)
        {
            return ShaderExecutionMode.ApproximateInterpretation;
        }
        if (preview.FallbackKind == ShaderPreviewFallbackKind.BasicFallback)
        {
            return ShaderExecutionMode.UnsupportedFallback;
        }
        if (preview.FallbackKind == ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback)
        {
            return ShaderExecutionMode.CompatibleTranslation;
        }
        return preview.BackendKind == ShaderPreviewBackendKind.Direct3D11
            ? ShaderExecutionMode.OriginalNative
            : ShaderExecutionMode.CompatibleTranslation;
    }

    private ShaderPreviewChangeAction BuildErrorChangeAction(string error)
    {
        var fallbackHandler = _shaderPreviewFallbackHandler;
        _shaderPreviewFallbackHandler = null;
        if (fallbackHandler != null && GraphicsRouting.Current.Policy != ShaderTranslationPolicy.Require)
        {
            return new ShaderPreviewChangeAction(
                ShaderPreviewChangeActionKind.InvokeFallback,
                HideAnimationPlayback: true,
                FallbackHandler: fallbackHandler,
                ErrorText: error);
        }

        var diagnostic = ShaderConversionClassifier.ClassifyPreview(
            _shaderPreviewShaderName,
            _shaderPreviewUnityVersion,
            OperatingSystem.IsWindows(),
            d3d11Rendered: false,
            hasPreviewTexture: false,
            isMaterialPreview: _shaderPreviewIsMaterial,
            d3d11FailureReason: error,
            hasNativeShaderBackend: ShaderPreviewRendererFactory.Default.IsAvailable);

        var report = diagnostic.BuildOverlayHeader()
            + Environment.NewLine
            + $"Execution mode: {ShaderExecutionMode.UnsupportedFallback}"
            + Environment.NewLine + Environment.NewLine
            + _shaderPreviewInfo
            + Environment.NewLine + Environment.NewLine
            + error;

        return new ShaderPreviewChangeAction(
            ShaderPreviewChangeActionKind.ApplyError,
            HideAnimationPlayback: true,
            Diagnostic: diagnostic,
            OverlayOrReportText: report,
            StatusText: $"{diagnostic.BadgeLabel}: {error}",
            ExecutionMode: ShaderExecutionMode.UnsupportedFallback,
            VariantDiagnostics:
            [
                new ShaderVariantDiagnosticReport(
                    ShaderName: _shaderPreviewShaderName,
                    SubShaderIndex: -1,
                    PassName: string.Empty,
                    LightMode: string.Empty,
                    ExecutionMode: ShaderExecutionMode.UnsupportedFallback,
                    SourceIrFormat: string.Empty,
                    TargetBackend: string.Empty,
                    MatchedKeywords: Array.Empty<string>(),
                    LocalKeywords: Array.Empty<string>(),
                    GlobalKeywords: Array.Empty<string>(),
                    DroppedKeywords: Array.Empty<string>(),
                    ShaderRequirements: 0,
                    Platform: string.Empty,
                    Incompatibilities:
                    [
                        new ShaderVariantIncompatibility(
                            ShaderResourceIncompatibilityKind.ValidationFailed,
                            _shaderPreviewShaderName,
                            Stage: "Preview",
                            Detail: error)
                    ],
                    Notes: [error])
            ]);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }
}
