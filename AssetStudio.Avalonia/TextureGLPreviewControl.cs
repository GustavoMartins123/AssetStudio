using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Media;
using OpenTK;
using OpenTK.Graphics.OpenGL;
using OpenTK.Mathematics;
using Texture2DDecoder;
using SkiaSharp;

namespace AssetStudio.Avalonia
{
    public enum PreparedGpuTextureUploadKind
    {
        Compressed,
        Rgba32,
        Bgra32,
        Rgb24
    }

    public sealed class PreparedGpuTexturePayload
    {
        public required byte[] Data { get; init; }
        public required int DataLength { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required TextureFormat SourceFormat { get; init; }
        public required TextureFormat UploadFormat { get; init; }
        public required PreparedGpuTextureUploadKind UploadKind { get; init; }
        public required int GlInternalFormat { get; init; }
        public required bool NeedsYFlip { get; init; }
        public required bool WasCrunchUnpacked { get; init; }
        public required bool WasCpuDecoded { get; init; }
        public required TextureGLPreviewControl.GlCapabilities TargetCapabilities { get; init; }
        public int MipCount { get; init; } = 1;
        public int TotalCompressedLength { get; init; }
        internal bool Premultiplied { get; init; }
    }

    public class TextureGLPreviewControl : Decorator, IDisposable, IAsyncDisposable
    {
        private const string vsSource = @"
layout(location = 0) in vec2 vertexPosition;
layout(location = 1) in vec2 vertexTexCoord;
out vec2 texCoord;
uniform mat4 u_mvp;
uniform int yFlip;
void main()
{
    gl_Position = u_mvp * vec4(vertexPosition, 0.0, 1.0);
    texCoord = vec2(vertexTexCoord.x, yFlip == 1 ? (1.0 - vertexTexCoord.y) : vertexTexCoord.y);
}";

        private const string fsSource = @"
in vec2 texCoord;
layout(location = 0) out vec4 outputColor;
uniform sampler2D mainTex;
uniform vec4 channelMask;
uniform int isAlphaOnly;
void main()
{
    vec4 texColor = texture(mainTex, texCoord);
    if (isAlphaOnly == 1)
    {
        outputColor = vec4(vec3(texColor.a), 1.0);
    }
    else
    {
        vec3 rgb = texColor.rgb;
        float r = channelMask.r > 0.5 ? rgb.r : 0.0;
        float g = channelMask.g > 0.5 ? rgb.g : 0.0;
        float b = channelMask.b > 0.5 ? rgb.b : 0.0;
        float a = channelMask.a > 0.5 ? texColor.a : 1.0;
        outputColor = vec4(r, g, b, a);
    }
}";

        private const int LocationPosition = 0;
        private const int LocationTexCoord = 1;

        // Programs and bindings
        private int pgmID;
        private int uniformTexture;
        private int uniformMvp;
        private int uniformChannelMask;
        private int uniformIsAlphaOnly;
        private int uniformYFlip;

        // VBO / VAO state
        private int vao;
        private int vbo;
        private int ebo;

        // Texture state
        private int glTextureId;
        private bool hasTexture;
        private int textureWidth;
        private int textureHeight;
        private long _quadVertexBufferBytes;
        private long _quadIndexBufferBytes;
        private long _uploadedTextureBytes;

        internal GpuMemoryCategoryBreakdown CaptureViewportMemoryMetrics()
        {
            if (_renderer?.Device is { } device)
            {
                return device.CaptureDetailedMemoryMetrics();
            }
            return new GpuMemoryCategoryBreakdown(
                TexturesBytes: _uploadedTextureBytes,
                VertexBuffersBytes: _quadVertexBufferBytes,
                IndexBuffersBytes: _quadIndexBufferBytes);
        }

        // Panning & Zooming
        private Vector2 panOffset = Vector2.Zero;
        private float zoomLevel = 1.0f;
        private global::Avalonia.Point lastMousePos;

        // Channel masking
        private readonly bool[] channelMask = new bool[4] { true, true, true, true };

        public readonly record struct GlCapabilities(
            bool IsOpenGles,
            int MajorVersion,
            int MinorVersion,
            bool SupportsBgraUpload,
            bool SupportsS3tc,
            bool SupportsRgtc,
            bool SupportsBptc,
            bool SupportsEtc1,
            bool SupportsEtc2,
            bool SupportsAstcLdr,
            bool SupportsAstcHdr)
        {
            public static GlCapabilities FromVersionAndExtensions(
                bool isOpenGles,
                int majorVersion,
                int minorVersion,
                IReadOnlySet<string>? extensions)
            {
                bool HasExt(string name) => extensions != null && extensions.Contains(name);

                bool supportsBgra = !isOpenGles;
                bool supportsS3tc = HasExt("GL_EXT_texture_compression_s3tc")
                    || HasExt("GL_NV_texture_compression_s3tc")
                    || HasExt("GL_S3_s3tc");
                bool supportsRgtc = (!isOpenGles && majorVersion >= 3)
                    || HasExt("GL_ARB_texture_compression_rgtc")
                    || HasExt("GL_EXT_texture_compression_rgtc");
                bool supportsBptc = (!isOpenGles && (majorVersion > 4 || (majorVersion == 4 && minorVersion >= 2)))
                    || HasExt("GL_ARB_texture_compression_bptc")
                    || HasExt("GL_EXT_texture_compression_bptc");
                bool supportsEtc2 = (isOpenGles && majorVersion >= 3)
                    || (!isOpenGles && (majorVersion > 4 || (majorVersion == 4 && minorVersion >= 3)))
                    || HasExt("GL_ARB_ES3_compatibility")
                    || (HasExt("GL_OES_compressed_ETC2_RGB8_texture")
                        && HasExt("GL_OES_compressed_ETC2_RGBA8_texture")
                        && HasExt("GL_OES_compressed_ETC2_punchthroughA_RGBA8_texture")
                        && HasExt("GL_OES_compressed_EAC_R11_unsigned_texture")
                        && HasExt("GL_OES_compressed_EAC_R11_signed_texture")
                        && HasExt("GL_OES_compressed_EAC_RG11_unsigned_texture")
                        && HasExt("GL_OES_compressed_EAC_RG11_signed_texture"));
                bool supportsEtc1 = supportsEtc2
                    || (isOpenGles && HasExt("GL_OES_compressed_ETC1_RGB8_texture"));
                bool supportsAstcHdr = HasExt("GL_KHR_texture_compression_astc_hdr");
                bool supportsAstcLdr = (isOpenGles && (majorVersion > 3 || (majorVersion == 3 && minorVersion >= 2)))
                    || supportsAstcHdr
                    || HasExt("GL_KHR_texture_compression_astc_ldr")
                    || HasExt("GL_OES_texture_compression_astc");

                return new GlCapabilities(
                    isOpenGles,
                    majorVersion,
                    minorVersion,
                    supportsBgra,
                    supportsS3tc,
                    supportsRgtc,
                    supportsBptc,
                    supportsEtc1,
                    supportsEtc2,
                    supportsAstcLdr,
                    supportsAstcHdr);
            }
        }

        public static GlCapabilities ConservativeUninitializedCapabilities { get; } = new(
            IsOpenGles: false,
            MajorVersion: 3,
            MinorVersion: 3,
            SupportsBgraUpload: true,
            SupportsS3tc: false,
            SupportsRgtc: false,
            SupportsBptc: false,
            SupportsEtc1: false,
            SupportsEtc2: false,
            SupportsAstcLdr: false,
            SupportsAstcHdr: false);

        private sealed class GlView(TextureGLPreviewControl owner) : OpenGlControlBase
        {
            protected override void OnOpenGlInit(GlInterface gl) => owner.OnOpenGlInit(gl);
            protected override void OnOpenGlRender(GlInterface gl, int fb) => owner.OnOpenGlRender(gl);
            protected override void OnOpenGlDeinit(GlInterface gl) => owner.OnOpenGlDeinit(gl);
        }

        private readonly SemaphoreSlim _nativeWork = new(1, 1);
        private int _nativeWorkUsers = 1;
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly object _disposeLock = new();
        private Task? _disposeTask;
        private readonly List<Visual> _subscribedAncestors = new();
        private readonly object _glReadyLock = new();
        private GlView? _glView;
        private PreviewGpuSurface? _surface;
        private TexturePreviewRenderer? _renderer;
        private PreparedGpuTexturePayload? _payload;
        private bool _uploadPending;
        private int _scheduled;
        private int _pending;
        private volatile bool _attached;
        private volatile bool _explicitReleaseRequested;
        private int _disposed;
        private bool currentNeedsYFlip;
        private GlCapabilities _capabilities;
        private TaskCompletionSource<GlCapabilities> _glReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<string>? GpuErrorOccurred;
        public bool HasGlCapabilities { get; private set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public GlCapabilities CurrentGlCapabilities => HasGlCapabilities ? _capabilities : ConservativeUninitializedCapabilities;

        public TextureGLPreviewControl()
        {
            ClipToBounds = true;
            Focusable = true;
            PropertyChanged += OnVisibilityChanged;
            SizeChanged += OnControlSizeChanged;
        }

        private void OnControlSizeChanged(object? sender, SizeChangedEventArgs e) => RequestNextFrameRendering();

        private bool TryAddRefNativeWork()
        {
            while (true)
            {
                int current = Volatile.Read(ref _nativeWorkUsers);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _nativeWorkUsers, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        private void ReleaseNativeWorkRef()
        {
            if (Interlocked.Decrement(ref _nativeWorkUsers) == 0)
            {
                _nativeWork.Dispose();
                _disposeCts.Dispose();
            }
        }

        private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == IsVisibleProperty) RequestNextFrameRendering();
        }

        internal async Task<(GlCapabilities Capabilities, string Name)> GetBackendAsync()
        {
            if (IsDisposed || !TryAddRefNativeWork())
            {
                throw new ObjectDisposedException(nameof(TextureGLPreviewControl));
            }

            bool acquired = false;
            try
            {
                await _nativeWork.WaitAsync(_disposeCts.Token).ConfigureAwait(true);
                acquired = true;
                if (IsDisposed)
                {
                    throw new ObjectDisposedException(nameof(TextureGLPreviewControl));
                }

                await InitializeBackendAsync().ConfigureAwait(true);
                if (_glView != null)
                {
                    TaskCompletionSource<GlCapabilities> glReady;
                    lock (_glReadyLock)
                    {
                        glReady = _glReady;
                    }

                    if (!_attached)
                    {
                        throw new OperationCanceledException("The texture preview was detached before OpenGL initialization completed.");
                    }

                    _capabilities = await glReady.Task.ConfigureAwait(true);
                }
                return (CurrentGlCapabilities, _renderer?.Device.BackendName ?? "OpenGL");
            }
            catch (OperationCanceledException) when (IsDisposed)
            {
                throw new ObjectDisposedException(nameof(TextureGLPreviewControl));
            }
            finally
            {
                if (acquired)
                {
                    _nativeWork.Release();
                }
                ReleaseNativeWorkRef();
            }
        }

        internal Task<(GlCapabilities Capabilities, string Name)> GetBackendOnUiAsync()
        {
            if (Dispatcher.UIThread.CheckAccess())
                return GetBackendAsync();
            return InvokeBackendOnUiAsync();
        }

        private async Task<(GlCapabilities Capabilities, string Name)> InvokeBackendOnUiAsync()
        {
            return await Dispatcher.UIThread.InvokeAsync(async () => await GetBackendAsync());
        }

        private async Task InitializeBackendAsync()
        {
            if (_glView != null || _renderer != null) return;
            if (!_attached) throw new InvalidOperationException("The texture preview is not attached.");
            var factory = ShaderPreviewRendererFactory.Default;
            var kind = await Task.Run(() => factory.PreferredBackend)
                ?? throw new NotSupportedException("No texture preview device is available.");
            if (!_attached) throw new InvalidOperationException("The texture preview was detached.");
            if (kind == ShaderPreviewBackendKind.OpenGL)
            {
                Child = _glView = new GlView(this) { IsHitTestVisible = false };
                return;
            }
            var surface = new PreviewGpuSurface(this);
            try
            {
                await surface.InitializeAsync(kind);
                long? luid = surface.AdapterLuid;
                IShaderPreviewDevice device = await Task.Run<IShaderPreviewDevice>(() =>
                    kind == ShaderPreviewBackendKind.Vulkan
                        ? new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: luid))
                        : factory.CreateDevice(luid));
                if (IsDisposed || !_attached)
                {
                    try { await surface.DisposeAsync().ConfigureAwait(false); } catch { }
                    try { device.Dispose(); } catch { }
                    throw new ObjectDisposedException(nameof(TextureGLPreviewControl));
                }
                TexturePreviewRenderer renderer;
                try
                {
                    renderer = new TexturePreviewRenderer(device);
                }
                catch
                {
                    try { device.Dispose(); } catch { }
                    throw;
                }
                _renderer = renderer;
                _surface = surface;
                var caps = device.Capabilities;
                _capabilities = new GlCapabilities(false, 0, 0, true, caps.SupportsS3tc, caps.SupportsRgtc,
                    caps.SupportsBptc, caps.SupportsEtc2, caps.SupportsEtc2, caps.SupportsAstcLdr, false);
                HasGlCapabilities = true;
                _uploadPending = true;
            }
            catch
            {
                await surface.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private void UnsubscribeAncestors()
        {
            for (int i = 0; i < _subscribedAncestors.Count; i++)
            {
                _subscribedAncestors[i].PropertyChanged -= OnVisibilityChanged;
            }
            _subscribedAncestors.Clear();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            lock (_glReadyLock)
            {
                if (!IsDisposed && _glReady.Task.IsCompleted && !HasGlCapabilities)
                {
                    _glReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            UnsubscribeAncestors();
            foreach (var parent in this.GetVisualAncestors())
            {
                parent.PropertyChanged += OnVisibilityChanged;
                _subscribedAncestors.Add(parent);
            }
            RequestNextFrameRendering();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _attached = false;
            UnsubscribeAncestors();
            TaskCompletionSource<GlCapabilities> pendingReady;
            lock (_glReadyLock)
            {
                pendingReady = _glReady;
            }
            pendingReady.TrySetCanceled();
            RequestNextFrameRendering();
            base.OnDetachedFromVisualTree(e);
        }

        public void RequestNextFrameRendering()
        {
            if (IsDisposed)
            {
                return;
            }
            if (_glView != null)
            {
                _glView.RequestNextFrameRendering();
                return;
            }
            if (!TryAddRefNativeWork())
            {
                return;
            }
            int currentCount;
            try
            {
                currentCount = _nativeWork.CurrentCount;
            }
            finally
            {
                ReleaseNativeWorkRef();
            }
            if (_renderer == null && _surface == null && currentCount != 0 && (_payload == null || !_attached || !IsEffectivelyVisible))
                return;
            Volatile.Write(ref _pending, 1);
            if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0) return;
            Dispatcher.UIThread.Post(RenderPending, DispatcherPriority.Render);
        }

        public void ReleasePreviewResourcesForClearOrMemoryPressure()
        {
            _payload = null;
            _explicitReleaseRequested = true;
            _uploadPending = true;
            if (!IsDisposed)
            {
                RequestNextFrameRendering();
            }
        }

        public void Dispose()
        {
            var disposeTask = StartDisposeCore();
            if (!disposeTask.IsCompleted)
            {
                AsyncTaskObserver.Observe(disposeTask, "TextureGLPreviewControl.DisposeGpuResources");
            }
        }

        public ValueTask DisposeAsync() => new(StartDisposeCore());

        private Task StartDisposeCore()
        {
            TaskCompletionSource disposeReady;
            lock (_disposeLock)
            {
                if (_disposeTask != null)
                {
                    return _disposeTask;
                }

                Interlocked.Exchange(ref _disposed, 1);
                disposeReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = disposeReady.Task;
            }

            Volatile.Write(ref _pending, 0);
            _attached = false;
            _payload = null;
            _explicitReleaseRequested = true;
            GpuErrorOccurred = null;
            PropertyChanged -= OnVisibilityChanged;
            SizeChanged -= OnControlSizeChanged;

            if (Dispatcher.UIThread.CheckAccess())
            {
                DetachUiResources();
            }
            else
            {
                Dispatcher.UIThread.Post(DetachUiResources, DispatcherPriority.Send);
            }

            TaskCompletionSource<GlCapabilities> pendingReady;
            lock (_glReadyLock)
            {
                pendingReady = _glReady;
            }
            pendingReady.TrySetCanceled();

            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _ = CompleteDisposeAsync(disposeReady);
            return disposeReady.Task;
        }

        private async Task CompleteDisposeAsync(TaskCompletionSource disposeReady)
        {
            try
            {
                await DisposeGpuResourcesAfterInFlightWorkAsync().ConfigureAwait(false);
                disposeReady.TrySetResult();
            }
            catch (Exception ex)
            {
                disposeReady.TrySetException(ex);
            }
        }

        private void DetachUiResources()
        {
            UnsubscribeAncestors();
            if (_glView != null)
            {
                _glView = null;
                Child = null;
            }
        }

        private async Task DisposeGpuResourcesAfterInFlightWorkAsync()
        {
            bool acquired = false;
            bool addedRef = false;
            try
            {
                addedRef = TryAddRefNativeWork();
                if (!addedRef)
                {
                    return;
                }
                try
                {
                    await _nativeWork.WaitAsync().ConfigureAwait(false);
                    acquired = true;

                    var surface = _surface;
                    var renderer = _renderer;
                    _surface = null;
                    _renderer = null;
                    HasGlCapabilities = false;

                    try
                    {
                        if (surface != null)
                        {
                            await surface.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not ObjectDisposedException)
                    {
                        Logger.Debug($"TextureGLPreviewControl surface disposal failed: {ex.Message}");
                    }
                    finally
                    {
                        if (renderer != null)
                        {
                            try { renderer.Dispose(); }
                            catch (Exception ex) when (ex is not ObjectDisposedException)
                            {
                                Logger.Debug($"TextureGLPreviewControl renderer disposal failed: {ex.Message}");
                            }
                        }
                    }
                }
                finally
                {
                    if (acquired)
                    {
                        _nativeWork.Release();
                    }
                    if (addedRef)
                    {
                        ReleaseNativeWorkRef();
                    }
                }
            }
            finally
            {
                ReleaseNativeWorkRef();
            }
        }

        private async void RenderPending()
        {
            if (IsDisposed || !TryAddRefNativeWork())
            {
                Volatile.Write(ref _pending, 0);
                Interlocked.Exchange(ref _scheduled, 0);
                return;
            }

            bool acquired = false;
            try
            {
                try
                {
                    await _nativeWork.WaitAsync(_disposeCts.Token).ConfigureAwait(true);
                    acquired = true;
                }
                catch (OperationCanceledException)
                {
                    Volatile.Write(ref _pending, 0);
                    return;
                }

                while (Interlocked.Exchange(ref _pending, 0) != 0)
                {
                    if (IsDisposed || !_attached)
                    {
                        await ReleaseResourcesAsync(explicitClear: true);
                        continue;
                    }
                    if (_explicitReleaseRequested)
                    {
                        _explicitReleaseRequested = false;
                        await ReleaseResourcesAsync(explicitClear: true);
                        continue;
                    }
                    // Transient preview hide: keep the GPU device and swapchain targets alive to avoid redundant recreation.
                    if (!IsEffectivelyVisible || _payload == null || Bounds.Width <= 0 || Bounds.Height <= 0)
                    {
                        continue;
                    }
                    await InitializeBackendAsync();
                    if (_glView != null)
                    {
                        _glView.RequestNextFrameRendering();
                        return;
                    }
                    if (IsDisposed || !_attached)
                    {
                        await ReleaseResourcesAsync(explicitClear: true);
                        continue;
                    }
                    if (!IsEffectivelyVisible || _payload == null || Bounds.Width <= 0 || Bounds.Height <= 0)
                    {
                        continue;
                    }
                    var topLevel = TopLevel.GetTopLevel(this);
                    if (topLevel == null)
                    {
                        continue;
                    }
                    var surface = _surface!;
                    var renderer = _renderer!;
                    var size = PixelSize.FromSize(Bounds.Size, topLevel.RenderScaling);
                    if (renderer.TargetWidth > 0 && (renderer.TargetWidth != size.Width || renderer.TargetHeight != size.Height))
                    {
                        await surface.ResetAsync();
                        renderer.ReleaseImages(includeSource: false);
                    }
                    var upload = _payload;
                    if (upload == null) continue;
                    if (_uploadPending)
                    {
                        _uploadPending = false;
                        await Task.Run(() => renderer.SetImage(upload));
                        if (Volatile.Read(ref _pending) != 0 || IsDisposed || !_attached || !IsEffectivelyVisible) continue;
                    }
                    var handle = renderer.Render(size.Width, size.Height, panOffset.X, panOffset.Y, zoomLevel, channelMask);
                    await surface.PresentAsync(renderer.Device, handle, size.Width, size.Height);
                }
            }
            catch (ObjectDisposedException)
            {
                Volatile.Write(ref _pending, 0);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _pending, 0);
                Logger.Warning($"TextureGLPreviewControl render failed: {ex.Message}");
                if (!IsDisposed)
                {
                    RaiseGpuError(ex.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _scheduled, 0);
                if (acquired)
                {
                    _nativeWork.Release();
                }
                ReleaseNativeWorkRef();
                if (Volatile.Read(ref _pending) != 0 && !IsDisposed) RequestNextFrameRendering();
            }
        }

        private async Task ReleaseResourcesAsync(bool explicitClear)
        {
            if (_surface == null) return;
            var surface = _surface;
            var renderer = _renderer!;
            if (!_attached || IsDisposed)
            {
                _surface = null;
                _renderer = null;
                HasGlCapabilities = false;
                try { await surface.DisposeAsync(); }
                finally { renderer.Dispose(); }
            }
            else if (explicitClear && (renderer.TargetWidth > 0 || !_uploadPending))
            {
                await surface.ResetAsync();
                renderer.ReleaseImages(includeSource: true);
                _uploadPending = true;
            }
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        }

        public static PreparedGpuTexturePayload PrepareGpuTexturePayload(
            Texture2D texture,
            GlCapabilities capabilities,
            CancellationToken cancellationToken = default)
        {
            return PrepareGpuTexturePayload(texture, capabilities, crunchUnpacker: null, cancellationToken);
        }

        internal static PreparedGpuTexturePayload PrepareGpuTexturePayload(
            Texture2D texture,
            GlCapabilities capabilities,
            Func<byte[], TextureFormat, int[]?, byte[]?>? crunchUnpacker,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(texture);
            cancellationToken.ThrowIfCancellationRequested();

            int width = texture.m_Width;
            int height = texture.m_Height;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException($"Invalid texture dimensions: {width}x{height}.");
            }

            TextureFormat sourceFormat = texture.m_TextureFormat;
            byte[] rawBytes = texture.image_data.GetData();
            cancellationToken.ThrowIfCancellationRequested();

            if (rawBytes == null || rawBytes.Length == 0)
            {
                throw new InvalidOperationException($"Texture {texture.m_Name} has no image data.");
            }

            byte[] dataToUpload = rawBytes;
            TextureFormat uploadFormat = sourceFormat;
            bool wasCrunchUnpacked = false;

            if (sourceFormat == TextureFormat.DXT1Crunched || sourceFormat == TextureFormat.DXT5Crunched ||
                sourceFormat == TextureFormat.ETC_RGB4Crunched || sourceFormat == TextureFormat.ETC2_RGBA8Crunched)
            {
                byte[]? unpacked = crunchUnpacker != null
                    ? crunchUnpacker(rawBytes, sourceFormat, texture.version)
                    : UnpackCrunchedTextureBytes(rawBytes, sourceFormat, texture.version);
                cancellationToken.ThrowIfCancellationRequested();
                if (unpacked != null && unpacked.Length > 0)
                {
                    dataToUpload = unpacked;
                    wasCrunchUnpacked = true;
                    uploadFormat = sourceFormat switch
                    {
                        TextureFormat.DXT1Crunched => TextureFormat.DXT1,
                        TextureFormat.DXT5Crunched => TextureFormat.DXT5,
                        TextureFormat.ETC_RGB4Crunched => TextureFormat.ETC_RGB4,
                        TextureFormat.ETC2_RGBA8Crunched => TextureFormat.ETC2_RGBA8,
                        _ => sourceFormat
                    };
                }
            }

            int mip0Size = GetMip0Size(uploadFormat, width, height);
            bool hasFullMip0 = mip0Size > 0 && dataToUpload.Length >= mip0Size;

            if (hasFullMip0 && TryResolveCompressedInternalFormat(uploadFormat, capabilities, out int glInternalFormat))
            {
                int maxMips = PreviewTextureFormatInfo.ComputeFullMipCount(width, height);
                int requestedMips = wasCrunchUnpacked ? 1 : Math.Clamp(texture.m_MipCount, 1, maxMips);
                int validMips = 0;
                long totalCompressedLength = 0;
                for (int level = 0; level < requestedMips; level++)
                {
                    int mw = Math.Max(1, width >> level);
                    int mh = Math.Max(1, height >> level);
                    int levelSize = GetMip0Size(uploadFormat, mw, mh);
                    if (levelSize <= 0 || totalCompressedLength + levelSize > dataToUpload.Length)
                    {
                        break;
                    }
                    totalCompressedLength += levelSize;
                    validMips++;
                }
                if (validMips == 0)
                {
                    validMips = 1;
                    totalCompressedLength = mip0Size;
                }

                return new PreparedGpuTexturePayload
                {
                    Data = dataToUpload,
                    DataLength = mip0Size,
                    Width = width,
                    Height = height,
                    SourceFormat = sourceFormat,
                    UploadFormat = uploadFormat,
                    UploadKind = PreparedGpuTextureUploadKind.Compressed,
                    GlInternalFormat = glInternalFormat,
                    NeedsYFlip = false,
                    WasCrunchUnpacked = wasCrunchUnpacked,
                    WasCpuDecoded = false,
                    TargetCapabilities = capabilities,
                    MipCount = validMips,
                    TotalCompressedLength = (int)totalCompressedLength
                };
            }

            if (hasFullMip0 && uploadFormat == TextureFormat.RGBA32)
            {
                return new PreparedGpuTexturePayload
                {
                    Data = dataToUpload,
                    DataLength = mip0Size,
                    Width = width,
                    Height = height,
                    SourceFormat = sourceFormat,
                    UploadFormat = TextureFormat.RGBA32,
                    UploadKind = PreparedGpuTextureUploadKind.Rgba32,
                    GlInternalFormat = 0,
                    NeedsYFlip = false,
                    WasCrunchUnpacked = wasCrunchUnpacked,
                    WasCpuDecoded = false,
                    TargetCapabilities = capabilities
                };
            }

            if (hasFullMip0 && uploadFormat == TextureFormat.BGRA32)
            {
                if (capabilities.SupportsBgraUpload)
                {
                    return new PreparedGpuTexturePayload
                    {
                        Data = dataToUpload,
                        DataLength = mip0Size,
                        Width = width,
                        Height = height,
                        SourceFormat = sourceFormat,
                        UploadFormat = TextureFormat.BGRA32,
                        UploadKind = PreparedGpuTextureUploadKind.Bgra32,
                        GlInternalFormat = 0,
                        NeedsYFlip = false,
                        WasCrunchUnpacked = wasCrunchUnpacked,
                        WasCpuDecoded = false,
                        TargetCapabilities = capabilities
                    };
                }

                byte[] rgbaBytes = new byte[mip0Size];
                Texture2DConverter.SwizzleRgbaBgra(dataToUpload.AsSpan(0, mip0Size), rgbaBytes.AsSpan(0, mip0Size));
                cancellationToken.ThrowIfCancellationRequested();
                return new PreparedGpuTexturePayload
                {
                    Data = rgbaBytes,
                    DataLength = mip0Size,
                    Width = width,
                    Height = height,
                    SourceFormat = sourceFormat,
                    UploadFormat = TextureFormat.RGBA32,
                    UploadKind = PreparedGpuTextureUploadKind.Rgba32,
                    GlInternalFormat = 0,
                    NeedsYFlip = false,
                    WasCrunchUnpacked = wasCrunchUnpacked,
                    WasCpuDecoded = false,
                    TargetCapabilities = capabilities
                };
            }

            if (hasFullMip0 && uploadFormat == TextureFormat.RGB24)
            {
                return new PreparedGpuTexturePayload
                {
                    Data = dataToUpload,
                    DataLength = mip0Size,
                    Width = width,
                    Height = height,
                    SourceFormat = sourceFormat,
                    UploadFormat = TextureFormat.RGB24,
                    UploadKind = PreparedGpuTextureUploadKind.Rgb24,
                    GlInternalFormat = 0,
                    NeedsYFlip = false,
                    WasCrunchUnpacked = wasCrunchUnpacked,
                    WasCpuDecoded = false,
                    TargetCapabilities = capabilities
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            long requiredBytes = checked((long)width * height * 4L);
            if (requiredBytes > Array.MaxLength)
            {
                throw new OverflowException($"Decoded texture buffer size exceeds supported limits ({width}x{height}).");
            }

            int byteCount = checked((int)requiredBytes);
            byte[] decodedBytes = new byte[byteCount];
            var converter = new Texture2DConverter(texture);
            if (!converter.DecodeTexture2D(decodedBytes.AsSpan(0, byteCount)))
            {
                throw new InvalidOperationException($"Unable to decode texture format {sourceFormat} on CPU.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (capabilities.SupportsBgraUpload)
            {
                return new PreparedGpuTexturePayload
                {
                    Data = decodedBytes,
                    DataLength = byteCount,
                    Width = width,
                    Height = height,
                    SourceFormat = sourceFormat,
                    UploadFormat = TextureFormat.BGRA32,
                    UploadKind = PreparedGpuTextureUploadKind.Bgra32,
                    GlInternalFormat = 0,
                    NeedsYFlip = false,
                    WasCrunchUnpacked = wasCrunchUnpacked,
                    WasCpuDecoded = true,
                    TargetCapabilities = capabilities
                };
            }

            Texture2DConverter.SwizzleRgbaBgra(decodedBytes.AsSpan(0, byteCount), decodedBytes.AsSpan(0, byteCount));
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedGpuTexturePayload
            {
                Data = decodedBytes,
                DataLength = byteCount,
                Width = width,
                Height = height,
                SourceFormat = sourceFormat,
                UploadFormat = TextureFormat.RGBA32,
                UploadKind = PreparedGpuTextureUploadKind.Rgba32,
                GlInternalFormat = 0,
                NeedsYFlip = false,
                WasCrunchUnpacked = wasCrunchUnpacked,
                WasCpuDecoded = true,
                TargetCapabilities = capabilities
            };
        }

        public static PreparedGpuTexturePayload PrepareGpuImagePayload(
            SKBitmap image,
            GlCapabilities capabilities,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(image);
            cancellationToken.ThrowIfCancellationRequested();

            int width = image.Width;
            int height = image.Height;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException($"Invalid image dimensions: {width}x{height}.");
            }

            int byteCount = checked(width * height * 4);
            byte[] pixels = new byte[byteCount];
            image.CopyBgraPixelsTo(pixels);
            cancellationToken.ThrowIfCancellationRequested();

            if (capabilities.SupportsBgraUpload)
            {
                return new PreparedGpuTexturePayload
                {
                    Data = pixels,
                    DataLength = byteCount,
                    Width = width,
                    Height = height,
                    SourceFormat = TextureFormat.BGRA32,
                    UploadFormat = TextureFormat.BGRA32,
                    UploadKind = PreparedGpuTextureUploadKind.Bgra32,
                    GlInternalFormat = 0,
                    NeedsYFlip = true,
                    Premultiplied = image.AlphaType == SKAlphaType.Premul,
                    WasCrunchUnpacked = false,
                    WasCpuDecoded = false,
                    TargetCapabilities = capabilities
                };
            }

            Texture2DConverter.SwizzleRgbaBgra(pixels.AsSpan(0, byteCount), pixels.AsSpan(0, byteCount));
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedGpuTexturePayload
            {
                Data = pixels,
                DataLength = byteCount,
                Width = width,
                Height = height,
                SourceFormat = TextureFormat.BGRA32,
                UploadFormat = TextureFormat.RGBA32,
                UploadKind = PreparedGpuTextureUploadKind.Rgba32,
                GlInternalFormat = 0,
                NeedsYFlip = true,
                Premultiplied = image.AlphaType == SKAlphaType.Premul,
                WasCrunchUnpacked = false,
                WasCpuDecoded = false,
                TargetCapabilities = capabilities
            };
        }

        private static byte[]? UnpackCrunchedTextureBytes(byte[] rawBytes, TextureFormat format, int[]? version)
        {
            try
            {
                if (version != null && version.Length >= 2 && (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3))
                    || format == TextureFormat.ETC_RGB4Crunched
                    || format == TextureFormat.ETC2_RGBA8Crunched)
                {
                    return TextureDecoder.UnpackUnityCrunch(rawBytes);
                }

                return TextureDecoder.UnpackCrunch(rawBytes);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Crunch unpack failed: {ex.Message}");
                return null;
            }
        }

        public void SetPreparedTexture(PreparedGpuTexturePayload payload)
        {
            ArgumentNullException.ThrowIfNull(payload);
            _payload = payload;
            _uploadPending = true;
            ResetPanAndZoom();
        }

        public void SetTexture(Texture2D texture)
        {
            SetPreparedTexture(PrepareGpuTexturePayload(texture, CurrentGlCapabilities));
        }

        public void SetImage(SKBitmap image)
        {
            var payload = PrepareGpuImagePayload(image, CurrentGlCapabilities);
            SetPreparedTexture(payload);
        }

        public void SetChannels(bool[] channels)
        {
            for (int i = 0; i < 4; i++)
            {
                channelMask[i] = channels[i];
            }
            RequestNextFrameRendering();
        }

        public void ResetPanAndZoom()
        {
            panOffset = Vector2.Zero;
            zoomLevel = 1.0f;
            RequestNextFrameRendering();
        }

        public bool TryCaptureViewport(out float panX, out float panY, out float zoom)
        {
            if (IsDisposed || (!hasTexture && _payload == null))
            {
                panX = 0f;
                panY = 0f;
                zoom = 1.0f;
                return false;
            }

            panX = panOffset.X;
            panY = panOffset.Y;
            zoom = zoomLevel;
            return true;
        }

        public bool TryRestoreViewport(float panX, float panY, float zoom)
        {
            if (IsDisposed || !float.IsFinite(panX) || !float.IsFinite(panY) || !float.IsFinite(zoom) || zoom <= 0f)
            {
                return false;
            }

            panOffset = new Vector2(panX, panY);
            zoomLevel = Math.Clamp(zoom, 0.05f, 100f);
            RequestNextFrameRendering();
            return true;
        }

        private void RaiseGpuError(string message)
        {
            try
            {
                GpuErrorOccurred?.Invoke(message);
            }
            catch (Exception handlerEx)
            {
                Logger.Warning($"TextureGLPreviewControl GpuErrorOccurred handler failed: {handlerEx.Message}");
            }
        }

        private void OnOpenGlInit(GlInterface gl)
        {
            TaskCompletionSource<GlCapabilities> ready;
            lock (_glReadyLock)
            {
                ready = _glReady;
            }
            try
            {
                GL.LoadBindings(new AvaloniaBindingsContext(gl));
                var queriedCapabilities = QueryGlCapabilities(gl);
                _capabilities = queriedCapabilities;
                HasGlCapabilities = true;

                bool isGles = queriedCapabilities.IsOpenGles;
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";

                GL.ClearColor(0.15f, 0.15f, 0.15f, 1.0f);

                pgmID = 0;
                vao = vbo = ebo = glTextureId = 0;
                hasTexture = false;

                int newProgram = GL.CreateProgram();
                try
                {
                    LoadShaderFromString($"{glslVersion}\n{vsSource}", ShaderType.VertexShader, newProgram, out _);
                    LoadShaderFromString($"{glslVersion}\n{precision}\n{fsSource}", ShaderType.FragmentShader, newProgram, out _);
                    GL.LinkProgram(newProgram);

                    GL.GetProgram(newProgram, GetProgramParameterName.LinkStatus, out int status);
                    if (status == 0)
                    {
                        string log = GL.GetProgramInfoLog(newProgram);
                        throw new Exception($"GL Program link error: {log}");
                    }
                    pgmID = newProgram;
                    newProgram = 0;
                }
                finally
                {
                    if (newProgram != 0)
                    {
                        GL.DeleteProgram(newProgram);
                    }
                }

                uniformTexture = GL.GetUniformLocation(pgmID, "mainTex");
                uniformMvp = GL.GetUniformLocation(pgmID, "u_mvp");
                uniformChannelMask = GL.GetUniformLocation(pgmID, "channelMask");
                uniformIsAlphaOnly = GL.GetUniformLocation(pgmID, "isAlphaOnly");
                uniformYFlip = GL.GetUniformLocation(pgmID, "yFlip");

                ready.TrySetResult(queriedCapabilities);

                _uploadPending = _payload != null;
                if (_uploadPending) RequestNextFrameRendering();
            }
            catch (Exception ex)
            {
                HasGlCapabilities = false;
                ready.TrySetException(ex);
                RaiseGpuError($"OpenGL initialization failed: {ex.Message}");
            }
        }

        private void OnOpenGlDeinit(GlInterface gl)
        {
            try
            {
                GL.LoadBindings(new AvaloniaBindingsContext(gl));
            }
            catch
            {
            }

            try { CleanupBuffers(); }
            catch (Exception ex) { Logger.Debug($"TextureGLPreviewControl CleanupBuffers failed: {ex.Message}"); }
            finally { vao = vbo = ebo = 0; }

            try
            {
                if (pgmID != 0)
                {
                    GL.DeleteProgram(pgmID);
                }
            }
            catch (Exception ex) { Logger.Debug($"TextureGLPreviewControl DeleteProgram failed: {ex.Message}"); }
            finally { pgmID = 0; }

            try
            {
                if (glTextureId != 0)
                {
                    GL.DeleteTexture(glTextureId);
                }
            }
            catch (Exception ex) { Logger.Debug($"TextureGLPreviewControl DeleteTexture failed: {ex.Message}"); }
            finally { glTextureId = 0; }

            hasTexture = false;
            _uploadedTextureBytes = 0L;
            HasGlCapabilities = false;
            _explicitReleaseRequested = false;

            TaskCompletionSource<GlCapabilities> previousReady;
            lock (_glReadyLock)
            {
                previousReady = _glReady;
                if (!IsDisposed)
                {
                    _glReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            previousReady.TrySetCanceled();
        }

        private void OnOpenGlRender(GlInterface gl)
        {
            try
            {
                if (_explicitReleaseRequested || IsDisposed)
                {
                    _explicitReleaseRequested = false;
                    hasTexture = false;
                    try { GL.LoadBindings(new AvaloniaBindingsContext(gl)); } catch { }
                    if (glTextureId != 0)
                    {
                        GL.DeleteTexture(glTextureId);
                        glTextureId = 0;
                    }
                    _uploadedTextureBytes = 0L;
                    CleanupBuffers();
                    GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                    return;
                }

                if (_uploadPending && _payload is { } prepared)
                {
                    _uploadPending = false;
                    hasTexture = false;
                    if (glTextureId != 0)
                    {
                        GL.DeleteTexture(glTextureId);
                        glTextureId = 0;
                    }
                    _uploadedTextureBytes = 0L;
                    try
                    {
                        UploadPreparedTexture(prepared);
                    }
                    catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
                    {
                        GL.Finish();
                        DrainGlErrors();
                        UploadPreparedTexture(prepared);
                    }
                    currentNeedsYFlip = prepared.NeedsYFlip;
                    hasTexture = true;
                }

                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

                if (!hasTexture || glTextureId == 0)
                {
                    return;
                }

                // Adjust Viewport
                GL.Viewport(0, 0, (int)Math.Max(1, Bounds.Width), (int)Math.Max(1, Bounds.Height));

                // Setup MVP matrix
                float controlAspect = (float)(Bounds.Width / (Bounds.Height == 0 ? 1 : Bounds.Height));
                Matrix4 proj;
                if (controlAspect >= 1.0f)
                {
                    proj = Matrix4.CreateOrthographicOffCenter(-controlAspect, controlAspect, -1f, 1f, -1f, 1f);
                }
                else
                {
                    proj = Matrix4.CreateOrthographicOffCenter(-1f, 1f, -1f / controlAspect, 1f / controlAspect, -1f, 1f);
                }

                float quadW = 1.0f;
                float quadH = 1.0f;
                if (textureWidth >= textureHeight)
                {
                    quadW = 1.0f;
                    quadH = (float)textureHeight / textureWidth;
                }
                else
                {
                    quadW = (float)textureWidth / textureHeight;
                    quadH = 1.0f;
                }

                Matrix4 model = Matrix4.CreateScale(quadW, quadH, 1.0f);
                Matrix4 view = Matrix4.CreateScale(zoomLevel) * Matrix4.CreateTranslation(panOffset.X, panOffset.Y, 0.0f);
                Matrix4 mvp = model * view * proj;

                // Setup VAO and VBO if not already created
                if (vao == 0)
                {
                    // Quad vertices: Position (X, Y) and UV (U, V)
                    float[] vertices = new float[]
                    {
                        -1.0f, -1.0f,  0.0f, 0.0f,
                         1.0f, -1.0f,  1.0f, 0.0f,
                         1.0f,  1.0f,  1.0f, 1.0f,
                        -1.0f,  1.0f,  0.0f, 1.0f
                    };

                    int[] indices = new int[]
                    {
                        0, 1, 2,
                        2, 3, 0
                    };

                    long vertexBytes = (long)vertices.Length * sizeof(float);
                    long indexBytes = (long)indices.Length * sizeof(int);
                    try
                    {
                        GL.GenVertexArrays(1, out vao);
                        GL.BindVertexArray(vao);

                        DrainGlErrors();
                        GL.GenBuffers(1, out vbo);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)vertexBytes, vertices, BufferUsageHint.StaticDraw);
                        CheckGlError("TextureGLPreviewControl.QuadVbo", vertexBytes);

                        DrainGlErrors();
                        GL.GenBuffers(1, out ebo);
                        GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)indexBytes, indices, BufferUsageHint.StaticDraw);
                        CheckGlError("TextureGLPreviewControl.QuadEbo", indexBytes);

                        int stride = 4 * sizeof(float);
                        GL.VertexAttribPointer(LocationPosition, 2, VertexAttribPointerType.Float, false, stride, 0);
                        GL.EnableVertexAttribArray(LocationPosition);

                        GL.VertexAttribPointer(LocationTexCoord, 2, VertexAttribPointerType.Float, false, stride, (IntPtr)(2 * sizeof(float)));
                        GL.EnableVertexAttribArray(LocationTexCoord);

                        _quadVertexBufferBytes = vertexBytes;
                        _quadIndexBufferBytes = indexBytes;
                    }
                    catch
                    {
                        CleanupBuffers();
                        throw;
                    }
                    finally
                    {
                        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                        GL.BindVertexArray(0);
                    }
                }

                GL.UseProgram(pgmID);

                // Bind texture
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, glTextureId);
                GL.Uniform1(uniformTexture, 0);

                // Set uniforms
                GL.UniformMatrix4(uniformMvp, false, ref mvp);
                GL.Uniform1(uniformYFlip, currentNeedsYFlip ? 1 : 0);

                // Channel masking
                GL.Uniform4(uniformChannelMask, channelMask[0] ? 1.0f : 0.0f, channelMask[1] ? 1.0f : 0.0f, channelMask[2] ? 1.0f : 0.0f, channelMask[3] ? 1.0f : 0.0f);

                bool alphaOnly = !channelMask[0] && !channelMask[1] && !channelMask[2] && channelMask[3];
                GL.Uniform1(uniformIsAlphaOnly, alphaOnly ? 1 : 0);

                // Draw
                GL.BindVertexArray(vao);
                GL.DrawElements(BeginMode.Triangles, 6, DrawElementsType.UnsignedInt, 0);
                GL.BindVertexArray(0);

                GL.UseProgram(0);
            }
            catch (Exception ex)
            {
                RaiseGpuError($"OpenGL rendering failed: {ex.Message}");
            }
        }

        private unsafe void UploadPreparedTexture(PreparedGpuTexturePayload payload)
        {
            textureWidth = payload.Width;
            textureHeight = payload.Height;

            var capabilities = CurrentGlCapabilities;
            DrainGlErrors();

            glTextureId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, glTextureId);

            if (payload.UploadKind == PreparedGpuTextureUploadKind.Compressed)
            {
                int mipCount = Math.Max(1, payload.MipCount);
                int totalLength = payload.TotalCompressedLength > 0 ? payload.TotalCompressedLength : payload.DataLength;
                int uploadedMips = 0;
                long uploadedBytes = 0L;
                ErrorCode mip0Error = ErrorCode.NoError;

                fixed (byte* pData = payload.Data)
                {
                    int offset = 0;
                    for (int level = 0; level < mipCount; level++)
                    {
                        int mw = Math.Max(1, payload.Width >> level);
                        int mh = Math.Max(1, payload.Height >> level);
                        int levelSize = level == 0
                            ? payload.DataLength
                            : GetMip0Size(payload.UploadFormat, mw, mh);
                        if (levelSize <= 0 || offset + levelSize > totalLength || offset + levelSize > payload.Data.Length)
                        {
                            break;
                        }

                        GL.CompressedTexImage2D(
                            TextureTarget.Texture2D,
                            level,
                            (InternalFormat)payload.GlInternalFormat,
                            mw,
                            mh,
                            0,
                            levelSize,
                            (IntPtr)(pData + offset));

                        ErrorCode err = GL.GetError();
                        if (err == ErrorCode.OutOfMemory)
                        {
                            GL.DeleteTexture(glTextureId);
                            glTextureId = 0;
                            _uploadedTextureBytes = 0L;
                            DrainGlErrors();
                            throw new GpuMemoryAllocationException(
                                $"CompressedTexImage2D ran out of memory at mip level {level}.",
                                GpuAllocationFailureKind.OutOfDeviceMemory,
                                "OpenGL",
                                requestedBytes: uploadedBytes + levelSize,
                                nativeErrorCode: (int)ErrorCode.OutOfMemory);
                        }
                        if (err != ErrorCode.NoError)
                        {
                            if (level == 0)
                            {
                                mip0Error = err;
                            }
                            DrainGlErrors();
                            break;
                        }

                        offset += levelSize;
                        uploadedBytes += levelSize;
                        uploadedMips++;
                    }
                }

                if (uploadedMips > 0)
                {
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, uploadedMips - 1);
                    SetupTextureParameters(hasMipmaps: uploadedMips > 1);
                    _uploadedTextureBytes = uploadedBytes;
                    return;
                }

                GL.DeleteTexture(glTextureId);
                glTextureId = 0;
                _uploadedTextureBytes = 0L;
                DrainGlErrors();
                throw new Exception($"CompressedTexImage2D failed with OpenGL error: {mip0Error}");
            }

            long expectedBytes = payload.UploadKind == PreparedGpuTextureUploadKind.Rgb24
                ? (long)payload.Width * payload.Height * 3L
                : (long)payload.Width * payload.Height * 4L;

            switch (payload.UploadKind)
            {
                case PreparedGpuTextureUploadKind.Rgba32:
                    GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, payload.Width, payload.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, payload.Data);
                    break;

                case PreparedGpuTextureUploadKind.Bgra32:
                    if (capabilities.SupportsBgraUpload)
                    {
                        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, payload.Width, payload.Height, 0, PixelFormat.Bgra, PixelType.UnsignedByte, payload.Data);
                    }
                    else
                    {
                        byte[] rgbaBytes = BigArrayPool<byte>.Shared.Rent(payload.DataLength);
                        try
                        {
                            Texture2DConverter.SwizzleRgbaBgra(payload.Data.AsSpan(0, payload.DataLength), rgbaBytes.AsSpan(0, payload.DataLength));
                            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, payload.Width, payload.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, rgbaBytes);
                        }
                        finally
                        {
                            BigArrayPool<byte>.Shared.Return(rgbaBytes);
                        }
                    }
                    break;

                case PreparedGpuTextureUploadKind.Rgb24:
                    GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                    try
                    {
                        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgb, payload.Width, payload.Height, 0, PixelFormat.Rgb, PixelType.UnsignedByte, payload.Data);
                    }
                    finally
                    {
                        GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                    }
                    break;
            }

            try
            {
                CheckGlError("TexImage2D", expectedBytes);
            }
            catch
            {
                GL.DeleteTexture(glTextureId);
                glTextureId = 0;
                _uploadedTextureBytes = 0L;
                throw;
            }

            _uploadedTextureBytes = expectedBytes;
            SetupTextureParameters();
        }

        private static GlCapabilities QueryGlCapabilities(GlInterface gl)
        {
            var version = gl.ContextInfo?.Version;
            bool isGles = version.HasValue && version.Value.Type == GlProfileType.OpenGLES;
            int major = version?.Major ?? 0;
            int minor = version?.Minor ?? 0;

            if (major == 0)
            {
                while (GL.GetError() != ErrorCode.NoError) { }
                GL.GetInteger(GetPName.MajorVersion, out major);
                GL.GetInteger(GetPName.MinorVersion, out minor);
                if (GL.GetError() != ErrorCode.NoError || major <= 0)
                {
                    major = 2;
                    minor = 1;
                    while (GL.GetError() != ErrorCode.NoError) { }
                }
            }

            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (gl.ContextInfo?.Extensions != null)
            {
                foreach (var ext in gl.ContextInfo.Extensions)
                {
                    if (!string.IsNullOrWhiteSpace(ext))
                    {
                        extensions.Add(ext);
                    }
                }
            }

            if (extensions.Count == 0)
            {
                while (GL.GetError() != ErrorCode.NoError) { }
                if (major >= 3)
                {
                    GL.GetInteger(GetPName.NumExtensions, out int numExt);
                    if (GL.GetError() == ErrorCode.NoError && numExt > 0)
                    {
                        for (int i = 0; i < numExt; i++)
                        {
                            string? ext = GL.GetString(StringNameIndexed.Extensions, i);
                            if (!string.IsNullOrWhiteSpace(ext))
                            {
                                extensions.Add(ext);
                            }
                        }
                    }
                }
                else
                {
                    string? extStr = GL.GetString(StringName.Extensions);
                    if (GL.GetError() == ErrorCode.NoError && !string.IsNullOrEmpty(extStr))
                    {
                        foreach (var ext in extStr.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            extensions.Add(ext);
                        }
                    }
                }
                while (GL.GetError() != ErrorCode.NoError) { }
            }

            return GlCapabilities.FromVersionAndExtensions(isGles, major, minor, extensions);
        }

        public static int GetMip0Size(TextureFormat format, int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                return 0;
            }

            long BlockBytes(int bw, int bh, int bytesPerBlock)
            {
                long blocksX = ((long)width + bw - 1) / bw;
                long blocksY = ((long)height + bh - 1) / bh;
                return blocksX * blocksY * bytesPerBlock;
            }

            long size = format switch
            {
                TextureFormat.DXT1 or
                TextureFormat.BC4 or
                TextureFormat.ETC_RGB4 or
                TextureFormat.ETC_RGB4_3DS or
                TextureFormat.ETC2_RGB or
                TextureFormat.ETC2_RGBA1 or
                TextureFormat.EAC_R or
                TextureFormat.EAC_R_SIGNED or
                TextureFormat.ATC_RGB4 or
                TextureFormat.PVRTC_RGB4 or
                TextureFormat.PVRTC_RGBA4 => BlockBytes(4, 4, 8),

                TextureFormat.PVRTC_RGB2 or
                TextureFormat.PVRTC_RGBA2 => BlockBytes(8, 4, 8),

                TextureFormat.DXT3 or
                TextureFormat.DXT5 or
                TextureFormat.BC5 or
                TextureFormat.BC6H or
                TextureFormat.BC7 or
                TextureFormat.ETC2_RGBA8 or
                TextureFormat.ETC_RGBA8_3DS or
                TextureFormat.EAC_RG or
                TextureFormat.EAC_RG_SIGNED or
                TextureFormat.ATC_RGBA8 or
                TextureFormat.ASTC_RGB_4x4 or
                TextureFormat.ASTC_RGBA_4x4 or
                TextureFormat.ASTC_HDR_4x4 => BlockBytes(4, 4, 16),

                TextureFormat.ASTC_RGB_5x5 or
                TextureFormat.ASTC_RGBA_5x5 or
                TextureFormat.ASTC_HDR_5x5 => BlockBytes(5, 5, 16),

                TextureFormat.ASTC_RGB_6x6 or
                TextureFormat.ASTC_RGBA_6x6 or
                TextureFormat.ASTC_HDR_6x6 => BlockBytes(6, 6, 16),

                TextureFormat.ASTC_RGB_8x8 or
                TextureFormat.ASTC_RGBA_8x8 or
                TextureFormat.ASTC_HDR_8x8 => BlockBytes(8, 8, 16),

                TextureFormat.ASTC_RGB_10x10 or
                TextureFormat.ASTC_RGBA_10x10 or
                TextureFormat.ASTC_HDR_10x10 => BlockBytes(10, 10, 16),

                TextureFormat.ASTC_RGB_12x12 or
                TextureFormat.ASTC_RGBA_12x12 or
                TextureFormat.ASTC_HDR_12x12 => BlockBytes(12, 12, 16),

                TextureFormat.Alpha8 or
                TextureFormat.R8 => (long)width * height,

                TextureFormat.ARGB4444 or
                TextureFormat.RGBA4444 or
                TextureFormat.RGB565 or
                TextureFormat.R16 or
                TextureFormat.RG16 or
                TextureFormat.RHalf or
                TextureFormat.YUY2 => (long)width * height * 2L,

                TextureFormat.RGB24 or
                TextureFormat.BGR24 => (long)width * height * 3L,

                TextureFormat.RGBA32 or
                TextureFormat.ARGB32 or
                TextureFormat.BGRA32 or
                TextureFormat.RGB9e5Float or
                TextureFormat.RG32 or
                TextureFormat.RGHalf or
                TextureFormat.RFloat => (long)width * height * 4L,

                TextureFormat.RGB48 => (long)width * height * 6L,

                TextureFormat.RGBAHalf or
                TextureFormat.RGFloat or
                TextureFormat.RGBA64 => (long)width * height * 8L,

                TextureFormat.RGBFloat => (long)width * height * 12L,

                TextureFormat.RGBAFloat or
                TextureFormat.ARGBFloat => (long)width * height * 16L,

                _ => (long)width * height * 4L
            };

            return size <= int.MaxValue ? (int)size : 0;
        }

        public static bool TryResolveCompressedInternalFormat(
            TextureFormat format,
            GlCapabilities capabilities,
            out int glInternalFormat,
            bool srgb = false)
        {
            glInternalFormat = 0;

            switch (format)
            {
                case TextureFormat.DXT1:
                    if (!capabilities.SupportsS3tc) return false;
                    glInternalFormat = srgb ? 0x8C4C : 0x83F0; // GL_COMPRESSED_SRGB_S3TC_DXT1_EXT / GL_COMPRESSED_RGB_S3TC_DXT1_EXT
                    return true;
                case TextureFormat.DXT3:
                    if (!capabilities.SupportsS3tc) return false;
                    glInternalFormat = srgb ? 0x8C4E : 0x83F2; // GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT3_EXT / GL_COMPRESSED_RGBA_S3TC_DXT3_EXT
                    return true;
                case TextureFormat.DXT5:
                    if (!capabilities.SupportsS3tc) return false;
                    glInternalFormat = srgb ? 0x8C4F : 0x83F3; // GL_COMPRESSED_SRGB_ALPHA_S3TC_DXT5_EXT / GL_COMPRESSED_RGBA_S3TC_DXT5_EXT
                    return true;
                case TextureFormat.BC4:
                    if (!capabilities.SupportsRgtc) return false;
                    glInternalFormat = 0x8DBB; // GL_COMPRESSED_RED_RGTC1
                    return true;
                case TextureFormat.BC5:
                    if (!capabilities.SupportsRgtc) return false;
                    glInternalFormat = 0x8DBD; // GL_COMPRESSED_RG_RGTC2
                    return true;
                case TextureFormat.BC6H:
                    if (!capabilities.SupportsBptc) return false;
                    glInternalFormat = 0x8E8F; // GL_COMPRESSED_RGB_BPTC_UNSIGNED_FLOAT
                    return true;
                case TextureFormat.BC7:
                    if (!capabilities.SupportsBptc) return false;
                    glInternalFormat = srgb ? 0x8E8D : 0x8E8C; // GL_COMPRESSED_SRGB_ALPHA_BPTC_UNORM / GL_COMPRESSED_RGBA_BPTC_UNORM
                    return true;

                case TextureFormat.ETC_RGB4:
                    if (capabilities.SupportsEtc2)
                    {
                        glInternalFormat = srgb ? 0x9275 : 0x9274; // GL_COMPRESSED_SRGB8_ETC2 / GL_COMPRESSED_RGB8_ETC2
                        return true;
                    }
                    if (!srgb && capabilities.SupportsEtc1)
                    {
                        glInternalFormat = 0x8D64; // GL_ETC1_RGB8_OES
                        return true;
                    }
                    return false;
                case TextureFormat.ETC2_RGB:
                    if (!capabilities.SupportsEtc2) return false;
                    glInternalFormat = srgb ? 0x9275 : 0x9274; // GL_COMPRESSED_SRGB8_ETC2 / GL_COMPRESSED_RGB8_ETC2
                    return true;
                case TextureFormat.ETC2_RGBA1:
                    if (!capabilities.SupportsEtc2) return false;
                    glInternalFormat = srgb ? 0x9277 : 0x9276; // GL_COMPRESSED_SRGB8_PUNCHTHROUGH_ALPHA1_ETC2 / GL_COMPRESSED_RGB8_PUNCHTHROUGH_ALPHA1_ETC2
                    return true;
                case TextureFormat.ETC2_RGBA8:
                    if (!capabilities.SupportsEtc2) return false;
                    glInternalFormat = srgb ? 0x9279 : 0x9278; // GL_COMPRESSED_SRGB8_ALPHA8_ETC2_EAC / GL_COMPRESSED_RGBA8_ETC2_EAC
                    return true;
                case TextureFormat.EAC_R:
                    if (srgb || !capabilities.SupportsEtc2) return false;
                    glInternalFormat = 0x9270; // GL_COMPRESSED_R11_EAC
                    return true;
                case TextureFormat.EAC_R_SIGNED:
                    if (srgb || !capabilities.SupportsEtc2) return false;
                    glInternalFormat = 0x9271; // GL_COMPRESSED_SIGNED_R11_EAC
                    return true;
                case TextureFormat.EAC_RG:
                    if (srgb || !capabilities.SupportsEtc2) return false;
                    glInternalFormat = 0x9272; // GL_COMPRESSED_RG11_EAC
                    return true;
                case TextureFormat.EAC_RG_SIGNED:
                    if (srgb || !capabilities.SupportsEtc2) return false;
                    glInternalFormat = 0x9273; // GL_COMPRESSED_SIGNED_RG11_EAC
                    return true;

                case TextureFormat.ASTC_RGB_4x4:
                case TextureFormat.ASTC_RGBA_4x4:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93D0 : 0x93B0; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_4x4_KHR / GL_COMPRESSED_RGBA_ASTC_4x4_KHR
                    return true;
                case TextureFormat.ASTC_RGB_5x5:
                case TextureFormat.ASTC_RGBA_5x5:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93D2 : 0x93B2; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_5x5_KHR / GL_COMPRESSED_RGBA_ASTC_5x5_KHR
                    return true;
                case TextureFormat.ASTC_RGB_6x6:
                case TextureFormat.ASTC_RGBA_6x6:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93D4 : 0x93B4; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_6x6_KHR / GL_COMPRESSED_RGBA_ASTC_6x6_KHR
                    return true;
                case TextureFormat.ASTC_RGB_8x8:
                case TextureFormat.ASTC_RGBA_8x8:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93D7 : 0x93B7; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_8x8_KHR / GL_COMPRESSED_RGBA_ASTC_8x8_KHR
                    return true;
                case TextureFormat.ASTC_RGB_10x10:
                case TextureFormat.ASTC_RGBA_10x10:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93DB : 0x93BB; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_10x10_KHR / GL_COMPRESSED_RGBA_ASTC_10x10_KHR
                    return true;
                case TextureFormat.ASTC_RGB_12x12:
                case TextureFormat.ASTC_RGBA_12x12:
                    if (!capabilities.SupportsAstcLdr) return false;
                    glInternalFormat = srgb ? 0x93DD : 0x93BD; // GL_COMPRESSED_SRGB8_ALPHA8_ASTC_12x12_KHR / GL_COMPRESSED_RGBA_ASTC_12x12_KHR
                    return true;

                case TextureFormat.ASTC_HDR_4x4:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93B0;
                    return true;
                case TextureFormat.ASTC_HDR_5x5:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93B2;
                    return true;
                case TextureFormat.ASTC_HDR_6x6:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93B4;
                    return true;
                case TextureFormat.ASTC_HDR_8x8:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93B7;
                    return true;
                case TextureFormat.ASTC_HDR_10x10:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93BB;
                    return true;
                case TextureFormat.ASTC_HDR_12x12:
                    if (srgb || !capabilities.SupportsAstcHdr) return false;
                    glInternalFormat = 0x93BD;
                    return true;

                default:
                    return false;
            }
        }

        private void SetupTextureParameters(bool hasMipmaps = false)
        {
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)(hasMipmaps ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear));
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        }

        private static void DrainGlErrors()
        {
            for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
            {
            }
        }

        private static void CheckGlError(string operation, long requestedBytes = 0L)
        {
            ErrorCode firstError = ErrorCode.NoError;
            bool sawOom = false;
            for (int i = 0; i < 32; i++)
            {
                ErrorCode err = GL.GetError();
                if (err == ErrorCode.NoError)
                {
                    break;
                }
                if (err == ErrorCode.OutOfMemory)
                {
                    sawOom = true;
                }
                else if (firstError == ErrorCode.NoError)
                {
                    firstError = err;
                }
            }

            if (sawOom)
            {
                throw new GpuMemoryAllocationException(
                    $"OpenGL out of memory during {operation}.",
                    GpuAllocationFailureKind.OutOfDeviceMemory,
                    "OpenGL",
                    requestedBytes: requestedBytes,
                    nativeErrorCode: (int)ErrorCode.OutOfMemory);
            }
            if (firstError != ErrorCode.NoError)
            {
                throw new InvalidOperationException($"OpenGL error {firstError} during {operation}.");
            }
        }

        private void CleanupBuffers()
        {
            if (vao != 0)
            {
                GL.DeleteVertexArrays(1, ref vao);
                vao = 0;
            }
            if (vbo != 0)
            {
                GL.DeleteBuffers(1, ref vbo);
                vbo = 0;
            }
            if (ebo != 0)
            {
                GL.DeleteBuffers(1, ref ebo);
                ebo = 0;
            }
            _quadVertexBufferBytes = 0L;
            _quadIndexBufferBytes = 0L;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            lastMousePos = e.GetPosition(this);
            e.Pointer.Capture(this);
            Focus();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var prop = e.GetCurrentPoint(this).Properties;
            if (prop.IsLeftButtonPressed || prop.IsRightButtonPressed)
            {
                var curPos = e.GetPosition(this);
                float dx = (float)(curPos.X - lastMousePos.X);
                float dy = (float)(curPos.Y - lastMousePos.Y);
                lastMousePos = curPos;

                float glDx = dx / (float)Bounds.Width * 2f;
                float glDy = -dy / (float)Bounds.Height * 2f;

                panOffset.X += glDx;
                panOffset.Y += glDy;

                RequestNextFrameRendering();
            }
            else
            {
                lastMousePos = e.GetPosition(this);
            }
            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            float delta = (float)e.Delta.Y;
            if (delta > 0)
                zoomLevel *= 1.15f;
            else if (delta < 0)
                zoomLevel /= 1.15f;

            zoomLevel = Math.Clamp(zoomLevel, 0.05f, 100f);
            RequestNextFrameRendering();
            e.Handled = true;
        }

        private void LoadShaderFromString(string source, ShaderType type, int program, out int shaderId)
        {
            shaderId = GL.CreateShader(type);
            try
            {
                GL.ShaderSource(shaderId, source);
                GL.CompileShader(shaderId);

                GL.GetShader(shaderId, ShaderParameter.CompileStatus, out int status);
                if (status == 0)
                {
                    string log = GL.GetShaderInfoLog(shaderId);
                    throw new Exception($"GL Shader compile error ({type}): {log}");
                }

                GL.AttachShader(program, shaderId);
            }
            finally
            {
                if (shaderId != 0)
                {
                    GL.DeleteShader(shaderId);
                    shaderId = 0;
                }
            }
        }

        private class AvaloniaBindingsContext : IBindingsContext
        {
            private readonly GlInterface _gl;
            public AvaloniaBindingsContext(GlInterface gl)
            {
                _gl = gl;
            }
            public IntPtr GetProcAddress(string procName)
            {
                return _gl.GetProcAddress(procName);
            }
        }
    }
}
