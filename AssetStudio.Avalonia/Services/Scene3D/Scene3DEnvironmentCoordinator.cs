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
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class Scene3DEnvironmentCoordinator
{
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

    public void StartEnvironmentLoadAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var snapshot = request.Snapshot;
        bool hasEnv = snapshot.Environment != null;
        bool hasLightmaps = snapshot.Lightmaps is { Count: > 0 };
        bool hasProbes = snapshot.ReflectionProbes is { Count: > 0 };
        bool hasUrpDecals = snapshot.Environment?.UrpDecalProjectors is { Count: > 0 };
        bool hasHdrpCookies = HasHdrpLightCookies(snapshot);

        if (!hasEnv && !hasLightmaps && !hasProbes && !hasHdrpCookies && !hasUrpDecals)
        {
            _state.EnvironmentLoadCompleted = true;
            _tryReleaseIdleHeaders(generation);
            return;
        }

        List<Scene3DLightmapEntry>? initialLightmapQueue = null;
        HashSet<int>? attemptedLightmapIndices = null;
        if (hasLightmaps)
        {
            BuildLightmapQueues(
                snapshot,
                _host.ShowInactiveObjects,
                out initialLightmapQueue,
                out var deferredInactiveLightmaps,
                out attemptedLightmapIndices);
            _state.DeferredInactiveLightmaps = deferredInactiveLightmaps;
        }

        _ = Task.Run(async () =>
        {
            await ExecuteEnvironmentLoadPipelineAsync(
                worker,
                session,
                request,
                initialLightmapQueue,
                attemptedLightmapIndices,
                hasHdrpCookies,
                generation,
                prepToken).ConfigureAwait(false);
        }, prepToken);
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

        _ = Task.Run(async () =>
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
    }

    private async Task ExecuteEnvironmentLoadPipelineAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        List<Scene3DLightmapEntry>? initialLightmapQueue,
        HashSet<int>? attemptedLightmapIndices,
        bool hasHdrpCookies,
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

            if (await LoadSkyboxMaterialAsync(worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false))
            {
                hasSkybox = true;
                anyEnvUploaded = true;
            }

            var (hdrpHasSky, hdrpUploaded) = await LoadHdrpVolumeSkyCubemapsAsync(
                worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false);
            hasSkybox |= hdrpHasSky;
            anyEnvUploaded |= hdrpUploaded;

            if (hasHdrpCookies || env?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition)
            {
                anyEnvUploaded |= await LoadHdrpLightCookiesAsync(
                    worker, session, snapshot, cache, prepToken, err => fatalError = err).ConfigureAwait(false);
            }

            anyEnvUploaded |= await LoadEnvironmentReflectionCubemapAsync(
                worker, session, env, cache, prepToken, err => fatalError = err).ConfigureAwait(false);

            if (initialLightmapQueue is { Count: > 0 })
            {
                var orderedLightmaps = OrderLightmapsByViewDepth(initialLightmapQueue, request.Items);
                await LoadLightmapEntriesAsync(
                    worker,
                    session,
                    cache,
                    orderedLightmaps,
                    generation,
                    reclaimLohPerLightmap: true,
                    attempted: null,
                    prepToken,
                    err => fatalError = err).ConfigureAwait(false);
            }

            anyEnvUploaded |= await LoadReflectionProbesAsync(
                worker, session, snapshot.ReflectionProbes, cache, probeBoundsList, prepToken, err => fatalError = err).ConfigureAwait(false);

            if (env?.HdrpDecalProjectors is { Count: > 0 } hdrpDecals)
            {
                anyEnvUploaded |= await LoadDecalProjectorsAsync(
                    worker,
                    session,
                    env,
                    hdrpDecals,
                    cache,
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

            void TryLoadCubemap(Scene3DAssetRef? maybeRef)
            {
                if (maybeRef is not { IsValid: true } cubeRef)
                {
                    return;
                }

                string key = cubeRef.EffectiveUniqueId;
                if (string.IsNullOrWhiteSpace(key) || hdrpSkyCubemaps.ContainsKey(key))
                {
                    return;
                }

                prepToken.ThrowIfCancellationRequested();
                try
                {
                    var cubeTex = session.TryPrepareTexture(cubeRef, linearColorSpace: true, cache, prepToken, out _);
                    if (cubeTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        hdrpSkyCubemaps[key] = cubeTex;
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
                    _logWarningOnce($"env:hdrpsky:{key}", ex.Message,
                        $"HDRP sky cubemap skipped: {FormatEnvironmentException(ex)}");
                }
            }

            TryLoadCubemap(hdrpVolumes.DefaultProfile?.HdriSky?.Cubemap);
            if (hdrpVolumes.Volumes != null)
            {
                for (int i = 0; i < hdrpVolumes.Volumes.Count; i++)
                {
                    TryLoadCubemap(hdrpVolumes.Volumes[i]?.HdriSky?.Cubemap);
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

    private async Task<bool> LoadHdrpLightCookiesAsync(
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
            if (snapshot.SceneLights is { Count: > 0 } lights)
            {
                for (int i = 0; i < lights.Count; i++)
                {
                    if (lights[i].Hdrp?.CookieTextureRef is not { IsValid: true } cookieRef)
                    {
                        continue;
                    }

                    string key = cookieRef.EffectiveUniqueId;
                    if (string.IsNullOrWhiteSpace(key) || hdrpLightCookies.ContainsKey(key))
                    {
                        continue;
                    }

                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var cookieTex = session.TryPrepareTexture(cookieRef, linearColorSpace: true, cache, prepToken, out _);
                        if (cookieTex is { Dimension: ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube })
                        {
                            hdrpLightCookies[key] = cookieTex;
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
                        _logWarningOnce($"env:hdrpcookie:{key}", ex.Message,
                            $"HDRP light cookie skipped: {FormatEnvironmentException(ex)}");
                    }
                }
            }

            await worker.EnqueueUploadAsync(r => r.SetHdrpLightCookies(hdrpLightCookies), prepToken).ConfigureAwait(false);
            return hdrpLightCookies.Count > 0;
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
                $"HDRP light cookies stage skipped: {FormatEnvironmentException(ex)}");
            return false;
        }
    }

    private async Task<bool> LoadEnvironmentReflectionCubemapAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo? env,
        ShaderPreviewSceneCache cache,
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

            var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: true, cache, prepToken, out var reflFormat);
            if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
            {
                await worker.EnqueueUploadAsync(
                    r => r.SetEnvironmentReflection(reflTex, reflFormat, intensity: 1f),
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
                    var colorTex = session.TryPrepareTexture(entry.ColorLightmap, linearColorSpace: true, cache, prepToken, out var colorFormat);
                    if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing color lightmap texture.");

                    var dirTex = entry.DirLightmap.IsValid
                        ? session.TryPrepareTexture(entry.DirLightmap, linearColorSpace: true, cache, prepToken, out _)
                        : null;
                    if (entry.DirLightmap.IsValid && dirTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing directional lightmap texture.");

                    var maskTex = entry.ShadowMask.IsValid
                        ? session.TryPrepareTexture(entry.ShadowMask, linearColorSpace: true, cache, prepToken, out _)
                        : null;
                    if (entry.ShadowMask.IsValid && maskTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                        throw new InvalidDataException("Missing shadow mask texture.");

                    var gpuEntry = new Scene3DLightmapGpuEntry(entry.Index, colorTex, colorFormat, dirTex, maskTex);
                    await worker.EnqueueUploadAsync(r => r.AddLightmap(gpuEntry), prepToken).ConfigureAwait(false);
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
                    var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: true, cache, prepToken, out var cubeFormat);
                    if (cubeTex is not { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        continue;
                    }

                    var gpuEntry = ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out var bounds);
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
                    if (decalScene == null || !D3D11ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out _))
                    {
                        continue;
                    }

                    int matKey = Interlocked.Increment(ref _state.NextMaterialKey);
                    await worker.EnqueueUploadAsync(r => r.AddMaterial(matKey, decalScene), prepToken).ConfigureAwait(false);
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

    private static bool HasHdrpLightCookies(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot.SceneLights is not { Count: > 0 } snapshotLights)
        {
            return false;
        }

        for (int i = 0; i < snapshotLights.Count; i++)
        {
            if (snapshotLights[i].Hdrp?.CookieTextureRef is { IsValid: true })
            {
                return true;
            }
        }
        return false;
    }

    private static void BuildLightmapQueues(
        Scene3DPreviewSnapshot snapshot,
        bool includeInactive,
        out List<Scene3DLightmapEntry> initialQueue,
        out List<Scene3DLightmapEntry>? deferredInactive,
        out HashSet<int> attemptedIndices)
    {
        var activeLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: false);
        var allLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        var initialLmRefs = includeInactive ? allLmRefs : activeLmRefs;

        initialQueue = new List<Scene3DLightmapEntry>();
        deferredInactive = null;
        attemptedIndices = new HashSet<int>();

        foreach (var entry in snapshot.Lightmaps)
        {
            if (entry == null || entry.Index < 0 || !entry.ColorLightmap.IsValid)
            {
                continue;
            }
            if (initialLmRefs.Contains(entry.Index))
            {
                initialQueue.Add(entry);
                attemptedIndices.Add(entry.Index);
            }
            else if (allLmRefs.Contains(entry.Index))
            {
                deferredInactive ??= new List<Scene3DLightmapEntry>();
                deferredInactive.Add(entry);
            }
        }
    }

    private static List<Scene3DLightmapEntry> OrderLightmapsByViewDepth(
        List<Scene3DLightmapEntry> queue,
        IReadOnlyList<Scene3DShaderViewItem> visibleItems)
    {
        var depths = new Dictionary<int, float>();
        for (int i = 0; i < visibleItems.Count; i++)
        {
            var visible = visibleItems[i];
            int index = visible.Item.LightmapIndex;
            if (index >= 0 && (!depths.TryGetValue(index, out float depth) || visible.ViewDepth < depth))
            {
                depths[index] = visible.ViewDepth;
            }
        }

        return queue.OrderBy(lm => depths.GetValueOrDefault(lm.Index, float.PositiveInfinity)).ToList();
    }

    public static bool IsFatalShaderDeviceException(Exception ex)
    {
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

    public static HashSet<int> CollectReferencedLightmapIndices(Scene3DPreviewSnapshot snapshot, bool includeInactive)
    {
        var referenced = new HashSet<int>();
        if (snapshot?.Items == null)
        {
            return referenced;
        }

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider || item.LightmapIndex < 0)
            {
                continue;
            }
            if (includeInactive || item.IsActive)
            {
                referenced.Add(item.LightmapIndex);
            }
        }
        return referenced;
    }

    public static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe,
        ShaderPreviewTexture cubemap,
        TextureFormat sourceFormat,
        out Scene3DReflectionProbeBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(cubemap);

        var worldPosUnity = new Vector3(-probe.WorldPositionRH.X, probe.WorldPositionRH.Y, probe.WorldPositionRH.Z);
        var boxOffsetUnity = new Vector3(-probe.BoxOffsetRH.X, probe.BoxOffsetRH.Y, probe.BoxOffsetRH.Z);
        var halfSize = Vector3.Abs(probe.BoxSize) * 0.5f;
        var boxCenterUnity = worldPosUnity + boxOffsetUnity;
        var boxMinUnity = boxCenterUnity - halfSize;
        var boxMaxUnity = boxCenterUnity + halfSize;

        var q = probe.WorldToProbeRotationUnity;
        if (q.LengthSquared() <= 1e-8f)
        {
            q = Quaternion.Identity;
        }
        bounds = new Scene3DReflectionProbeBounds(boxMinUnity, boxMaxUnity, worldPosUnity, probe.Importance, q, probe.BlendDistance);
        return new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: worldPosUnity,
            BoxMinUnity: boxMinUnity,
            BoxMaxUnity: boxMaxUnity,
            Intensity: probe.Intensity,
            BlendDistance: probe.BlendDistance,
            BoxProjection: probe.BoxProjection,
            Importance: probe.Importance,
            IsHdr: probe.IsHdr,
            Cubemap: cubemap,
            SourceFormat: sourceFormat)
        {
            WorldToProbeRotationUnity = new Vector4(q.X, q.Y, q.Z, q.W),
            LightLayerMask = probe.LightLayerMask,
            ProbeWeight = probe.ProbeWeight,
            IsSphereInfluence = probe.IsSphereInfluence,
            SphereRadius = probe.SphereRadius,
            IsHdrpProbe = probe.IsHdrpProbe,
            SourceProbeInfo = probe
        };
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

    public static int SelectReflectionProbeIndex(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return -1;
        }

        int bestIndex = -1;
        int bestImportance = int.MinValue;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldCenterUnity;
            if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
            {
                point = Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
            }

            if (point.X < probe.BoxMinUnity.X || point.X > probe.BoxMaxUnity.X
                || point.Y < probe.BoxMinUnity.Y || point.Y > probe.BoxMaxUnity.Y
                || point.Z < probe.BoxMinUnity.Z || point.Z > probe.BoxMaxUnity.Z)
            {
                continue;
            }

            float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenter);
            if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
            {
                bestImportance = probe.Importance;
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    public static Scene3DDualReflectionProbeSelection SelectDualReflectionProbes(
        Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        var best0 = ProbeRank.Empty;
        var best1 = ProbeRank.Empty;

        for (int i = 0; i < probes.Count; i++)
        {
            if (!TryEvaluateDualProbeCandidate(i, probes[i], worldCenterUnity, useProbeRotation, out var candidate))
            {
                continue;
            }

            if (candidate.IsBetterThan(best0))
            {
                best1 = best0;
                best0 = candidate;
            }
            else if (candidate.IsBetterThan(best1))
            {
                best1 = candidate;
            }
        }

        if (best0.Index < 0)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        if (best1.Index < 0)
        {
            return new Scene3DDualReflectionProbeSelection(best0.Index, -1, 1f);
        }

        float blendWeight = ComputeDualProbeBlendWeight(best0, best1);
        return new Scene3DDualReflectionProbeSelection(best0.Index, best1.Index, blendWeight);
    }

    private readonly record struct ProbeRank(int Index, int Importance, float Shell, float Volume, float DistSq)
    {
        public static readonly ProbeRank Empty = new(-1, int.MinValue, -1f, float.PositiveInfinity, float.PositiveInfinity);

        public bool IsBetterThan(in ProbeRank other)
        {
            if (Importance != other.Importance) return Importance > other.Importance;
            if (MathF.Abs(Shell - other.Shell) > 1e-4f) return Shell > other.Shell;
            if (MathF.Abs(Volume - other.Volume) > 1e-3f) return Volume < other.Volume;
            return DistSq < other.DistSq;
        }
    }

    private static bool TryEvaluateDualProbeCandidate(
        int index,
        Scene3DReflectionProbeBounds probe,
        Vector3 worldCenterUnity,
        bool useProbeRotation,
        out ProbeRank rank)
    {
        var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
        var point = worldCenterUnity;
        if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
        {
            point = Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
        }

        float blendDist = float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 1e-4f
            ? probe.BlendDistance
            : 0f;
        var pad = new Vector3(blendDist);
        var expMin = probe.BoxMinUnity - pad;
        var expMax = probe.BoxMaxUnity + pad;
        if (point.X < expMin.X || point.X > expMax.X
            || point.Y < expMin.Y || point.Y > expMax.Y
            || point.Z < expMin.Z || point.Z > expMax.Z)
        {
            rank = default;
            return false;
        }

        float shellWeight;
        if (blendDist <= 1e-4f)
        {
            shellWeight = 1f;
        }
        else
        {
            var dLow = point - expMin;
            var dHigh = expMax - point;
            float minEdge = MathF.Min(
                MathF.Min(dLow.X, dHigh.X),
                MathF.Min(MathF.Min(dLow.Y, dHigh.Y), MathF.Min(dLow.Z, dHigh.Z)));
            shellWeight = Math.Clamp(minEdge / blendDist, 0f, 1f);
        }

        var size = probe.BoxMaxUnity - probe.BoxMinUnity;
        float vol = MathF.Abs(size.X * size.Y * size.Z);
        float distSq = Vector3.DistanceSquared(worldCenterUnity, boxCenter);
        rank = new ProbeRank(index, probe.Importance, shellWeight, vol, distSq);
        return true;
    }

    private static float ComputeDualProbeBlendWeight(in ProbeRank best0, in ProbeRank best1)
    {
        if (best0.Importance > best1.Importance)
        {
            return Math.Clamp(best0.Shell, 0f, 1f);
        }

        float s0 = MathF.Max(best0.Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best0.DistSq)) + 0.05f);
        float s1 = MathF.Max(best1.Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best1.DistSq)) + 0.05f);
        return Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
    }

    public static Scene3DFallbackMaterialTextureSignature ComputeFallbackMaterialTextureSignature(
        Scene3DRenderItem item,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        int baseVer = item.TextureIndex >= 0 && textureMeta.TryGetValue(item.TextureIndex, out var bm) ? bm.Version : 0;
        int normVer = item.NormalTextureIndex >= 0 && textureMeta.TryGetValue(item.NormalTextureIndex, out var nm) ? nm.Version : 0;
        int maskVer = item.MaskTextureIndex >= 0 && textureMeta.TryGetValue(item.MaskTextureIndex, out var mm) ? mm.Version : 0;
        int emisVer = item.EmissionTextureIndex >= 0 && textureMeta.TryGetValue(item.EmissionTextureIndex, out var em) ? em.Version : 0;
        int hdrpVer = 0;
        if (item.HdrpLit is { } lit)
        {
            foreach (var map in lit.Maps)
            {
                if (textureMeta.TryGetValue(map.TextureIndex, out var meta))
                {
                    hdrpVer = HashCode.Combine(hdrpVer, map.Slot, meta.Version);
                }
            }
        }
        return new Scene3DFallbackMaterialTextureSignature(baseVer, normVer, maskVer, emisVer, hdrpVer);
    }

    public static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        var tint = liveOverride != null ? liveOverride.Tint : item.Tint;
        var baseColorLinear = new Vector4(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.X, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Y, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Z, 0f, 1f)),
            Math.Clamp(float.IsFinite(tint.W) ? tint.W : 1f, 0f, 1f));

        var rawEmission = liveOverride != null ? liveOverride.EmissionColor : item.EmissionColor;
        var emissionLinear = new Vector4(
            float.IsFinite(rawEmission.X) ? MathF.Max(0f, rawEmission.X) : 0f,
            float.IsFinite(rawEmission.Y) ? MathF.Max(0f, rawEmission.Y) : 0f,
            float.IsFinite(rawEmission.Z) ? MathF.Max(0f, rawEmission.Z) : 0f,
            1f);

        var uvSt = liveOverride != null ? liveOverride.UvScaleOffset : item.UvScaleOffset;
        if (!float.IsFinite(uvSt.X) || !float.IsFinite(uvSt.Y) || (uvSt.X == 0f && uvSt.Y == 0f))
        {
            uvSt = new Vector4(1f, 1f, 0f, 0f);
        }

        float metallic = Math.Clamp(liveOverride != null ? liveOverride.Metallic : item.Metallic, 0f, 1f);
        float roughness = liveOverride?.Roughness ?? item.Roughness;
        float smoothness = ShaderConversionClassifier.IsHdrpShader(item.ShaderName)
            ? Math.Clamp(1f - roughness, 0f, 1f)
            : Math.Clamp(1f - roughness, 0.04f, 0.98f);
        float normalScale = liveOverride != null ? liveOverride.NormalScale : item.NormalScale;
        if (!float.IsFinite(normalScale))
        {
            normalScale = 1f;
        }
        float alphaCutoff = Math.Clamp(liveOverride != null ? liveOverride.AlphaCutoff : item.AlphaCutoff, 0.01f, 0.99f);
        int alphaMode = liveOverride != null ? liveOverride.AlphaMode : item.AlphaMode;
        if (alphaMode == 0 && baseColorLinear.W < 0.98f)
        {
            alphaMode = 2;
        }

        var maskMode = ResolveFallbackMaskMode(item, liveOverride);
        bool isDoubleSided = liveOverride != null ? liveOverride.IsDoubleSided : item.IsDoubleSided;
        var shadingMode = liveOverride != null ? liveOverride.ShadingMode : item.ShadingMode;
        bool isUnlit = (liveOverride != null ? liveOverride.IsUnlit : item.IsUnlit) || shadingMode == Scene3DShadingMode.Unlit;
        bool isToon = !isUnlit && ((liveOverride != null ? liveOverride.IsToon : item.IsToon) || shadingMode == Scene3DShadingMode.ToonApproximation);
        bool isWater = !isUnlit && IsLikelyWaterSurface(item);

        var (baseMap, baseMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.BaseColorTextureMode, liveOverride?.BaseColorTexture,
            item.TextureIndex, srgb: true, textureMeta, sessionTextureOverrides);
        var (normalMap, normalMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.NormalTextureMode, liveOverride?.NormalTexture,
            item.NormalTextureIndex, srgb: false, textureMeta, sessionTextureOverrides);
        var (maskMap, maskMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.MaskTextureMode, liveOverride?.MaskTexture,
            item.MaskTextureIndex, srgb: false, textureMeta, sessionTextureOverrides);
        var (emissionMap, emissionMapIdx) = ResolveChannelForFallback(
            liveOverride, liveOverride?.EmissionTextureMode, liveOverride?.EmissionTexture,
            item.EmissionTextureIndex, srgb: true, textureMeta, sessionTextureOverrides);

        bool hasMaskTexture = maskMap != null || maskMapIdx >= 0;
        bool autoAlphaClip = ResolveFallbackAutoAlphaClip(item, liveOverride, alphaMode, isDoubleSided, textureMeta, sessionTextureOverrides);
        int renderQueue = alphaMode == 2 ? 3000 : ((alphaMode == 1 || autoAlphaClip) ? 2450 : 2000);

        return new FallbackPbrMaterialData(
            BaseColorLinear: baseColorLinear,
            EmissionColorLinear: emissionLinear,
            UvScaleOffset: uvSt,
            Metallic: metallic,
            Smoothness: smoothness,
            NormalScale: normalScale,
            OcclusionStrength: 1f,
            AlphaCutoff: alphaCutoff,
            AlphaMode: alphaMode,
            MaskMode: hasMaskTexture ? maskMode : FallbackMaskPackingMode.None,
            IsDoubleSided: isDoubleSided,
            IsUnlit: isUnlit,
            IsToon: isToon,
            IsWater: isWater,
            RenderQueue: renderQueue,
            BaseMap: baseMap,
            NormalMap: normalMap,
            MaskMap: maskMap,
            EmissionMap: emissionMap,
            UseVertexColor: item.IsVertexColorMaterial,
            AutoAlphaClip: autoAlphaClip,
            BaseMapTextureIndex: baseMapIdx,
            NormalMapTextureIndex: normalMapIdx,
            MaskMapTextureIndex: maskMapIdx,
            EmissionMapTextureIndex: emissionMapIdx)
        {
            IsUnityStandard = item.ShaderName == "Standard",
            HdrpLit = item.HdrpLit,
            HdrpMaps = item.HdrpLit is { Maps.Length: > 0 } lit
                ? Array.ConvertAll(lit.Maps, map =>
                {
                    var (texture, index) = ResolveSceneFallbackTexture(map.TextureIndex, map.Srgb, textureMeta, sessionTextureOverrides);
                    return new HdrpLitTexture(map.Slot, map.Srgb, texture, index);
                })
                : []
        };
    }

    private static FallbackMaskPackingMode ResolveFallbackMaskMode(Scene3DRenderItem item, MaterialLivePreviewOverride? liveOverride)
    {
        int maskPackingKind = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0
                ? liveOverride.MaskPackingKind
                : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                    ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                    : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Clear ? 0 : item.MaskPackingKind)))
            : item.MaskPackingKind;
        return (FallbackMaskPackingMode)Math.Clamp(maskPackingKind, 0, (int)FallbackMaskPackingMode.OrmRoughnessMetallic);
    }

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSceneFallbackTexture(
        int texIndex,
        bool srgb,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        if (texIndex < 0)
        {
            return (null, -1);
        }

        if (sessionTextureOverrides != null
            && sessionTextureOverrides.TryGetValue(texIndex, out var sessionPayload)
            && sessionPayload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 })
        {
            return (CreateBottomUpShaderPreviewTexture(
                sessionPayload.RgbaBytes,
                sessionPayload.Width,
                sessionPayload.Height,
                srgb,
                $"scene-sess-tex:{RuntimeHelpers.GetHashCode(sessionPayload)}:{(srgb ? "srgb" : "lin")}"), -1);
        }

        if (textureMeta != null && textureMeta.TryGetValue(texIndex, out var meta)
            && (srgb ? meta.HasSrgbGpu : meta.HasLinearGpu))
        {
            return (null, texIndex);
        }

        return (null, -1);
    }

    private static (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveChannelForFallback(
        MaterialLivePreviewOverride? liveOverride,
        LiveTextureOverrideMode? mode,
        MaterialLiveTexturePayload? payload,
        int originalTexIndex,
        bool srgb,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        if (liveOverride == null || mode == null)
        {
            return ResolveSceneFallbackTexture(originalTexIndex, srgb, textureMeta, sessionTextureOverrides);
        }

        return mode.Value switch
        {
            LiveTextureOverrideMode.Clear => (null, -1),
            LiveTextureOverrideMode.Replace when payload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 } =>
                (CreateBottomUpShaderPreviewTexture(
                    payload.RgbaBytes,
                    payload.Width,
                    payload.Height,
                    srgb,
                    $"scene-live-tex:{RuntimeHelpers.GetHashCode(payload)}:{(srgb ? "srgb" : "lin")}"), -1),
            _ => ResolveSceneFallbackTexture(originalTexIndex, srgb, textureMeta, sessionTextureOverrides)
        };
    }

    private static bool ResolveFallbackAutoAlphaClip(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        int alphaMode,
        bool isDoubleSided,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        bool baseHasTransparentPixels = false;
        bool baseMetaPreserveAlpha = false;
        if (liveOverride != null && liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace)
        {
            baseHasTransparentPixels = liveOverride.BaseColorTexture is { HasAlpha: true };
        }
        else if (liveOverride == null || liveOverride.BaseColorTextureMode != LiveTextureOverrideMode.Clear)
        {
            if (item.TextureIndex >= 0
                && sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(item.TextureIndex, out var sessBase))
            {
                baseHasTransparentPixels = sessBase.HasAlpha;
            }
            else if (item.TextureIndex >= 0
                && textureMeta != null
                && textureMeta.TryGetValue(item.TextureIndex, out var baseMeta))
            {
                baseHasTransparentPixels = baseMeta.HasTransparentPixels;
                baseMetaPreserveAlpha = baseMeta.PreserveAlpha;
            }
        }

        return alphaMode == 1
            || (alphaMode == 0
                && baseHasTransparentPixels
                && (item.PreserveAlpha || baseMetaPreserveAlpha || isDoubleSided || IsLikelyFoliageOrCutoutSurface(item)));
    }

    public static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);

    private static bool IsLikelyFoliageOrCutoutSurface(Scene3DRenderItem item) =>
        Scene3DSceneBuilder.ContainsCutoutHint(item.ShaderName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.MaterialName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.Name);

    private static bool IsLikelyWaterSurface(Scene3DRenderItem item) =>
        item.Layer == 4
        || MaterialPbrApproximationResolver.IsWaterName(item.ShaderName)
        || MaterialPbrApproximationResolver.IsWaterName(item.MaterialName);

    public static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey)
    {
        byte[] bottomUp = FlipRgbaRowsVertically(topDownRgba, width, height);
        return CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, width, height, srgb, assetCacheKey);
    }

    public static ShaderPreviewTexture CreateShaderPreviewTextureFromBottomUpRgba(
        byte[] bottomUpRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey) =>
        new(
            Width: width,
            Height: height,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: bottomUpRgba,
            Filter: 1,
            Wrap: 0,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 1,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: srgb)
        {
            AssetCacheKey = assetCacheKey
        };

    public static byte[] FlipRgbaRowsVertically(byte[] src, int width, int height)
    {
        int rowBytes = checked(width * 4);
        int totalBytes = checked(rowBytes * height);
        var flipped = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(src, y * rowBytes, flipped, (height - 1 - y) * rowBytes, rowBytes);
        }
        return flipped;
    }

    public static bool HasTransparentPixels(byte[]? rgbaBytes)
    {
        if (rgbaBytes == null || rgbaBytes.Length < 4)
        {
            return false;
        }

        for (int p = 3; p < rgbaBytes.Length; p += 4)
        {
            if (rgbaBytes[p] < 250)
            {
                return true;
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
