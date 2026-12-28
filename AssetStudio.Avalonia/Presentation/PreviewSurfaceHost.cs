#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia.Presentation;

internal sealed class PreviewSurfaceHostAdapters
{
    public required IUiDispatcher UiDispatcher { get; init; }
    public required Func<bool> IsWindowClosingOrClosed { get; init; }
    public required Func<PreviewSessionViewModel> GetPreviewSession { get; init; }
    public Func<Image?>? GetImagePreviewBox { get; init; }
    public Func<TextBox?>? GetTextPreviewBox { get; init; }
    public Func<TextBlock?>? GetPreviewLabel { get; init; }
    public Func<TextureGLPreviewControl?>? GetTextureGlPreview { get; init; }
    public Func<MeshPreviewControl?>? GetGlPreviewControl { get; init; }
    public Func<Control?>? GetSceneGpuPreviewHost { get; init; }
    public Func<Control?>? GetSceneOverlayHost { get; init; }
    public Func<IDisposable, bool>? IsExternallyOwnedImage { get; init; }
    public Func<bool>? IsDisplayInfoEnabled { get; init; }
    public Func<bool>? IsLazyMode { get; init; }
    public Func<FontFamily>? GetMonospaceFontFamily { get; init; }
    public Action<string>? StatusStripUpdate { get; init; }
    public Action<string?>? SetPreviewInfoOverlay { get; init; }
    public Action? ClearPreviewInfoOverlay { get; init; }
    public Action? ClearPreviewCacheBadge { get; init; }
    public Action<bool, string?, bool>? UpdatePreviewCacheBadge { get; init; }
    public Action? TryApplyPendingWorkspaceTabPostLoadState { get; init; }
    public Action<string>? ClearPreview { get; init; }
    public Action<bool, bool, bool, bool>? PrepareSurfacesForSwitch { get; init; }
    public Action? SuspendActiveSurface { get; init; }
    public Action? ResumeActiveSurface { get; init; }

    // Interactive coordinator handoffs for rich built-in surfaces
    public Action<AssetItem, Texture2D>? PresentTexture2D { get; init; }
    public Action<AssetItem, Texture2DArrayConverter>? PresentTextureArray { get; init; }
    public Action<AssetItem, Sprite>? PresentSprite { get; init; }
    public Action<AssetItem, AssetStudio.Font>? PresentFontLazy { get; init; }
    public Action<AssetItem, AudioClip>? PresentAudioClip { get; init; }
    public Action<AssetItem?, string, string, string, double, string, string, string>? PresentExternalAudioFile { get; init; }
    public Action<AssetItem, TextAssetEmbeddedAudioPlan>? PresentEmbeddedAudioPlan { get; init; }
    public Action<AssetItem, VideoClip>? PresentVideoClip { get; init; }
    public Action<AssetItem, VideoPlayer>? PresentVideoPlayer { get; init; }
    public Action<AssetItem, VideoPlayer, VideoClip>? PresentVideoPlayerWithClip { get; init; }
    public Action<AssetItem, MovieTexture>? PresentMovieTexture { get; init; }
    public Action<AssetItem, TextAsset, byte[], TextAssetFormatDetectionResult>? PresentEmbeddedVideo { get; init; }
    public Action<AssetItem, string, byte[], string, string, string, string, string, string, string?, bool>? PresentExternalVideoBytes { get; init; }
    public Action<AssetItem?, string, string, string, string, string, string, string, string, string?, bool>? PresentExternalVideoFile { get; init; }
    public Action<AssetItem, TextAssetPreviewResult>? PresentDialogueCards { get; init; }
    public Action<AssetItem, MonoBehaviour, string>? PresentMonoBehaviourLazy { get; init; }
    public Action<AssetItem, MonoScript>? PresentMonoScript { get; init; }
    public Action<AssetItem, Mesh>? PresentMesh { get; init; }
    public Action<AssetItem, GameObject, string>? PresentGameObject3D { get; init; }
    public Action<AssetItem, Object, string>? PresentPrefab3D { get; init; }
    public Action<Object>? PresentAnimatorGraph { get; init; }
    public Action<AnimationClip>? PresentAnimationClip { get; init; }
    public Action<Avatar>? PresentAvatar { get; init; }
    public Action<AssetItem, Material>? PresentMaterial { get; init; }
    public Action<AssetItem, Shader>? PresentShader { get; init; }
    public Action<AssetItem, Object>? PresentComputeShader { get; init; }
    public Action<AssetItem, Object>? PresentUiObject { get; init; }
    public Func<AssetItem, MonoBehaviour, bool>? TryPresentUiMonoBehaviour { get; init; }
    public Action<AssetItem, Object>? PresentParticleObject { get; init; }
    public Action<AssetItem, Live2DPreviewPresentationPayload>? PresentLive2DBundle { get; init; }
    public Action<Scene3DPreviewSnapshot, bool>? PresentUnified3DSnapshot { get; init; }
    public Action<AssetItem, Object, string>? PresentDefaultDump { get; init; }
    public Action<AssetItem?, PreviewPresentationModel>? OnCustomPresentationApplied { get; init; }
}

internal sealed class PreviewSurfaceHost : IPreviewSurfaceHost, IDisposable
{
    private readonly record struct ActiveRequestContext(AssetItem? AssetItem, Object? AssetObject, string FbxHeader);

    private readonly PreviewSurfaceHostAdapters _adapters;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ConcurrentDictionary<string, ActiveRequestContext> _activeRequests = new(StringComparer.Ordinal);
    private int _disposed;
    private int _activeSurfaceKind = (int)PreviewSurfaceKind.None;
    private long _executedUiMutationCount;
    private long _blockedPostCloseMutationCount;

    public PreviewSurfaceHost(PreviewSurfaceHostAdapters adapters)
    {
        _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
        _uiDispatcher = adapters.UiDispatcher ?? throw new ArgumentException("UiDispatcher cannot be null.", nameof(adapters));
    }

    public bool IsClosingOrClosed =>
        Volatile.Read(ref _disposed) != 0 || _adapters.IsWindowClosingOrClosed();

    public PreviewSurfaceKind ActiveSurfaceKind =>
        (PreviewSurfaceKind)Volatile.Read(ref _activeSurfaceKind);

    internal long ExecutedUiMutationCount => Interlocked.Read(ref _executedUiMutationCount);
    internal long BlockedPostCloseMutationCount => Interlocked.Read(ref _blockedPostCloseMutationCount);

    public bool PostIfCurrent(PreviewSession session, Action action)
    {
        if (session == null || action == null)
        {
            return false;
        }

        if (IsClosingOrClosed)
        {
            Interlocked.Increment(ref _blockedPostCloseMutationCount);
            return false;
        }

        if (!session.IsCurrentAndUsable)
        {
            return false;
        }

        _uiDispatcher.Post(() =>
        {
            if (IsClosingOrClosed)
            {
                Interlocked.Increment(ref _blockedPostCloseMutationCount);
                return;
            }

            if (!session.IsCurrentAndUsable)
            {
                return;
            }

            Interlocked.Increment(ref _executedUiMutationCount);
            action();
        }, UiDispatchPriority.Normal);

        return true;
    }

    public async ValueTask<bool> InvokeIfCurrentAsync(
        PreviewSession session,
        Action action,
        CancellationToken cancellationToken = default)
    {
        if (session == null || action == null || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (IsClosingOrClosed)
        {
            Interlocked.Increment(ref _blockedPostCloseMutationCount);
            return false;
        }

        if (!session.IsCurrentAndUsable)
        {
            return false;
        }

        return await _uiDispatcher.InvokeAsync(() =>
        {
            if (IsClosingOrClosed)
            {
                Interlocked.Increment(ref _blockedPostCloseMutationCount);
                return false;
            }

            if (cancellationToken.IsCancellationRequested || !session.IsCurrentAndUsable)
            {
                return false;
            }

            Interlocked.Increment(ref _executedUiMutationCount);
            action();
            return true;
        }, UiDispatchPriority.Normal).ConfigureAwait(false);
    }

    public async Task<PreviewExecutionResult> ExecuteRequestAsync(
        PreviewPipelineRunner runner,
        PreviewResolutionRequest request,
        PreviewCapabilityContext capabilityContext,
        IReadOnlyDictionary<string, object?>? services = null,
        string? fbxHeader = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(capabilityContext);

        string contextKey = BuildRequestContextKey(request.Identity);
        string resolvedHeader = fbxHeader
            ?? (request.AssetItem != null ? PreviewCoordinator.BuildFbxSubAssetHeader(request.AssetItem) : string.Empty);
        var contextEntry = new ActiveRequestContext(request.AssetItem, request.AssetObject, resolvedHeader);
        _activeRequests[contextKey] = contextEntry;

        try
        {
            return await runner.ExecuteAsync(
                request,
                capabilityContext,
                this,
                services,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _activeRequests.TryRemove(new KeyValuePair<string, ActiveRequestContext>(contextKey, contextEntry));
        }
    }

    public ValueTask<bool> PresentAsync(
        PreviewSession session,
        PreviewPresentationModel presentation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(presentation);

        return InvokeIfCurrentAsync(
            session,
            () => PresentOnUiThread(session, presentation),
            cancellationToken);
    }

    public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
    {
        if (IsClosingOrClosed)
        {
            Interlocked.Increment(ref _blockedPostCloseMutationCount);
            return;
        }

        void ExecuteClear()
        {
            if (IsClosingOrClosed)
            {
                Interlocked.Increment(ref _blockedPostCloseMutationCount);
                return;
            }

            Volatile.Write(ref _activeSurfaceKind, (int)PreviewSurfaceKind.None);
            ClearImageSource();

            if (_adapters.ClearPreview != null)
            {
                _adapters.ClearPreview(placeholderTitle ?? PreviewSessionViewModel.DefaultPlaceholderTitle);
                return;
            }

            HideAllVisualSurfaces(hideTextureGl: true);
            var previewSession = _adapters.GetPreviewSession();
            previewSession.ActivateSurface(
                PreviewSurfaceKind.None,
                asset: null,
                title: placeholderTitle ?? PreviewSessionViewModel.DefaultPlaceholderTitle,
                isLoading: false);
        }

        if (_uiDispatcher.CheckAccess())
        {
            ExecuteClear();
        }
        else
        {
            _uiDispatcher.Post(ExecuteClear, UiDispatchPriority.Normal);
        }
    }

    public void SuspendActiveSurface()
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        _adapters.SuspendActiveSurface?.Invoke();
    }

    public void ResumeActiveSurface()
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        _adapters.ResumeActiveSurface?.Invoke();
    }

    public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
    {
        PostIfCurrent(session, () =>
        {
            var previewSession = _adapters.GetPreviewSession();
            previewSession.IsLoading = isLoading;
            if (statusText != null)
            {
                previewSession.LoadingStatusText = statusText;
            }
        });
    }

    public void ReplaceImageSource(IImage? next, bool showImageBox)
    {
        var imageBox = _adapters.GetImagePreviewBox?.Invoke();
        if (IsClosingOrClosed)
        {
            Interlocked.Increment(ref _blockedPostCloseMutationCount);
            DisposeIfUnowned(next as IDisposable, _adapters.IsExternallyOwnedImage);
            return;
        }

        if (imageBox == null)
        {
            DisposeIfUnowned(next as IDisposable, _adapters.IsExternallyOwnedImage);
            return;
        }

        ReplaceDisposableValue(
            getter: () => imageBox.Source,
            setter: value => imageBox.Source = value,
            next: next,
            isExternallyOwned: _adapters.IsExternallyOwnedImage);

        imageBox.IsVisible = showImageBox && next != null;
    }

    public void ClearImageSource()
    {
        var imageBox = _adapters.GetImagePreviewBox?.Invoke();
        if (imageBox == null)
        {
            return;
        }

        ReplaceDisposableValue(
            getter: () => imageBox.Source,
            setter: value => imageBox.Source = value,
            next: null,
            isExternallyOwned: _adapters.IsExternallyOwnedImage);

        imageBox.IsVisible = false;
    }

    public void HideAllVisualSurfaces(
        bool hideTextureGl = true,
        bool hideGlControl = true,
        bool clearImageBitmap = false,
        bool clearInfoOverlay = false)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        var textBox = _adapters.GetTextPreviewBox?.Invoke();
        if (textBox != null)
        {
            textBox.IsVisible = false;
        }

        if (clearImageBitmap)
        {
            ClearImageSource();
        }
        else if (_adapters.GetImagePreviewBox?.Invoke() is { } img)
        {
            img.IsVisible = false;
        }

        if (hideGlControl && _adapters.GetGlPreviewControl?.Invoke() is { } gl)
        {
            gl.IsVisible = false;
        }

        if (hideGlControl && _adapters.GetSceneGpuPreviewHost?.Invoke() is { } gpuHost)
        {
            gpuHost.IsVisible = false;
        }

        if (hideGlControl && _adapters.GetSceneOverlayHost?.Invoke() is { } overlayHost)
        {
            overlayHost.IsVisible = false;
        }

        if (hideTextureGl && _adapters.GetTextureGlPreview?.Invoke() is { } texGl)
        {
            texGl.IsVisible = false;
        }

        if (_adapters.GetPreviewLabel?.Invoke() is { } label)
        {
            label.IsVisible = false;
        }

        if (clearInfoOverlay)
        {
            _adapters.ClearPreviewInfoOverlay?.Invoke();
        }
    }

    public void ResetSurfaceHostState(
        bool keepGlControlVisible = false,
        bool keepAudioSession = false,
        bool keepVideoSession = false,
        bool keepAvatarCompositeBuffers = false)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        ClearImageSource();
        _adapters.PrepareSurfacesForSwitch?.Invoke(
            keepGlControlVisible,
            keepAudioSession,
            keepVideoSession,
            keepAvatarCompositeBuffers);
    }

    public static void ReplaceDisposableValue<TSource>(
        Func<TSource?> getter,
        Action<TSource?> setter,
        TSource? next,
        Func<IDisposable, bool>? isExternallyOwned = null)
        where TSource : class
    {
        ArgumentNullException.ThrowIfNull(getter);
        ArgumentNullException.ThrowIfNull(setter);

        var previous = getter() as IDisposable;
        setter(next);

        if (previous != null
            && !ReferenceEquals(previous, next)
            && (isExternallyOwned == null || !isExternallyOwned(previous)))
        {
            DisposeSafely(previous);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _activeSurfaceKind, (int)PreviewSurfaceKind.None);
        _activeRequests.Clear();

        try
        {
            if (_uiDispatcher.CheckAccess())
            {
                ClearImageSource();
            }
        }
        catch
        {
        }
    }

    private void PresentOnUiThread(PreviewSession session, PreviewPresentationModel presentation)
    {
        Volatile.Write(ref _activeSurfaceKind, (int)presentation.SurfaceKind);

        var previewSession = _adapters.GetPreviewSession();
        _activeRequests.TryGetValue(BuildRequestContextKey(session.Identity), out var activeReq);
        var assetItem = ExtractAssetItem(presentation) ?? activeReq.AssetItem;
        var assetObject = ExtractAssetObject(presentation) ?? activeReq.AssetObject;
        var fbxHeader = ExtractFbxHeader(presentation, assetItem, activeReq.FbxHeader);
        bool isLazyMode = _adapters.IsLazyMode?.Invoke() == true;

        bool handledByInteractiveCoordinator = TryPresentStructuredPayload(
            presentation,
            previewSession,
            assetItem,
            assetObject,
            fbxHeader,
            isLazyMode,
            out bool deferredToAsyncHost);

        if (!handledByInteractiveCoordinator)
        {
            PresentGenericPresentationModel(presentation, previewSession, assetItem);
        }

        if (deferredToAsyncHost)
        {
            session.SetCompletionDeferredToHost(true);
        }

        if (presentation.FromCache || presentation.MaterialsLoading)
        {
            _adapters.UpdatePreviewCacheBadge?.Invoke(
                presentation.FromCache,
                presentation.SourceKind,
                presentation.MaterialsLoading);
        }

        _adapters.OnCustomPresentationApplied?.Invoke(assetItem!, presentation);
        if (!deferredToAsyncHost)
        {
            _adapters.TryApplyPendingWorkspaceTabPostLoadState?.Invoke();
        }
    }

    private bool TryPresentStructuredPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        Object? assetObject,
        string fbxHeader,
        bool isLazyMode,
        out bool deferredToAsyncHost)
    {
        deferredToAsyncHost = false;

        switch (presentation.Payload)
        {
            case SdkExtensionPreviewPayload sdkPayload:
                PresentSdkExtensionPayload(presentation, previewSession, assetItem, sdkPayload);
                return true;

            case ExternalMiddlewarePreviewPayload extPayload:
                deferredToAsyncHost = PresentExternalMiddlewarePayload(presentation, previewSession, assetItem, extPayload);
                return true;

            case SpriteAtlasPreviewPayload atlasPayload:
                PresentSpriteAtlasPayload(presentation, previewSession, assetItem, atlasPayload);
                return true;

            case TerrainPreviewPayload terrainPayload:
                PresentTerrainPayload(presentation, previewSession, assetItem, terrainPayload);
                return true;

            case SkinnedMeshPreviewPayload skinnedPayload:
                deferredToAsyncHost = PresentSkinnedMeshPayload(presentation, previewSession, assetItem, skinnedPayload);
                return true;

            case UiToolkitPreviewPayload uiToolkitPayload:
                if (uiToolkitPayload.RenderedPreviewBitmap != null)
                {
                    PresentSkBitmapOnImageSurface(
                        previewSession,
                        PreviewSurfaceKind.UiToolkit,
                        assetItem,
                        presentation.Title,
                        presentation.Subtitle,
                        uiToolkitPayload.RenderedPreviewBitmap,
                        uiToolkitPayload.SummaryText,
                        $"UI Toolkit preview loaded: {presentation.Title} ({uiToolkitPayload.Kind})");
                    if (_adapters.GetTextPreviewBox?.Invoke() is { } uiTextBox)
                    {
                        uiTextBox.FontFamily = _adapters.GetMonospaceFontFamily?.Invoke() ?? FontFamily.Default;
                        uiTextBox.FontSize = 13;
                        uiTextBox.Text = uiToolkitPayload.FormattedContent ?? string.Empty;
                        uiTextBox.IsVisible = false;
                    }
                    return true;
                }

                PresentTextDocument(
                    previewSession,
                    PreviewSurfaceKind.UiToolkit,
                    assetItem,
                    presentation.Title,
                    presentation.Subtitle,
                    uiToolkitPayload.FormattedContent,
                    uiToolkitPayload.SummaryText,
                    useMonospace: true,
                    statusText: $"UI Toolkit preview loaded: {presentation.Title} ({uiToolkitPayload.Kind})");
                return true;

            case TextMeshProPreviewPayload tmpPayload:
                deferredToAsyncHost = PresentTextMeshProPayload(presentation, previewSession, assetItem, tmpPayload, fbxHeader);
                return true;

            case Live2DPreviewPresentationPayload live2DPayload:
                PresentLive2DPayload(presentation, previewSession, assetItem, live2DPayload);
                return true;

            case TexturePreviewPayload texPayload:
                if (assetItem != null && texPayload.Texture != null && _adapters.PresentTexture2D != null)
                {
                    _adapters.PresentTexture2D(assetItem, texPayload.Texture);
                    deferredToAsyncHost = true;
                    return true;
                }

                if (texPayload.Bitmap != null)
                {
                    PresentSkBitmapOnImageSurface(
                        previewSession,
                        PreviewSurfaceKind.Texture,
                        assetItem,
                        presentation.Title,
                        presentation.Subtitle,
                        texPayload.Bitmap,
                        texPayload.InfoText,
                        $"Texture preview loaded: {presentation.Title}");
                    return true;
                }

                return false;

            case TextureArrayPreviewPayload arrPayload:
                if (assetItem != null && arrPayload.Converter != null && _adapters.PresentTextureArray != null)
                {
                    _adapters.PresentTextureArray(assetItem, arrPayload.Converter);
                    deferredToAsyncHost = true;
                    return true;
                }

                if (arrPayload.Bitmap != null)
                {
                    PresentSkBitmapOnImageSurface(
                        previewSession,
                        PreviewSurfaceKind.Texture,
                        assetItem,
                        presentation.Title,
                        presentation.Subtitle,
                        arrPayload.Bitmap,
                        arrPayload.InfoText,
                        $"Texture array preview loaded: {presentation.Title}");
                    return true;
                }

                return false;

            case SpritePreviewPayload spritePayload:
                if (assetItem != null && spritePayload.Sprite != null && _adapters.PresentSprite != null)
                {
                    _adapters.PresentSprite(assetItem, spritePayload.Sprite);
                    deferredToAsyncHost = true;
                    return true;
                }

                if (spritePayload.Bitmap != null)
                {
                    PresentSkBitmapOnImageSurface(
                        previewSession,
                        PreviewSurfaceKind.Sprite,
                        assetItem,
                        presentation.Title,
                        presentation.Subtitle,
                        spritePayload.Bitmap,
                        spritePayload.InfoText,
                        $"Sprite preview loaded: {presentation.Title}");
                    return true;
                }

                return false;

            case FontPreviewPayload fontPayload:
                deferredToAsyncHost = PresentFontPayload(presentation, previewSession, assetItem, fontPayload, isLazyMode);
                return true;

            case TextAssetPreviewPayload textAssetPayload:
                deferredToAsyncHost = PresentTextAssetPayload(presentation, previewSession, assetItem, textAssetPayload);
                return true;

            case AudioPreviewPayload audioPayload:
                if (assetItem != null && audioPayload.AudioClip != null && _adapters.PresentAudioClip != null)
                {
                    HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
                    previewSession.ActivateSurface(PreviewSurfaceKind.Audio, assetItem, title: presentation.Title, metadataSummary: presentation.MetadataSummary, isLoading: false);
                    _adapters.PresentAudioClip(assetItem, audioPayload.AudioClip);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case VideoPreviewPayload videoPayload:
                if (TryPresentVideoPayload(assetItem, videoPayload))
                {
                    if (_adapters.GetPreviewLabel?.Invoke() is { } previewLabel)
                    {
                        previewLabel.IsVisible = false;
                    }

                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case StructuredMonoBehaviourPreviewPayload mbPayload:
                deferredToAsyncHost = PresentStructuredMonoBehaviourPayload(presentation, previewSession, assetItem, mbPayload, fbxHeader, isLazyMode);
                return true;

            case MonoScriptPreviewPayload scriptPayload:
                if (assetItem != null && scriptPayload.MonoScript != null && _adapters.PresentMonoScript != null)
                {
                    _adapters.PresentMonoScript(assetItem, scriptPayload.MonoScript);
                    deferredToAsyncHost = true;
                    return true;
                }

                PresentTextDocument(
                    previewSession,
                    PreviewSurfaceKind.Text,
                    assetItem,
                    presentation.Title,
                    presentation.Subtitle,
                    scriptPayload.SourceCode,
                    presentation.MetadataSummary,
                    useMonospace: true,
                    statusText: $"Script loaded: {presentation.Title}");
                return true;

            case MeshPreviewPresentationPayload:
                if (assetItem != null && assetObject is Mesh mesh && _adapters.PresentMesh != null)
                {
                    _adapters.PresentMesh(assetItem, mesh);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case GameObjectPrefabPresentationPayload:
                if (assetItem != null && assetObject is GameObject go && _adapters.PresentGameObject3D != null)
                {
                    _adapters.PresentGameObject3D(assetItem, go, fbxHeader);
                    deferredToAsyncHost = true;
                    return true;
                }

                if (assetItem != null && assetObject != null && _adapters.PresentPrefab3D != null)
                {
                    _adapters.PresentPrefab3D(assetItem, assetObject, fbxHeader);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case AnimatorPreviewPresentationPayload:
                if (assetObject != null && _adapters.PresentAnimatorGraph != null)
                {
                    _adapters.PresentAnimatorGraph(assetObject);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case AnimationClipPresentationPayload:
                if (assetObject is AnimationClip clip && _adapters.PresentAnimationClip != null)
                {
                    _adapters.PresentAnimationClip(clip);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case AvatarPreviewPresentationPayload:
                if (assetObject is Avatar avatar && _adapters.PresentAvatar != null)
                {
                    _adapters.PresentAvatar(avatar);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case MaterialPreviewPresentationPayload:
                if (assetItem != null && assetObject is Material mat && _adapters.PresentMaterial != null)
                {
                    _adapters.PresentMaterial(assetItem, mat);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case ShaderPreviewPresentationPayload:
                if (assetItem != null && assetObject is Shader shader && _adapters.PresentShader != null)
                {
                    _adapters.PresentShader(assetItem, shader);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case ComputeShaderPreviewPresentationPayload:
                if (assetItem != null && assetObject != null && _adapters.PresentComputeShader != null)
                {
                    _adapters.PresentComputeShader(assetItem, assetObject);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case UiCanvasPreviewPresentationPayload uiPayload:
                if (assetItem != null && assetObject is MonoBehaviour uiMb && _adapters.TryPresentUiMonoBehaviour != null
                    && _adapters.TryPresentUiMonoBehaviour(assetItem, uiMb))
                {
                    deferredToAsyncHost = true;
                    return true;
                }

                if (assetItem != null && assetObject != null && _adapters.PresentUiObject != null)
                {
                    _adapters.PresentUiObject(assetItem, assetObject);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            case ParticleSystemPreviewPresentationPayload:
                if (assetItem != null && assetObject != null && _adapters.PresentParticleObject != null)
                {
                    _adapters.PresentParticleObject(assetItem, assetObject);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;

            default:
                if (string.Equals(presentation.ProviderId, DefaultDumpPreviewProvider.DefaultProviderId, StringComparison.Ordinal)
                    && assetItem != null
                    && assetObject != null
                    && string.IsNullOrEmpty(presentation.TextContent)
                    && _adapters.PresentDefaultDump != null)
                {
                    _adapters.PresentDefaultDump(assetItem, assetObject, fbxHeader);
                    deferredToAsyncHost = true;
                    return true;
                }

                return false;
        }
    }

    private void PresentSdkExtensionPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        SdkExtensionPreviewPayload sdkPayload)
    {
        string modeLabel = sdkPayload.IsOutOfProcess ? "Out-of-Process" : "In-Process";
        if (sdkPayload.DecodedImage != null)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                presentation.SurfaceKind,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                sdkPayload.DecodedImage,
                presentation.MetadataSummary,
                $"SDK plugin preview ({sdkPayload.PluginName}, {modeLabel}): {presentation.Title}");
            return;
        }

        string text = sdkPayload.TextContent ?? presentation.TextContent ?? presentation.MetadataSummary;
        PresentTextDocument(
            previewSession,
            presentation.SurfaceKind,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            text,
            presentation.MetadataSummary,
            useMonospace: true,
            statusText: $"SDK plugin preview ({sdkPayload.PluginName}, {modeLabel}): {presentation.Title}");
    }

    private bool PresentExternalMiddlewarePayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        ExternalMiddlewarePreviewPayload extPayload)
    {
        var inspectionText = BuildExternalMiddlewareInspectionWithStreams(extPayload);
        var metadataSummary = BuildExternalMiddlewareMetadataSummary(presentation.MetadataSummary, extPayload);

        var diskAudioPath = extPayload.HasExternalPlayableAudio
            ? (extPayload.PlayableAudioFilePath ?? extPayload.ExternalFilePath)
            : null;
        if (!string.IsNullOrWhiteSpace(diskAudioPath)
            && File.Exists(diskAudioPath)
            && _adapters.PresentExternalAudioFile != null)
        {
            var ext = string.IsNullOrWhiteSpace(extPayload.PlayableMediaExtension)
                ? (Path.GetExtension(diskAudioPath) is { Length: > 0 } fileExt ? fileExt : ".wav")
                : extPayload.PlayableMediaExtension;
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
            _adapters.PresentExternalAudioFile(
                assetItem,
                presentation.Title,
                diskAudioPath,
                ext,
                extPayload.DurationSeconds,
                metadataSummary,
                inspectionText,
                $"Loaded external middleware audio stream ({extPayload.FormatDisplayName}, {ext}): {presentation.Title}");
            return false;
        }

        if (assetItem != null && extPayload.HasPlayableAudio && extPayload.PlayableAudioLease != null
            && _adapters.PresentEmbeddedAudioPlan != null)
        {
            byte[]? audioBytes = extPayload.GetPlayableAudioBytesZeroCopy();
            if (audioBytes is { Length: > 0 })
            {
                var ext = string.IsNullOrWhiteSpace(extPayload.PlayableMediaExtension) ? ".wav" : extPayload.PlayableMediaExtension;
                var syntheticClip = CreateSyntheticMiddlewareAudioClip(assetItem, presentation.Title, audioBytes, extPayload);
                var plan = new TextAssetEmbeddedAudioPlan(
                    Title: presentation.Title,
                    MetadataSummary: metadataSummary,
                    InfoText: inspectionText,
                    StatusText: $"Loaded external middleware audio ({extPayload.FormatDisplayName}, {ext}): {presentation.Title}",
                    SyntheticClip: syntheticClip);
                HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
                _adapters.PresentEmbeddedAudioPlan(assetItem, plan);
                return false;
            }
        }

        var diskVideoPath = extPayload.HasExternalPlayableVideo
            ? (extPayload.PlayableVideoFilePath ?? extPayload.ExternalFilePath)
            : null;
        if (!string.IsNullOrWhiteSpace(diskVideoPath)
            && File.Exists(diskVideoPath)
            && _adapters.PresentExternalVideoFile != null)
        {
            var ext = string.IsNullOrWhiteSpace(extPayload.PlayableMediaExtension)
                ? (Path.GetExtension(diskVideoPath) is { Length: > 0 } fileExt ? fileExt : ".mp4")
                : extPayload.PlayableMediaExtension;
            var det = extPayload.BinaryDetection;
            _adapters.PresentExternalVideoFile(
                assetItem,
                presentation.Title,
                diskVideoPath,
                assetItem?.UniqueID ?? diskVideoPath,
                ext,
                extPayload.FormatDisplayName,
                det is { Width: > 0, Height: > 0 } ? $"{det.Width}x{det.Height}" : "Probed by FFmpeg on load",
                det is { FrameRate: > 0 } ? $"{det.FrameRate:F2} FPS" : "Probed by FFmpeg on load",
                "Probed by FFmpeg on load",
                inspectionText,
                false);
            return true;
        }

        if (assetItem != null && extPayload.HasPlayableVideo && extPayload.PlayableVideoLease != null
            && _adapters.PresentExternalVideoBytes != null)
        {
            byte[]? videoBytes = extPayload.GetPlayableVideoBytesZeroCopy();
            if (videoBytes is { Length: > 0 })
            {
                var ext = string.IsNullOrWhiteSpace(extPayload.PlayableMediaExtension) ? ".mp4" : extPayload.PlayableMediaExtension;
                var det = extPayload.BinaryDetection;
                _adapters.PresentExternalVideoBytes(
                    assetItem,
                    presentation.Title,
                    videoBytes,
                    assetItem.UniqueID ?? presentation.Title,
                    ext,
                    extPayload.FormatDisplayName,
                    det is { Width: > 0, Height: > 0 } ? $"{det.Width}x{det.Height}" : "Probed by FFmpeg on load",
                    det is { FrameRate: > 0 } ? $"{det.FrameRate:F2} FPS" : "Probed by FFmpeg on load",
                    "Probed by FFmpeg on load",
                    inspectionText,
                    false);
                return true;
            }
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.ExternalMiddleware,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            inspectionText,
            metadataSummary,
            useMonospace: true,
            statusText: $"External middleware preview ({extPayload.FormatDisplayName}): {presentation.Title}");
        return false;
    }

    private static string BuildExternalMiddlewareMetadataSummary(string baseSummary, ExternalMiddlewarePreviewPayload extPayload)
    {
        var summary = !string.IsNullOrWhiteSpace(baseSummary) ? baseSummary : extPayload.FormatDisplayName;
        var streams = extPayload.DecodableStreams;
        if (streams == null || streams.Count == 0)
        {
            return summary;
        }

        if (summary.Contains("Decodable Streams", StringComparison.OrdinalIgnoreCase))
        {
            return summary;
        }

        var sb = new StringBuilder(summary);
        sb.Append($" | Decodable Streams: {streams.Count}");
        if (extPayload.SelectedStreamIndex >= 0 && extPayload.SelectedStreamIndex < streams.Count)
        {
            var active = streams[extPayload.SelectedStreamIndex];
            var activeLabel = !string.IsNullOrWhiteSpace(active.Name) ? active.Name : active.Id;
            if (!string.IsNullOrWhiteSpace(activeLabel))
            {
                sb.Append($" (Active #{extPayload.SelectedStreamIndex}: {activeLabel})");
            }
        }

        return sb.ToString();
    }

    private static string BuildExternalMiddlewareInspectionWithStreams(ExternalMiddlewarePreviewPayload extPayload)
    {
        var baseText = extPayload.FormattedInspectionText ?? string.Empty;
        var streams = extPayload.DecodableStreams;
        if (streams == null || streams.Count == 0)
        {
            return baseText;
        }

        var sb = new StringBuilder(baseText.Length + streams.Count * 72);
        sb.Append(baseText);
        if (!baseText.Contains("Decodable Streams", StringComparison.OrdinalIgnoreCase))
        {
            if (sb.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine();
            }

            sb.AppendLine($"Decodable Streams ({streams.Count}):");
            for (int i = 0; i < streams.Count; i++)
            {
                var stream = streams[i];
                var activeMarker = i == extPayload.SelectedStreamIndex ? " [active]" : string.Empty;
                var displayName = !string.IsNullOrWhiteSpace(stream.Name)
                    ? stream.Name
                    : (!string.IsNullOrWhiteSpace(stream.Id) ? stream.Id : $"Stream #{i}");
                sb.Append(CultureInfo.InvariantCulture, $"  [{i}]{activeMarker} {displayName}");
                if (!string.IsNullOrWhiteSpace(stream.Id) && !string.Equals(stream.Id, displayName, StringComparison.Ordinal))
                {
                    sb.Append($" (id: {stream.Id})");
                }
                if (!string.IsNullOrWhiteSpace(stream.Codec))
                {
                    sb.Append($" | {stream.Codec}");
                }
                if (stream.Channels > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" | {stream.Channels}ch");
                }
                if (stream.SampleRate > 0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" | {stream.SampleRate}Hz");
                }
                if (stream.DurationSeconds > 0.0)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" | {stream.DurationSeconds:0.##}s");
                }
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    private void PresentSpriteAtlasPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        SpriteAtlasPreviewPayload atlasPayload)
    {
        if (atlasPayload.ActivePageBitmap != null)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                PreviewSurfaceKind.SpriteAtlas,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                atlasPayload.ActivePageBitmap,
                atlasPayload.SummaryText,
                $"SpriteAtlas preview loaded: {presentation.Title} ({atlasPayload.Pages.Count} page(s), {atlasPayload.PackedSprites.Count} sprite(s))");
            return;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.SpriteAtlas,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            atlasPayload.SummaryText,
            atlasPayload.SummaryText,
            useMonospace: true,
            statusText: $"SpriteAtlas metadata loaded: {presentation.Title} ({atlasPayload.PackedSprites.Count} packed sprite(s))");
    }

    private void PresentTerrainPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        TerrainPreviewPayload terrainPayload)
    {
        if (terrainPayload.HasRenderableGeometry && terrainPayload.Snapshot != null && _adapters.PresentUnified3DSnapshot != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: false, clearImageBitmap: true);
            previewSession.ActivateSurface(
                PreviewSurfaceKind.Terrain,
                assetItem,
                title: presentation.Title,
                metadataSummary: terrainPayload.Summary.FormattedText,
                isLoading: false);
            previewSession.PreviewSubtitle = presentation.Subtitle;
            _adapters.PresentUnified3DSnapshot(terrainPayload.Snapshot, false);
            if (_adapters.IsDisplayInfoEnabled?.Invoke() == true)
            {
                _adapters.SetPreviewInfoOverlay?.Invoke(terrainPayload.Summary.FormattedText);
            }

            _adapters.StatusStripUpdate?.Invoke($"TerrainData 3D preview loaded: {presentation.Title} ({terrainPayload.TriangleCount:N0} tris)");
            return;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Terrain,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            terrainPayload.Summary.FormattedText,
            terrainPayload.Summary.FormattedText,
            useMonospace: true,
            statusText: $"TerrainData metadata loaded: {presentation.Title}");
    }

    private bool PresentSkinnedMeshPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        SkinnedMeshPreviewPayload skinnedPayload)
    {
        if (skinnedPayload.HasRenderableMesh && skinnedPayload.Snapshot != null && _adapters.PresentUnified3DSnapshot != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: false, clearImageBitmap: true);
            previewSession.ActivateSurface(
                PreviewSurfaceKind.Mesh3D,
                assetItem,
                title: presentation.Title,
                metadataSummary: skinnedPayload.MetadataSummary,
                isLoading: false);
            previewSession.PreviewSubtitle = presentation.Subtitle;
            _adapters.PresentUnified3DSnapshot(skinnedPayload.Snapshot, skinnedPayload.BoneCount > 0);
            if (_adapters.IsDisplayInfoEnabled?.Invoke() == true)
            {
                _adapters.SetPreviewInfoOverlay?.Invoke(skinnedPayload.MetadataSummary);
            }

            _adapters.StatusStripUpdate?.Invoke($"SkinnedMeshRenderer preview loaded: {presentation.Title}");
            return false;
        }

        if (assetItem != null && skinnedPayload.Mesh != null && _adapters.PresentMesh != null)
        {
            _adapters.PresentMesh(assetItem, skinnedPayload.Mesh);
            if (_adapters.IsDisplayInfoEnabled?.Invoke() == true && !string.IsNullOrWhiteSpace(skinnedPayload.MetadataSummary))
            {
                _adapters.SetPreviewInfoOverlay?.Invoke(skinnedPayload.MetadataSummary);
            }

            return true;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Text,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            skinnedPayload.MetadataSummary,
            skinnedPayload.MetadataSummary,
            useMonospace: true,
            statusText: $"SkinnedMeshRenderer metadata loaded: {presentation.Title}");
        return false;
    }

    private bool PresentTextMeshProPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        TextMeshProPreviewPayload tmpPayload,
        string fbxHeader)
    {
        if (tmpPayload.AtlasBitmap != null)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                PreviewSurfaceKind.Font,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                tmpPayload.AtlasBitmap,
                tmpPayload.InfoText,
                $"TextMeshPro preview loaded: {presentation.Title}");
            return false;
        }

        if (tmpPayload.Kind == TmpAssetKind.SceneTextComponent
            && assetItem != null
            && tmpPayload.MonoBehaviour != null
            && _adapters.TryPresentUiMonoBehaviour != null
            && _adapters.TryPresentUiMonoBehaviour(assetItem, tmpPayload.MonoBehaviour))
        {
            return true;
        }

        if (tmpPayload.FallbackTree != null && tmpPayload.FallbackTree.TotalNodeCount > 0 && assetItem != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
            string json = tmpPayload.FallbackJson ?? tmpPayload.InfoText;
            previewSession.ShowMonoBehaviourTree(
                assetItem,
                tmpPayload.FallbackTree,
                json,
                json);
            previewSession.PreviewTitle = presentation.Title;
            previewSession.PreviewSubtitle = presentation.Subtitle;
            previewSession.PreviewMetadataSummary = tmpPayload.InfoText;
            _adapters.StatusStripUpdate?.Invoke($"TextMeshPro metadata loaded: {presentation.Title}");
            return false;
        }

        if (assetItem != null
            && tmpPayload.MonoBehaviour != null
            && _adapters.PresentMonoBehaviourLazy != null)
        {
            _adapters.PresentMonoBehaviourLazy(assetItem, tmpPayload.MonoBehaviour, fbxHeader);
            return true;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Text,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            tmpPayload.FallbackJson ?? tmpPayload.InfoText,
            tmpPayload.InfoText,
            useMonospace: true,
            statusText: $"TextMeshPro preview loaded: {presentation.Title}");
        return false;
    }

    private void PresentLive2DPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        Live2DPreviewPresentationPayload live2DPayload)
    {
        if (live2DPayload.HasInteractiveModelBundle
            && live2DPayload.ModelBundle != null
            && assetItem != null
            && _adapters.PresentLive2DBundle != null)
        {
            _adapters.PresentLive2DBundle(assetItem, live2DPayload);
            return;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Live2D,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            live2DPayload.SummaryText,
            live2DPayload.SummaryText,
            useMonospace: true,
            statusText: $"Live2D metadata loaded: {presentation.Title}");
    }

    private bool PresentFontPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        FontPreviewPayload fontPayload,
        bool isLazyMode)
    {
        if (fontPayload.RenderedPngBytes is { Length: > 0 } pngBytes)
        {
            PresentPngBytesOnImageSurface(
                previewSession,
                PreviewSurfaceKind.Font,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                pngBytes,
                fontPayload.InfoText,
                $"Font preview loaded: {presentation.Title}");
            return false;
        }

        if (fontPayload.AtlasBitmap != null)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                PreviewSurfaceKind.Font,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                fontPayload.AtlasBitmap,
                fontPayload.InfoText,
                $"Legacy font atlas loaded: {presentation.Title}");
            return false;
        }

        if (isLazyMode && assetItem != null && fontPayload.Font != null && _adapters.PresentFontLazy != null)
        {
            _adapters.PresentFontLazy(assetItem, fontPayload.Font);
            return true;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Font,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            fontPayload.FallbackText ?? fontPayload.InfoText,
            fontPayload.InfoText,
            useMonospace: false,
            statusText: $"Font metadata loaded: {presentation.Title}");
        return false;
    }

    private bool PresentTextAssetPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        TextAssetPreviewPayload payload)
    {
        if (payload.EmbeddedKind == TextAssetEmbeddedDispatchKind.Image && payload.EmbeddedImage != null)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                PreviewSurfaceKind.Texture,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                payload.EmbeddedImage,
                payload.InfoText,
                $"Loaded embedded {payload.DetectedFormat?.FormatName ?? "image"} TextAsset: {presentation.Title}");
            return false;
        }

        if (payload.EmbeddedKind == TextAssetEmbeddedDispatchKind.Font && payload.EmbeddedFontPngBytes is { Length: > 0 } fontPng)
        {
            PresentPngBytesOnImageSurface(
                previewSession,
                PreviewSurfaceKind.Font,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                fontPng,
                payload.InfoText,
                $"Loaded embedded {payload.DetectedFormat?.FormatName ?? "font"} TextAsset: {presentation.Title}");
            return false;
        }

        if (payload.EmbeddedKind == TextAssetEmbeddedDispatchKind.Audio
            && assetItem != null
            && payload.EmbeddedAudioPlan != null
            && _adapters.PresentEmbeddedAudioPlan != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
            _adapters.PresentEmbeddedAudioPlan(assetItem, payload.EmbeddedAudioPlan);
            return false;
        }

        if (payload.EmbeddedKind == TextAssetEmbeddedDispatchKind.Video
            && assetItem != null
            && payload.TextAsset != null
            && payload.DetectedFormat != null
            && _adapters.PresentEmbeddedVideo != null)
        {
            _adapters.PresentEmbeddedVideo(
                assetItem,
                payload.TextAsset,
                payload.TextAsset.m_Script ?? Array.Empty<byte>(),
                payload.DetectedFormat);
            return true;
        }

        if (assetItem != null && payload.StandardPreview is { HasDialogueCards: true } stdPreview && _adapters.PresentDialogueCards != null)
        {
            _adapters.PresentDialogueCards(assetItem, stdPreview);
            _adapters.StatusStripUpdate?.Invoke($"Loaded TextAsset dialogue cards: {presentation.Title} ({stdPreview.DialogueCards.Count:N0} card(s))");
            return false;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.Text,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            payload.FullText,
            payload.InfoText,
            useMonospace: true,
            statusText: $"TextAsset loaded: {presentation.Title}");
        return false;
    }

    private bool TryPresentVideoPayload(AssetItem? assetItem, VideoPreviewPayload payload)
    {
        if (assetItem == null)
        {
            return false;
        }

        if (payload.VideoPlayer != null && payload.VideoClip != null && _adapters.PresentVideoPlayerWithClip != null)
        {
            _adapters.PresentVideoPlayerWithClip(assetItem, payload.VideoPlayer, payload.VideoClip);
            return true;
        }

        if (payload.VideoClip != null && _adapters.PresentVideoClip != null)
        {
            _adapters.PresentVideoClip(assetItem, payload.VideoClip);
            return true;
        }

        if (payload.MovieTexture != null && _adapters.PresentMovieTexture != null)
        {
            _adapters.PresentMovieTexture(assetItem, payload.MovieTexture);
            return true;
        }

        if (payload.VideoPlayer != null && _adapters.PresentVideoPlayer != null)
        {
            _adapters.PresentVideoPlayer(assetItem, payload.VideoPlayer);
            return true;
        }

        return false;
    }

    private bool PresentStructuredMonoBehaviourPayload(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem,
        StructuredMonoBehaviourPreviewPayload mbPayload,
        string fbxHeader,
        bool isLazyMode)
    {
        if (isLazyMode
            && mbPayload.TreeResult.TotalNodeCount == 0
            && assetItem != null
            && mbPayload.MonoBehaviour != null
            && _adapters.PresentMonoBehaviourLazy != null)
        {
            _adapters.PresentMonoBehaviourLazy(assetItem, mbPayload.MonoBehaviour, fbxHeader);
            return true;
        }

        if (mbPayload.TreeResult.TotalNodeCount > 0 && assetItem != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
            previewSession.ShowMonoBehaviourTree(
                assetItem,
                mbPayload.TreeResult,
                mbPayload.JsonText,
                mbPayload.JsonText);
            previewSession.PreviewTitle = presentation.Title;
            previewSession.PreviewSubtitle = presentation.Subtitle;
            previewSession.PreviewMetadataSummary = presentation.MetadataSummary;
            string kindLabel = mbPayload.IsScriptableObject ? "ScriptableObject" : "MonoBehaviour";
            _adapters.StatusStripUpdate?.Invoke($"{kindLabel} loaded: {presentation.Title} ({mbPayload.TreeResult.TotalNodeCount:N0} node(s))");
            return false;
        }

        PresentTextDocument(
            previewSession,
            PreviewSurfaceKind.MonoBehaviour,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            mbPayload.JsonText,
            mbPayload.SummaryText,
            useMonospace: true,
            statusText: $"{(mbPayload.IsScriptableObject ? "ScriptableObject" : "MonoBehaviour")} loaded: {presentation.Title}");
        return false;
    }

    private void PresentGenericPresentationModel(
        PreviewPresentationModel presentation,
        PreviewSessionViewModel previewSession,
        AssetItem? assetItem)
    {
        if (presentation.Payload is SKBitmap rawSkBitmap)
        {
            PresentSkBitmapOnImageSurface(
                previewSession,
                presentation.SurfaceKind,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                rawSkBitmap,
                presentation.MetadataSummary,
                $"Preview loaded ({presentation.ProviderId}): {presentation.Title}");
            return;
        }

        if (presentation.Payload is byte[] rawPngBytes
            && presentation.SurfaceKind is PreviewSurfaceKind.Texture or PreviewSurfaceKind.Sprite or PreviewSurfaceKind.Font or PreviewSurfaceKind.SpriteAtlas)
        {
            PresentPngBytesOnImageSurface(
                previewSession,
                presentation.SurfaceKind,
                assetItem,
                presentation.Title,
                presentation.Subtitle,
                rawPngBytes,
                presentation.MetadataSummary,
                $"Preview loaded ({presentation.ProviderId}): {presentation.Title}");
            return;
        }

        if (presentation.Payload is Scene3DPreviewSnapshot snapshot && _adapters.PresentUnified3DSnapshot != null)
        {
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: false, clearImageBitmap: true);
            previewSession.ActivateSurface(
                presentation.SurfaceKind,
                assetItem,
                title: presentation.Title,
                metadataSummary: presentation.MetadataSummary,
                isLoading: false);
            previewSession.PreviewSubtitle = presentation.Subtitle;
            _adapters.PresentUnified3DSnapshot(snapshot, false);
            _adapters.StatusStripUpdate?.Invoke($"3D preview loaded ({presentation.ProviderId}): {presentation.Title}");
            return;
        }

        string text = !string.IsNullOrEmpty(presentation.TextContent)
            ? presentation.TextContent
            : presentation.MetadataSummary;

        PresentTextDocument(
            previewSession,
            presentation.SurfaceKind == PreviewSurfaceKind.None ? PreviewSurfaceKind.Text : presentation.SurfaceKind,
            assetItem,
            presentation.Title,
            presentation.Subtitle,
            text,
            presentation.MetadataSummary,
            useMonospace: true,
            statusText: $"Preview loaded ({presentation.ProviderId}): {presentation.Title}");
    }

    private void PresentSkBitmapOnImageSurface(
        PreviewSessionViewModel previewSession,
        PreviewSurfaceKind surfaceKind,
        AssetItem? assetItem,
        string title,
        string subtitle,
        SKBitmap skBitmap,
        string metadataSummary,
        string statusText)
    {
        WriteableBitmap? bitmap = null;
        try
        {
            bitmap = PreviewBitmapConversion.CreateWriteableBitmapFromSKBitmap(skBitmap);
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: false);
            previewSession.ActivateSurface(surfaceKind, assetItem, title: title, metadataSummary: metadataSummary, isLoading: false);
            previewSession.PreviewSubtitle = subtitle;
            ReplaceImageSource(bitmap, showImageBox: true);
            bitmap = null;
            _adapters.SetPreviewInfoOverlay?.Invoke(metadataSummary);
            _adapters.StatusStripUpdate?.Invoke(statusText);
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            PresentTextDocument(
                previewSession,
                PreviewSurfaceKind.Text,
                assetItem,
                title,
                subtitle,
                $"{metadataSummary}{Environment.NewLine}{Environment.NewLine}[Image surface render error: {ex.Message}]",
                metadataSummary,
                useMonospace: true,
                statusText: $"Image preview fallback: {ex.Message}");
        }
    }

    private void PresentPngBytesOnImageSurface(
        PreviewSessionViewModel previewSession,
        PreviewSurfaceKind surfaceKind,
        AssetItem? assetItem,
        string title,
        string subtitle,
        byte[] pngBytes,
        string metadataSummary,
        string statusText)
    {
        Bitmap? bitmap = null;
        try
        {
            using var ms = new System.IO.MemoryStream(pngBytes, writable: false);
            bitmap = new Bitmap(ms);
            HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: false);
            previewSession.ActivateSurface(surfaceKind, assetItem, title: title, metadataSummary: metadataSummary, isLoading: false);
            previewSession.PreviewSubtitle = subtitle;
            ReplaceImageSource(bitmap, showImageBox: true);
            bitmap = null;
            _adapters.SetPreviewInfoOverlay?.Invoke(metadataSummary);
            _adapters.StatusStripUpdate?.Invoke(statusText);
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            PresentTextDocument(
                previewSession,
                PreviewSurfaceKind.Text,
                assetItem,
                title,
                subtitle,
                $"{metadataSummary}{Environment.NewLine}{Environment.NewLine}[PNG decode error: {ex.Message}]",
                metadataSummary,
                useMonospace: true,
                statusText: $"Image preview fallback: {ex.Message}");
        }
    }

    private void PresentTextDocument(
        PreviewSessionViewModel previewSession,
        PreviewSurfaceKind surfaceKind,
        AssetItem? assetItem,
        string title,
        string subtitle,
        string? textContent,
        string? metadataSummary,
        bool useMonospace,
        string statusText)
    {
        HideAllVisualSurfaces(hideTextureGl: true, hideGlControl: true, clearImageBitmap: true);
        string safeText = textContent ?? string.Empty;
        previewSession.ShowTextPreview(safeText, surfaceKind, assetItem, title: title, truncate: false);
        previewSession.PreviewSubtitle = subtitle;
        if (!string.IsNullOrWhiteSpace(metadataSummary))
        {
            previewSession.PreviewMetadataSummary = metadataSummary;
        }

        if (_adapters.GetTextPreviewBox?.Invoke() is { } textBox)
        {
            textBox.FontFamily = useMonospace
                ? (_adapters.GetMonospaceFontFamily?.Invoke() ?? FontFamily.Default)
                : FontFamily.Default;
            textBox.FontSize = useMonospace ? 13 : 14;
            textBox.Text = safeText;
            textBox.IsVisible = true;
        }

        _adapters.ClearPreviewInfoOverlay?.Invoke();
        _adapters.StatusStripUpdate?.Invoke(statusText);
    }

    private static AudioClip CreateSyntheticMiddlewareAudioClip(
        AssetItem assetItem,
        string displayName,
        byte[] audioBytes,
        ExternalMiddlewarePreviewPayload extPayload)
    {
        var ext = string.IsNullOrWhiteSpace(extPayload.PlayableMediaExtension) ? ".wav" : extPayload.PlayableMediaExtension;
        var syntheticTextAsset = assetItem.Asset as TextAsset;
        if (syntheticTextAsset != null)
        {
            var detected = new TextAssetFormatDetectionResult
            {
                FormatId = extPayload.FormatId,
                FormatName = extPayload.FormatDisplayName,
                MimeType = ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) ? "audio/ogg" : "audio/wav",
                MediaKind = TextAssetEmbeddedMediaKind.Audio,
                RecommendedExtension = ext,
                Channels = extPayload.Channels,
                SampleRate = extPayload.SampleRate,
                BitsPerSample = extPayload.BitsPerSample > 0 ? extPayload.BitsPerSample : 16,
                DurationSeconds = extPayload.DurationSeconds,
                SummaryText = extPayload.FormattedInspectionText
            };
            return TextAssetMediaPreviewHelper.CreateSyntheticAudioClipForTextAsset(
                syntheticTextAsset,
                displayName,
                audioBytes,
                detected);
        }

        var clip = (AudioClip)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
        clip.m_Name = displayName;
        clip.m_Channels = extPayload.Channels > 0 ? extPayload.Channels : 2;
        clip.m_Frequency = extPayload.SampleRate > 0 ? extPayload.SampleRate : 44100;
        clip.m_BitsPerSample = extPayload.BitsPerSample > 0 ? extPayload.BitsPerSample : 16;
        clip.m_Length = (float)Math.Max(0.0, extPayload.DurationSeconds);
        clip.m_Size = audioBytes.Length;
        clip.m_AudioData = new ResourceReader(audioBytes);
        return clip;
    }

    private static AssetItem? ExtractAssetItem(PreviewPresentationModel presentation)
    {
        if (presentation.Properties.TryGetValue(HostPropertyKeys.AssetItem, out var rawItem) && rawItem is AssetItem item)
        {
            return item;
        }

        return null;
    }

    private static Object? ExtractAssetObject(PreviewPresentationModel presentation)
    {
        if (presentation.Properties.TryGetValue(HostPropertyKeys.AssetObject, out var rawObj) && rawObj is Object obj)
        {
            return obj;
        }

        return null;
    }

    private static string BuildRequestContextKey(PreviewAssetIdentity identity) =>
        string.Concat(
            identity.ProjectSessionId ?? string.Empty,
            "\u001f",
            identity.TabId ?? string.Empty,
            "\u001f",
            identity.AssetUniqueId,
            "\u001f",
            identity.PathId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string ExtractFbxHeader(PreviewPresentationModel presentation, AssetItem? assetItem, string? fallbackHeader = null)
    {
        if (presentation.Properties.TryGetValue(HostPropertyKeys.FbxHeader, out var rawHeader) && rawHeader is string header)
        {
            return header;
        }

        if (!string.IsNullOrEmpty(fallbackHeader))
        {
            return fallbackHeader;
        }

        return assetItem != null ? PreviewCoordinator.BuildFbxSubAssetHeader(assetItem) : string.Empty;
    }

    private static void DisposeIfUnowned(IDisposable? disposable, Func<IDisposable, bool>? isExternallyOwned)
    {
        if (disposable != null && (isExternallyOwned == null || !isExternallyOwned(disposable)))
        {
            DisposeSafely(disposable);
        }
    }

    private static void DisposeSafely(IDisposable? disposable)
    {
        if (disposable == null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch
        {
        }
    }

    internal static class HostPropertyKeys
    {
        public const string AssetItem = "__Host.AssetItem";
        public const string AssetObject = "__Host.AssetObject";
        public const string FbxHeader = "__Host.FbxHeader";
    }
}
