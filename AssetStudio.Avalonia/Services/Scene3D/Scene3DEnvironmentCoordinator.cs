#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class Scene3DEnvironmentCoordinator
{
    private readonly object _activeTasksLock = new();
    private readonly HashSet<Task> _activeTasks = new();
    private readonly Scene3DShaderViewSessionState _state;
    private readonly ISceneRenderingHost _host;
    private readonly Action<string, string, string> _logWarningOnce;
    private readonly Action<int, string> _handleFatalDeviceFailure;
    private readonly Action<int, bool> _updateStatus;
    private readonly Action _tickRender;
    private readonly Action<int> _tryReleaseIdleHeaders;

    public Scene3DEnvironmentCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        Action<string, string, string> logWarningOnce,
        Action<int, string> handleFatalDeviceFailure,
        Action<int, bool> updateStatus,
        Action tickRender,
        Action<int> tryReleaseIdleHeaders)
        : this(
            state,
            host,
            logWarningOnce,
            handleFatalDeviceFailure,
            updateStatus,
            tickRender,
            tryReleaseIdleHeaders,
            shaderSceneCacheProvider: null)
    {
    }

    public Scene3DEnvironmentCoordinator(
        Scene3DShaderViewSessionState state,
        ISceneRenderingHost host,
        Action<string, string, string> logWarningOnce,
        Action<int, string> handleFatalDeviceFailure,
        Action<int, bool> updateStatus,
        Action tickRender,
        Action<int> tryReleaseIdleHeaders,
        Func<ShaderPreviewSceneCache?>? shaderSceneCacheProvider)
    {
        _state = state;
        _host = host;
        _logWarningOnce = logWarningOnce;
        _handleFatalDeviceFailure = handleFatalDeviceFailure;
        _updateStatus = updateStatus;
        _tickRender = tickRender;
        _tryReleaseIdleHeaders = tryReleaseIdleHeaders;
        ShaderSceneCacheProvider = shaderSceneCacheProvider;
    }

    public Func<ShaderPreviewSceneCache?>? ShaderSceneCacheProvider { get; set; }

    private ShaderPreviewSceneCache ResolveShaderSceneCache()
        => ShaderSceneCacheProvider?.Invoke() ?? ShaderPreviewSceneCache.Shared;

    private void TrackTask(Task task)
    {
        lock (_activeTasksLock)
        {
            _activeTasks.Add(task);
        }
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var owner = (Scene3DEnvironmentCoordinator)state!;
                lock (owner._activeTasksLock)
                {
                    owner._activeTasks.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal Task DrainAsync()
    {
        Task[] pending;
        lock (_activeTasksLock)
        {
            if (_activeTasks.Count == 0)
            {
                return Task.CompletedTask;
            }
            pending = new Task[_activeTasks.Count];
            _activeTasks.CopyTo(pending);
        }
        return Task.WhenAll(pending);
    }

    public void StartEnvironmentLoadAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        SceneMaterialVariants? variants = null)
    {
        var snapshot = request.Snapshot;
        var capturedVariants = variants ?? _state.Variants;
        bool hasEnv = snapshot.Environment != null;
        bool hasLightmaps = snapshot.Lightmaps is { Count: > 0 };
        bool hasProbes = snapshot.ReflectionProbes is { Count: > 0 };
        bool hasUrpDecals = snapshot.Environment?.UrpDecalProjectors is { Count: > 0 };
        bool hasHdrpCookies = SceneLightmapPlanner.HasHdrpLightCookies(snapshot);
        bool hasAnyCookies = hasHdrpCookies || HasSceneLightCookies(snapshot);
        bool hasLightProbes = snapshot.Environment?.LightProbesAsset.IsValid == true;
        bool hasLppv = snapshot.Environment?.LightProbeProxyVolumes is { Count: > 0 };
        bool hasApv = snapshot.Environment?.AdaptiveProbeVolumeAsset.IsValid == true;
        bool hasPlanarProbes = snapshot.Environment?.PlanarReflectionProbes is { Count: > 0 };
        bool hasLocalVolumetricFogs = snapshot.Environment?.LocalVolumetricFogs is { Count: > 0 };
        bool hasAdvancedPostFx = snapshot.Environment?.HdrpVolumes != null || snapshot.Environment?.CameraVolumes != null;

        if (!hasEnv && !hasLightmaps && !hasProbes && !hasAnyCookies && !hasUrpDecals && !hasLightProbes && !hasLppv && !hasApv && !hasPlanarProbes && !hasLocalVolumetricFogs && !hasAdvancedPostFx)
        {
            var clearTask = Task.Run(async () =>
            {
                try
                {
                    await worker.EnqueueUploadAsync(static r =>
                    {
                        r.SetAdvancedPostFxStack(null);
                        r.SetPlanarReflectionProbes(Array.Empty<Scene3DPlanarReflectionProbe>());
                        r.SetLocalVolumetricFogs(Array.Empty<Scene3DLocalVolumetricFogInfo>());
                        r.ClearPostFxTextures();
                    }, prepToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logWarningOnce("env:advanced-reset", ex.Message,
                        $"Advanced post-fx / planar reflection reset skipped: {FormatEnvironmentException(ex)}");
                }
                _host.PostToUi(() =>
                {
                    if (generation != _state.Generation || _host.IsClosingOrClosed) return;
                    _state.EnvironmentLoadCompleted = true;
                    _tryReleaseIdleHeaders(generation);
                }, Scene3DUiDispatchPriority.Normal);
            }, prepToken);
            TrackTask(clearTask);
            return;
        }

        List<Scene3DLightmapEntry>? initialLightmapQueue = null;
        HashSet<int>? attemptedLightmapIndices = null;
        if (hasLightmaps)
        {
            SceneLightmapPlanner.BuildLightmapQueues(
                snapshot,
                _host.ShowInactiveObjects,
                out initialLightmapQueue,
                out var deferredInactiveLightmaps,
                out attemptedLightmapIndices);
            _state.DeferredInactiveLightmaps = deferredInactiveLightmaps;
        }

        var task = Task.Run(async () =>
        {
            await ExecuteEnvironmentLoadPipelineAsync(
                worker,
                session,
                request,
                initialLightmapQueue,
                attemptedLightmapIndices,
                hasAnyCookies,
                capturedVariants,
                generation,
                prepToken).ConfigureAwait(false);
        }, prepToken);
        TrackTask(task);
    }

    internal static bool ResolveEffectiveLinearColorSpace(Scene3DEnvironmentInfo? env)
    {
        if (env == null)
        {
            return false;
        }

        var descriptor = env.PipelineDescriptor;
        if (descriptor?.Family == RenderPipelineFamily.Hdrp
            || string.Equals(env.ActiveRenderPipeline, PlayerRenderPipelineSettings.HighDefinition, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(descriptor?.ColorSpace, "Linear", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(descriptor?.ColorSpace, "Gamma", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Match RenderPipelineIdentificationStage when PlayerSettings color space is unknown:
        // SRP pipelines (URP/LWRP/HDRP/CustomSRP) default to Linear, Built-in defaults to Gamma.
        if (descriptor != null && descriptor.Family != RenderPipelineFamily.Unknown)
        {
            return descriptor.Family != RenderPipelineFamily.BuiltIn;
        }

        return string.Equals(env.ActiveRenderPipeline, PlayerRenderPipelineSettings.Universal, StringComparison.OrdinalIgnoreCase)
            || string.Equals(env.ActiveRenderPipeline, PlayerRenderPipelineSettings.Lightweight, StringComparison.OrdinalIgnoreCase)
            || string.Equals(env.ActiveRenderPipeline, PlayerRenderPipelineSettings.HighDefinition, StringComparison.OrdinalIgnoreCase)
            || env.UrpSettings != null
            || env.HdrpSettings != null;
    }

    public void StartDeferredLightmapsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        List<Scene3DLightmapEntry> deferredLightmaps,
        int generation,
        CancellationToken prepToken)
    {
        if (deferredLightmaps.Count == 0 || _state.DeferredLightmapLoading)
        {
            return;
        }

        _state.DeferredLightmapLoading = true;
        var entries = deferredLightmaps.ToArray();
        deferredLightmaps.Clear();
        bool effectiveLinearColorSpace = ResolveEffectiveLinearColorSpace(_state.Snapshot?.Environment);

        var task = Task.Run(async () =>
        {
            string? fatalError = null;
            var attempted = new HashSet<int>(entries.Length);
            try
            {
                var cache = ResolveShaderSceneCache().CreateScopedView(worker.TryGetUploadedTextureStub);
                await LoadLightmapEntriesAsync(
                    worker,
                    session,
                    cache,
                    entries,
                    effectiveLinearColorSpace,
                    generation,
                    reclaimLohPerLightmap: false,
                    attempted,
                    prepToken,
                    err => fatalError = err).ConfigureAwait(false);

                try { session.TrimToCapacity(); } catch { }
            }
            catch (OperationCanceledException)
            {
                _host.PostToUi(() =>
                {
                    if (generation == _state.Generation && !_host.IsClosingOrClosed)
                    {
                        _state.DeferredLightmapLoading = false;
                    }
                }, Scene3DUiDispatchPriority.Normal);
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                fatalError ??= ex.Message;
            }
            catch (Exception ex)
            {
                _logWarningOnce("env:lm:deferred", ex.Message,
                    $"Deferred scene lightmaps stage skipped: {FormatEnvironmentException(ex)}");
            }

            FinalizeDeferredLightmapsOnUi(generation, fatalError, attempted);
        }, prepToken);
        TrackTask(task);
    }

    private async Task ExecuteEnvironmentLoadPipelineAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        List<Scene3DLightmapEntry>? initialLightmapQueue,
        HashSet<int>? attemptedLightmapIndices,
        bool hasAnyCookies,
        SceneMaterialVariants variants,
        int generation,
        CancellationToken prepToken)
    {
        var snapshot = request.Snapshot;
        bool hasSkybox = false;
        var probeBoundsList = new List<Scene3DReflectionProbeBounds>();
        bool anyEnvUploaded = false;
        string? fatalError = null;

        try
        {
            var cache = ResolveShaderSceneCache().CreateScopedView(worker.TryGetUploadedTextureStub);
            var env = snapshot.Environment;
            bool effectiveLinearColorSpace = ResolveEffectiveLinearColorSpace(env);

            if (await LoadSkyboxMaterialAsync(worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false))
            {
                hasSkybox = true;
                anyEnvUploaded = true;
            }

            var (hdrpHasSky, hdrpUploaded) = await LoadHdrpVolumeSkyCubemapsAsync(
                worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false);
            hasSkybox |= hdrpHasSky;
            anyEnvUploaded |= hdrpUploaded;

            anyEnvUploaded |= await LoadEnvironmentReflectionCubemapAsync(
                worker, session, env, cache, effectiveLinearColorSpace, prepToken, err => fatalError = err).ConfigureAwait(false);

            if (initialLightmapQueue is { Count: > 0 })
            {
                await LoadLightmapEntriesAsync(
                    worker,
                    session,
                    cache,
                    initialLightmapQueue,
                    effectiveLinearColorSpace,
                    generation,
                    reclaimLohPerLightmap: true,
                    attempted: null,
                    prepToken,
                    err => fatalError = err).ConfigureAwait(false);
            }

            if (hasAnyCookies || env?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition)
            {
                anyEnvUploaded |= await LoadLightCookiesAsync(
                    worker, session, snapshot, cache, prepToken, err => fatalError = err).ConfigureAwait(false);
            }

            anyEnvUploaded |= await LoadPostFxTexturesAsync(
                worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false);

            anyEnvUploaded |= await LoadAdvancedPostFxAndPlanarProbesAsync(
                worker, env, prepToken, err => fatalError = err).ConfigureAwait(false);

            anyEnvUploaded |= await LoadLightProbesAndLppvAsync(
                worker, session, env, prepToken, err => fatalError = err).ConfigureAwait(false);

            anyEnvUploaded |= await LoadAdaptiveProbeVolumeAsync(
                worker, session, env, prepToken, err => fatalError = err).ConfigureAwait(false);

            anyEnvUploaded |= await LoadReflectionProbesAsync(
                worker, session, snapshot.ReflectionProbes, cache, effectiveLinearColorSpace, probeBoundsList, prepToken, err => fatalError = err).ConfigureAwait(false);

            if (env?.HdrpDecalProjectors is { Count: > 0 } hdrpDecals)
            {
                anyEnvUploaded |= await LoadDecalProjectorsAsync(
                    worker,
                    session,
                    env,
                    hdrpDecals,
                    cache,
                    variants,
                    generation,
                    isUrp: false,
                    prepToken,
                    err => fatalError = err).ConfigureAwait(false);
            }

            if (env?.UrpDecalProjectors is { Count: > 0 } urpDecals)
            {
                anyEnvUploaded |= await LoadDecalProjectorsAsync(
                    worker,
                    session,
                    env,
                    urpDecals,
                    cache,
                    variants,
                    generation,
                    isUrp: true,
                    prepToken,
                    err => fatalError = err).ConfigureAwait(false);
            }

            try
            {
                session.TrimToCapacity();
            }
            catch (Exception ex)
            {
                _logWarningOnce("env:trim", ex.Message,
                    $"Scene environment cache trim skipped: {FormatEnvironmentException(ex)}");
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            fatalError ??= ex.Message;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:load", ex.Message,
                $"Scene environment setup skipped: {FormatEnvironmentException(ex)}");
        }

        FinalizeEnvironmentLoadOnUi(
            generation,
            fatalError,
            hasSkybox,
            probeBoundsList.ToArray(),
            anyEnvUploaded,
            attemptedLightmapIndices);
    }

    private async Task<bool> LoadSkyboxMaterialAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        ShaderPreviewSceneCache cache,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (env?.SkyboxMaterial.IsValid != true)
        {
            return false;
        }

        prepToken.ThrowIfCancellationRequested();
        try
        {
            var skyboxScene = session.TryPrepareSkyboxMaterial(env, prepToken, cache);
            if (skyboxScene != null)
            {
                await worker.EnqueueUploadAsync(r => r.SetSkyboxMaterial(skyboxScene), prepToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:skybox", ex.Message,
                $"Scene skybox could not be prepared: {FormatEnvironmentException(ex)}");
        }

        return false;
    }

    internal static IEnumerable<Scene3DAssetRef> EnumerateSkyCubemaps(Scene3DHdrpVolumeStack stack)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stack.DefaultProfile?.HdriSky?.Cubemap is { IsValid: true } profile)
        {
            seen.Add(profile.EffectiveUniqueId);
            yield return profile;
        }
        if (stack.Volumes == null) yield break;
        foreach (var volume in stack.Volumes)
        {
            if (volume?.HdriSky?.Cubemap is { IsValid: true } cube && seen.Add(cube.EffectiveUniqueId))
                yield return cube;
        }
    }

    private async Task<(bool HasSky, bool Uploaded)> LoadHdrpVolumeSkyCubemapsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        ShaderPreviewSceneCache cache,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (env?.HdrpVolumes is not { } hdrpVolumes)
        {
            return (false, false);
        }

        prepToken.ThrowIfCancellationRequested();
        try
        {
            var hdrpSkyCubemaps = new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase);

            foreach (var cubeRef in EnumerateSkyCubemaps(hdrpVolumes))
            {
                string key = cubeRef.EffectiveUniqueId;
                prepToken.ThrowIfCancellationRequested();
                try
                {
                    var cubeTex = session.TryPrepareTexture(cubeRef, linearColorSpace: true, cache, prepToken, out _);
                    if (cubeTex is not { Dimension: ShaderPreviewTextureDimension.Cube })
                        throw new InvalidDataException($"Cannot load HDRI sky cubemap '{key}'.");
                    hdrpSkyCubemaps[key] = cubeTex;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"env:hdrpsky:{key}", ex.Message,
                        $"HDRP sky cubemap skipped: {FormatEnvironmentException(ex)}");
                }
            }

            await worker.EnqueueUploadAsync(r => r.SetHdrpSkyCubemaps(hdrpSkyCubemaps), prepToken).ConfigureAwait(false);
            bool hasVolumeSky = HasHdrpVolumeSky(env);
            return (hasVolumeSky, hdrpSkyCubemaps.Count > 0 || hasVolumeSky);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:hdrpsky:stage", ex.Message,
                $"HDRP volume sky stage skipped: {FormatEnvironmentException(ex)}");
            return (false, false);
        }
    }

    private static bool HasSceneLightCookies(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot.SceneLights is not { Count: > 0 } lights)
        {
            return false;
        }

        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (light != null && (light.CookieRef.IsValid || light.Hdrp?.CookieTextureRef is { IsValid: true }))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> LoadLightCookiesAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        ShaderPreviewSceneCache cache,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        prepToken.ThrowIfCancellationRequested();
        try
        {
            var hdrpLightCookies = new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase);
            var loadedByUniqueId = new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase);
            var genericLightCookies = new List<(Scene3DAssetRef CookieRef, ShaderPreviewTexture Texture)>();
            var seenGenericKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            ShaderPreviewTexture? TryLoadCookieTexture(Scene3DAssetRef cookieRef, string logTag)
            {
                string key = cookieRef.EffectiveUniqueId;
                if (string.IsNullOrWhiteSpace(key))
                {
                    return null;
                }
                if (loadedByUniqueId.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                prepToken.ThrowIfCancellationRequested();
                try
                {
                    var cookieTex = session.TryPrepareTexture(cookieRef, linearColorSpace: true, cache, prepToken, out _);
                    if (cookieTex is { Dimension: ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube })
                    {
                        loadedByUniqueId[key] = cookieTex;
                        return cookieTex;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"{logTag}:{key}", ex.Message,
                        $"Light cookie skipped: {FormatEnvironmentException(ex)}");
                }

                return null;
            }

            if (snapshot.SceneLights is { Count: > 0 } lights)
            {
                for (int i = 0; i < lights.Count; i++)
                {
                    var light = lights[i];
                    if (light == null)
                    {
                        continue;
                    }

                    if (light.Hdrp?.CookieTextureRef is { IsValid: true } hdrpCookieRef)
                    {
                        string key = hdrpCookieRef.EffectiveUniqueId;
                        if (!string.IsNullOrWhiteSpace(key) && !hdrpLightCookies.ContainsKey(key))
                        {
                            var tex = TryLoadCookieTexture(hdrpCookieRef, "env:hdrpcookie");
                            if (tex != null)
                            {
                                hdrpLightCookies[key] = tex;
                            }
                        }
                    }

                    if (light.CookieRef.IsValid)
                    {
                        string key = light.CookieRef.EffectiveUniqueId;
                        if (!string.IsNullOrWhiteSpace(key) && seenGenericKeys.Add(key))
                        {
                            var tex = TryLoadCookieTexture(light.CookieRef, "env:cookie");
                            if (tex != null)
                            {
                                genericLightCookies.Add((light.CookieRef, tex));
                            }
                        }
                    }
                }
            }

            bool isHdrp = snapshot.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            if (isHdrp || hdrpLightCookies.Count > 0)
            {
                await worker.EnqueueUploadAsync(r => r.SetHdrpLightCookies(hdrpLightCookies), prepToken).ConfigureAwait(false);
            }

            if (genericLightCookies.Count > 0)
            {
                await worker.EnqueueUploadAsync(r =>
                {
                    for (int i = 0; i < genericLightCookies.Count; i++)
                    {
                        var (cookieRef, tex) = genericLightCookies[i];
                        r.SetLightCookie(cookieRef, tex);
                    }
                }, prepToken).ConfigureAwait(false);
            }

            return hdrpLightCookies.Count > 0 || genericLightCookies.Count > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:hdrpcookie:stage", ex.Message,
                $"Light cookies stage skipped: {FormatEnvironmentException(ex)}");
            return false;
        }
    }

    private async Task<bool> LoadLightProbesAndLppvAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (env == null)
        {
            return false;
        }

        bool uploaded = false;
        if (env.LightProbesAsset.IsValid)
        {
            prepToken.ThrowIfCancellationRequested();
            try
            {
                var probes = session.TryLoadLightProbes(env.LightProbesAsset, prepToken)
                    ?? throw new InvalidDataException($"Unable to read light probes '{env.LightProbesAsset.EffectiveUniqueId}'.");
                if (!probes.IsTruncated
                    && probes.m_Positions.Length == 0
                    && probes.m_BakedCoefficients.Length == 0)
                {
                    Logger.Debug($"Skipping empty light probes asset '{env.LightProbesAsset.EffectiveUniqueId}'.");
                }
                else
                {
                    var field = LightProbeField.FromLightProbes(probes);
                    if (field.ProbeCount == 0)
                    {
                        throw new InvalidDataException($"Light probes '{env.LightProbesAsset.EffectiveUniqueId}' contain no coefficients.");
                    }
                    await worker.EnqueueUploadAsync(r => r.SetLightProbeField(field), prepToken).ConfigureAwait(false);
                    uploaded = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                setFatalError(ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                _logWarningOnce("env:lightprobes", ex.Message,
                    $"Scene light probes skipped: {FormatEnvironmentException(ex)}");
            }
        }

        if (env.LightProbeProxyVolumes is { Count: > 0 } lppvs)
        {
            prepToken.ThrowIfCancellationRequested();
            try
            {
                await worker.EnqueueUploadAsync(r => r.SetLightProbeProxyVolumes(lppvs), prepToken).ConfigureAwait(false);
                uploaded = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                setFatalError(ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                _logWarningOnce("env:lppv", ex.Message,
                    $"Light probe proxy volumes skipped: {FormatEnvironmentException(ex)}");
            }
        }

        return uploaded;
    }

    private async Task<bool> LoadAdaptiveProbeVolumeAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (env?.AdaptiveProbeVolumeAsset is not { IsValid: true } apvRef)
        {
            return false;
        }

        prepToken.ThrowIfCancellationRequested();
        try
        {
            var apvData = session.TryLoadAdaptiveProbeVolume(apvRef, prepToken)
                ?? throw new InvalidDataException($"Unable to read adaptive probe volume '{apvRef.EffectiveUniqueId}'.");
            await worker.EnqueueUploadAsync(r => r.SetAdaptiveProbeVolume(apvData), prepToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:apv", ex.Message,
                $"Adaptive probe volume skipped: {FormatEnvironmentException(ex)}");
        }

        return false;
    }

    private async Task<bool> LoadAdvancedPostFxAndPlanarProbesAsync(
        Scene3DShaderViewWorker worker,
        Scene3DEnvironmentInfo? env,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        prepToken.ThrowIfCancellationRequested();
        try
        {
            var advancedStack = AdvancedPostFxEvaluator.BuildStackFromEnvironment(env);
            var planarProbes = env != null
                ? AdvancedPostFxEvaluator.ConvertPlanarProbes(env.PlanarReflectionProbes)
                : Array.Empty<Scene3DPlanarReflectionProbe>();
            var localVolumetricFogs = env?.LocalVolumetricFogs ?? Array.Empty<Scene3DLocalVolumetricFogInfo>();
            await worker.EnqueueUploadAsync(r =>
            {
                r.SetAdvancedPostFxStack(advancedStack);
                r.SetPlanarReflectionProbes(planarProbes);
                r.SetLocalVolumetricFogs(localVolumetricFogs);
            }, prepToken).ConfigureAwait(false);
            return advancedStack != null || planarProbes.Length > 0 || localVolumetricFogs.Count > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:advanced-postfx", ex.Message,
                $"Advanced post-fx / planar reflection setup skipped: {FormatEnvironmentException(ex)}");
            return false;
        }
    }

    internal static List<(Scene3DAssetRef Ref, bool LinearColorSpace, string Label)> CollectPostFxTextures(
        Scene3DEnvironmentInfo? env)
    {
        var requested = new List<(Scene3DAssetRef Ref, bool LinearColorSpace, string Label)>();
        var seen = new HashSet<(string Key, bool LinearColorSpace)>();

        void AddRef(Scene3DAssetRef? maybeRef, bool linearColorSpace, string label)
        {
            if (maybeRef is not { IsValid: true } assetRef)
            {
                return;
            }
            string key = assetRef.EffectiveUniqueId;
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }
            if (seen.Add((key.ToLowerInvariant(), linearColorSpace)))
            {
                requested.Add((assetRef, linearColorSpace, label));
            }
        }

        void CollectFromHdrpVolume(Scene3DHdrpVolume? volume)
        {
            if (volume == null)
            {
                return;
            }
            AddRef(volume.Bloom?.DirtTexture, linearColorSpace: true, "bloom dirt");
            AddRef(volume.Exposure?.WeightTextureMask, linearColorSpace: false, "exposure weight mask");
            AddRef(volume.ColorLookup?.Texture, linearColorSpace: false, "color lookup LUT");
            AddRef(volume.Tonemapping?.CustomParams?.LutTexture, linearColorSpace: false, "tonemapping external LUT");
            AddRef(volume.Vignette?.MaskTexture, linearColorSpace: false, "vignette mask");
            AddRef(volume.ChromaticAberration?.SpectralLut, linearColorSpace: true, "chromatic aberration spectral LUT");
            AddRef(volume.FilmGrain?.CustomTexture, linearColorSpace: false, "film grain custom texture");
        }

        void CollectFromColorVolume(Scene3DColorVolume? volume)
        {
            if (volume == null)
            {
                return;
            }
            AddRef(volume.Bloom?.DirtTexture, linearColorSpace: true, "bloom dirt");
            AddRef(volume.Exposure?.WeightTextureMask, linearColorSpace: false, "exposure weight mask");
            AddRef(volume.ColorLookup?.Texture, linearColorSpace: false, "color lookup LUT");
            AddRef(volume.TonemappingCustom?.LutTexture, linearColorSpace: false, "tonemapping external LUT");
            AddRef(volume.Vignette?.MaskTexture, linearColorSpace: false, "vignette mask");
            AddRef(volume.ChromaticAberration?.SpectralLut, linearColorSpace: true, "chromatic aberration spectral LUT");
            AddRef(volume.FilmGrain?.CustomTexture, linearColorSpace: false, "film grain custom texture");
        }

        if (env?.HdrpVolumes is { } hdrpStack)
        {
            CollectFromHdrpVolume(hdrpStack.DefaultProfile);
            if (hdrpStack.Volumes != null)
            {
                for (int i = 0; i < hdrpStack.Volumes.Count; i++)
                {
                    CollectFromHdrpVolume(hdrpStack.Volumes[i]);
                }
            }
        }

        if (env?.CameraVolumes is { } camStack)
        {
            CollectFromColorVolume(camStack.DefaultProfile);
            if (camStack.Volumes != null)
            {
                for (int i = 0; i < camStack.Volumes.Count; i++)
                {
                    CollectFromColorVolume(camStack.Volumes[i]);
                }
            }
        }

        if (env?.LocalVolumetricFogs is { } fogs)
        {
            for (int i = 0; i < fogs.Count; i++)
                AddRef(fogs[i].TextureMask, linearColorSpace: false, "volumetric fog density");
        }
        return requested;
    }

    private async Task<bool> LoadPostFxTexturesAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        ShaderPreviewSceneCache cache,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        prepToken.ThrowIfCancellationRequested();
        try
        {
            var requested = CollectPostFxTextures(env);
            var uploads = new List<(Scene3DAssetRef Ref, ShaderPreviewTexture Texture, bool LinearColorSpace)>(requested.Count);
            for (int i = 0; i < requested.Count; i++)
            {
                prepToken.ThrowIfCancellationRequested();
                var (assetRef, linearColorSpace, label) = requested[i];
                try
                {
                    var tex = session.TryPrepareTexture(assetRef, linearColorSpace: linearColorSpace, cache, prepToken, out _);
                    if (tex == null)
                        throw new InvalidDataException($"The {label} texture could not be decoded.");
                    uploads.Add((assetRef, tex, linearColorSpace));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"env:postfxtex:{assetRef.EffectiveUniqueId}", ex.Message,
                        $"Post-FX {label} texture skipped: {FormatEnvironmentException(ex)}");
                }
            }

            await worker.EnqueueUploadAsync(r =>
            {
                r.ClearPostFxTextures();
                for (int i = 0; i < uploads.Count; i++)
                {
                    r.SetPostFxTexture(uploads[i].Ref, uploads[i].Texture, uploads[i].LinearColorSpace);
                }
            }, prepToken).ConfigureAwait(false);
            return uploads.Count > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:postfxtex:stage", ex.Message,
                $"Post-FX texture stage skipped: {FormatEnvironmentException(ex)}");
            return false;
        }
    }

    private async Task<bool> LoadEnvironmentReflectionCubemapAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        ShaderPreviewSceneCache cache,
        bool linearColorSpace,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (env == null)
        {
            return false;
        }

        prepToken.ThrowIfCancellationRequested();
        try
        {
            Scene3DAssetRef reflRef = env.DefaultReflectionMode == 1 && env.CustomReflectionTexture.IsValid
                ? env.CustomReflectionTexture
                : (env.GeneratedSkyboxReflectionTexture.IsValid
                    ? env.GeneratedSkyboxReflectionTexture
                    : env.CustomReflectionTexture);
            if (!reflRef.IsValid)
            {
                return false;
            }

            var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: linearColorSpace, cache, prepToken, out var reflFormat);
            if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
            {
                await worker.EnqueueUploadAsync(
                    r => r.SetEnvironmentReflection(reflTex, reflFormat, isHdr: SceneReflectionProbes.IsHdrCubemap(reflFormat, reflTex)),
                    prepToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:reflection", ex.Message,
                $"Scene environment reflection cubemap skipped: {FormatEnvironmentException(ex)}");
        }

        return false;
    }

    private async Task LoadLightmapEntriesAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        ShaderPreviewSceneCache cache,
        IReadOnlyList<Scene3DLightmapEntry> entries,
        bool linearColorSpace,
        int generation,
        bool reclaimLohPerLightmap,
        HashSet<int>? attempted,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        prepToken.ThrowIfCancellationRequested();
        try
        {
            for (int i = 0; i < entries.Count; i++)
            {
                prepToken.ThrowIfCancellationRequested();
                var entry = entries[i];
                attempted?.Add(entry.Index);
                try
                {
                    var colorTex = session.TryPrepareTexture(entry.ColorLightmap, linearColorSpace: linearColorSpace, cache, prepToken, out var colorFormat, out int colorLightmapFormat);
                    if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing color lightmap texture.");

                    var dirTex = entry.DirLightmap.IsValid
                        ? session.TryPrepareTexture(entry.DirLightmap, linearColorSpace: false, cache, prepToken, out _)
                        : null;
                    if (entry.DirLightmap.IsValid && dirTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing directional lightmap texture.");

                    var maskTex = entry.ShadowMask.IsValid
                        ? session.TryPrepareTexture(entry.ShadowMask, linearColorSpace: false, cache, prepToken, out _)
                        : null;
                    if (entry.ShadowMask.IsValid && maskTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing shadow mask texture.");

                    var gpuEntry = new Scene3DLightmapGpuEntry(entry.Index, colorTex, colorFormat, dirTex, maskTex, colorLightmapFormat);
                    await worker.EnqueueUploadAsync(r =>
                    {
                        if (generation != _state.Generation || prepToken.IsCancellationRequested || _state.IsSuspendedForHiddenTab)
                        {
                            throw new OperationCanceledException(prepToken);
                        }
                        r.AddLightmap(gpuEntry);
                    }, prepToken).ConfigureAwait(false);
                    if (reclaimLohPerLightmap)
                    {
                        SceneRenderingCoordinator.TryReclaimStreamingWaveLohGarbage(ref _state.LastWaveLohTrimAllocatedBytes);
                    }

                    int loadedLmIdx = entry.Index;
                    _host.PostToUi(() =>
                    {
                        if (generation != _state.Generation || _host.IsClosingOrClosed) return;
                        _state.LoadedLightmapIndices.Add(loadedLmIdx);
                        _state.FailedLightmapIndices.Remove(loadedLmIdx);
                        _state.DrawStateDirty = true;
                        _state.AssetsChanged = true;
                        _tickRender();
                    }, Scene3DUiDispatchPriority.Normal);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"env:lm:{entry.Index}", ex.Message,
                        $"Scene lightmap {entry.Index} skipped: {FormatEnvironmentException(ex)}");
                    int failedLmIdx = entry.Index;
                    _host.PostToUi(() => MarkLightmapFailedOnUiThread(generation, failedLmIdx), Scene3DUiDispatchPriority.Normal);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:lm:stage", ex.Message,
                $"Scene lightmaps stage skipped: {FormatEnvironmentException(ex)}");
        }
    }

    private async Task<bool> LoadReflectionProbesAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        IReadOnlyList<Scene3DReflectionProbeInfo>? probes,
        ShaderPreviewSceneCache cache,
        bool linearColorSpace,
        List<Scene3DReflectionProbeBounds> probeBoundsList,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        if (probes is not { Count: > 0 })
        {
            return false;
        }

        prepToken.ThrowIfCancellationRequested();
        try
        {
            var gpuProbes = new List<Scene3DReflectionProbeGpuEntry>(probes.Count);
            for (int i = 0; i < probes.Count; i++)
            {
                prepToken.ThrowIfCancellationRequested();
                var probe = probes[i];
                if (probe == null || !probe.IsEnabled || !probe.EffectiveTexture.IsValid)
                {
                    continue;
                }

                try
                {
                    var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: linearColorSpace, cache, prepToken, out var cubeFormat);
                    if (cubeTex is not { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        continue;
                    }

                    var gpuEntry = SceneReflectionProbes.ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out var bounds);
                    gpuProbes.Add(gpuEntry);
                    probeBoundsList.Add(bounds);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"env:probe:{i}", ex.Message,
                        $"Reflection probe '{probe.Name}' skipped: {FormatEnvironmentException(ex)}");
                }
            }

            if (gpuProbes.Count > 0)
            {
                await worker.EnqueueUploadAsync(r => r.SetReflectionProbes(gpuProbes), prepToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce("env:probe:stage", ex.Message,
                $"Reflection probes stage skipped: {FormatEnvironmentException(ex)}");
        }

        return false;
    }

    private async Task<bool> LoadDecalProjectorsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo env,
        IReadOnlyList<Scene3DHdrpDecalProjectorInfo> decalProjectors,
        ShaderPreviewSceneCache cache,
        SceneMaterialVariants variants,
        int generation,
        bool isUrp,
        CancellationToken prepToken,
        Action<string> setFatalError)
    {
        prepToken.ThrowIfCancellationRequested();
        string tagPrefix = isUrp ? "env:urpdecal" : "env:decal";
        string stageKey = isUrp ? "env:urpdecal:stage" : "env:hdrpdecal:stage";
        string label = isUrp ? "URP" : "HDRP";

        try
        {
            var uniqueMaterials = new Dictionary<(string File, long PathId), Scene3DHdrpDecalProjectorInfo>();
            for (int i = 0; i < decalProjectors.Count; i++)
            {
                var proj = decalProjectors[i];
                if (proj == null || proj.MaterialPathId == 0)
                {
                    continue;
                }
                string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                    ? proj.SourceFileName
                    : proj.MaterialSourceFileName;
                uniqueMaterials.TryAdd((matFile.ToLowerInvariant(), proj.MaterialPathId), proj);
            }

            var uploadedMatKeys = new Dictionary<(string File, long PathId), int>(uniqueMaterials.Count);
            foreach (var (matId, sampleProj) in uniqueMaterials)
            {
                prepToken.ThrowIfCancellationRequested();
                try
                {
                    var decalScene = isUrp
                        ? session.TryPrepareUrpDecalProjectorMaterial(env, sampleProj, prepToken, cache)
                        : session.TryPrepareHdrpDecalProjectorMaterial(env, sampleProj, prepToken, cache);
                    if (decalScene == null || !ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out _))
                    {
                        continue;
                    }

                    int matKey = variants.ReserveKey();
                    await worker.EnqueueUploadAsync(r =>
                    {
                        if (generation != _state.Generation || prepToken.IsCancellationRequested || _state.IsSuspendedForHiddenTab)
                        {
                            throw new OperationCanceledException(prepToken);
                        }
                        r.AddMaterial(matKey, decalScene);
                    }, prepToken).ConfigureAwait(false);
                    uploadedMatKeys[matId] = matKey;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                {
                    setFatalError(ex.Message);
                    throw;
                }
                catch (Exception ex)
                {
                    _logWarningOnce($"{tagPrefix}:{matId.File}:{matId.PathId}", ex.Message,
                        $"{label} DecalProjector material '{sampleProj.MaterialName}' skipped: {FormatEnvironmentException(ex)}");
                }
            }

            if (uploadedMatKeys.Count == 0)
            {
                return false;
            }

            var projectorDraws = new List<Scene3DHdrpDecalProjectorDraw>(decalProjectors.Count);
            for (int i = 0; i < decalProjectors.Count; i++)
            {
                var proj = decalProjectors[i];
                if (proj == null || proj.MaterialPathId == 0)
                {
                    continue;
                }
                string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                    ? proj.SourceFileName
                    : proj.MaterialSourceFileName;
                if (uploadedMatKeys.TryGetValue((matFile.ToLowerInvariant(), proj.MaterialPathId), out int matKey))
                {
                    projectorDraws.Add(new Scene3DHdrpDecalProjectorDraw(matKey, proj));
                }
            }

            if (projectorDraws.Count > 0)
            {
                await worker.EnqueueUploadAsync(
                    r =>
                    {
                        if (generation != _state.Generation || prepToken.IsCancellationRequested || _state.IsSuspendedForHiddenTab)
                        {
                            throw new OperationCanceledException(prepToken);
                        }
                        if (isUrp)
                        {
                            r.SetUrpDecalProjectors(projectorDraws);
                        }
                        else
                        {
                            r.SetHdrpDecalProjectors(projectorDraws);
                        }
                    },
                    prepToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
        {
            setFatalError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            _logWarningOnce(stageKey, ex.Message,
                $"{label} DecalProjector stage skipped: {FormatEnvironmentException(ex)}");
        }

        return false;
    }

    private void FinalizeEnvironmentLoadOnUi(
        int generation,
        string? capturedFatal,
        bool hasSkybox,
        Scene3DReflectionProbeBounds[] capturedProbes,
        bool anyEnvUploaded,
        HashSet<int>? attemptedLightmapIndices)
    {
        _host.PostToUi(() =>
        {
            if (generation != _state.Generation || _host.IsClosingOrClosed)
            {
                return;
            }

            if (capturedFatal != null)
            {
                _handleFatalDeviceFailure(generation, capturedFatal);
                return;
            }

            _state.HasSkybox = hasSkybox;
            _state.ReflectionProbeBounds = capturedProbes;
            _state.EnvironmentLoadCompleted = true;

            bool anyLightmapFailed = PruneUnresolvedAttemptedLightmaps(attemptedLightmapIndices);
            if (anyEnvUploaded || anyLightmapFailed)
            {
                _state.DrawStateDirty = true;
                _state.AssetsChanged = true;
                _updateStatus(_state.LastRenderedCount, true);
                _tickRender();
            }

            _tryReleaseIdleHeaders(generation);
        }, Scene3DUiDispatchPriority.Normal);
    }

    private void FinalizeDeferredLightmapsOnUi(int generation, string? capturedFatal, HashSet<int> attempted)
    {
        _host.PostToUi(() =>
        {
            if (generation != _state.Generation || _host.IsClosingOrClosed)
            {
                return;
            }

            _state.DeferredLightmapLoading = false;
            if (capturedFatal != null)
            {
                _handleFatalDeviceFailure(generation, capturedFatal);
                return;
            }

            if (PruneUnresolvedAttemptedLightmaps(attempted))
            {
                _state.DrawStateDirty = true;
                _state.AssetsChanged = true;
                _tickRender();
            }

            _tryReleaseIdleHeaders(generation);
        }, Scene3DUiDispatchPriority.Normal);
    }

    private bool PruneUnresolvedAttemptedLightmaps(HashSet<int>? attemptedLightmapIndices)
    {
        if (attemptedLightmapIndices is not { Count: > 0 } || _state.Lightmaps.Count == 0)
        {
            return false;
        }

        bool anyFailed = false;
        foreach (int lmIdx in attemptedLightmapIndices)
        {
            if (_state.Lightmaps.ContainsKey(lmIdx) && !_state.LoadedLightmapIndices.Contains(lmIdx))
            {
                _state.FailedLightmapIndices.Add(lmIdx);
                anyFailed = true;
            }
        }

        if (!anyFailed)
        {
            return false;
        }

        _state.Lightmaps = _state.Lightmaps
            .Where(kv => !_state.FailedLightmapIndices.Contains(kv.Key))
            .ToFrozenDictionary();
        _state.MaterialMeshIndex = null;
        _state.NextPrepItem = 0;
        _state.HasMoreToPrepare = true;
        return true;
    }

    private void MarkLightmapFailedOnUiThread(int generation, int lightmapIndex)
    {
        if (generation != _state.Generation || _host.IsClosingOrClosed)
        {
            return;
        }

        if (!_state.FailedLightmapIndices.Add(lightmapIndex))
        {
            return;
        }

        if (_state.Lightmaps.ContainsKey(lightmapIndex))
        {
            _state.Lightmaps = _state.Lightmaps
                .Where(kv => kv.Key != lightmapIndex)
                .ToFrozenDictionary();
            _state.MaterialMeshIndex = null;
            _state.NextPrepItem = 0;
            _state.HasMoreToPrepare = true;
        }

        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        _tickRender();
    }

    public static bool IsFatalShaderDeviceException(Exception ex)
    {
        if (SceneRenderFailure.FindDeviceError(ex) != null) return true;
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is Scene3DShaderDeviceInitializationException
                or PlatformNotSupportedException
                or DllNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatEnvironmentException(Exception ex)
    {
        string? topFrame = null;
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            using var reader = new StringReader(ex.StackTrace);
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    topFrame = trimmed;
                    break;
                }
            }
        }
        return topFrame != null
            ? $"{ex.GetType().Name}: {ex.Message} @ {topFrame}"
            : $"{ex.GetType().Name}: {ex.Message}";
    }

    public static bool HasHdrpVolumeSky(Scene3DEnvironmentInfo? environment)
    {
        var stack = environment?.HdrpVolumes;
        if (stack == null)
        {
            return false;
        }

        var defaultState = HdrpVolumeSettings.Evaluate(stack, Vector3.Zero, (Scene3DCameraInfo?)null);
        if (defaultState.SkyType != Scene3DHdrpSkyType.None)
        {
            return true;
        }

        if (stack.Volumes != null)
        {
            for (int i = 0; i < stack.Volumes.Count; i++)
            {
                if (stack.Volumes[i]?.VisualEnvironment?.SkyType is { } skyType && skyType != Scene3DHdrpSkyType.None)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool AreShadowsSupportedForEnvironment(Scene3DEnvironmentInfo? environment) => true;

    public static bool ShouldSkipHeightFogItem(
        Scene3DEnvironmentInfo? environment,
        Scene3DRenderItem item,
        bool enableFog,
        out Scene3DHeightFog? heightFog)
    {
        heightFog = environment?.HeightFog is { } fog && fog.Owns(item) ? fog : null;
        if (heightFog != null)
        {
            return !enableFog;
        }

        return IsUnpopulatedAtmosphericHeightFogItem(environment, item);
    }

    private static bool IsUnpopulatedAtmosphericHeightFogItem(Scene3DEnvironmentInfo? environment, Scene3DRenderItem item)
    {
        if (item == null || string.IsNullOrEmpty(item.ShaderName))
        {
            return false;
        }

        if (!item.ShaderName.Contains("Height Fog Global", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return environment?.ShaderVectors == null
            || !environment.ShaderVectors.ContainsKey("AHF_FogIntensity");
    }

    public static string FormatStatusText(
        int realReadyMaterialCount,
        int fallbackMaterialCount,
        bool loadingMore,
        bool shadowsEnabled,
        bool hasSkybox,
        bool skyboxEnabled,
        int realReadyUniqueMaterialCount = -1,
        int unavailableMaterialCount = 0)
    {
        var parts = new List<string>(5);
        string realLabel = realReadyMaterialCount == 1 ? "1 real shader" : $"{realReadyMaterialCount} real shaders";
        if (realReadyUniqueMaterialCount >= 0)
        {
            string matSuffix = realReadyUniqueMaterialCount == 1 ? "1 mat" : $"{realReadyUniqueMaterialCount} mats";
            realLabel = $"{realLabel} ({matSuffix})";
        }
        parts.Add(realLabel);
        if (fallbackMaterialCount > 0)
        {
            parts.Add($"{fallbackMaterialCount} fallback PBR");
        }
        if (shadowsEnabled)
        {
            parts.Add("Shadows");
        }
        if (hasSkybox && skyboxEnabled)
        {
            parts.Add("Skybox");
        }
        if (unavailableMaterialCount > 0)
        {
            parts.Add($"{unavailableMaterialCount} unavailable");
        }
        if (loadingMore)
        {
            parts.Add("loading...");
        }
        return string.Join(" · ", parts);
    }
}
