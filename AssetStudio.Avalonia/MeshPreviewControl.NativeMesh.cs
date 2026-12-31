#nullable enable

using System;
using AssetStudio.Avalonia.Services.Viewport;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;
using OpenTkMatrix4 = OpenTK.Mathematics.Matrix4;
using OpenTkVector2 = OpenTK.Mathematics.Vector2;
using OpenTkVector3 = OpenTK.Mathematics.Vector3;

namespace AssetStudio.Avalonia;

public partial class MeshPreviewControl
{
    private readonly NativeMeshPresentationGate nativeMeshRenderGate = new();
    private ShaderPreviewRenderer.SceneRenderer? nativeMeshRenderer;
    private IShaderPreviewDevice? nativeMeshDevice;
    private VulkanZeroCopyPresentRing? nativeMeshVulkanRing;
    private float[]? nativeMeshInterleavedSource;
    private int[]? nativeMeshIndexSource;
    private OpenTkVector3[]? nativeMeshLegacyVertexSource;
    private OpenTkVector3[]? nativeMeshLegacyNormalSource;
    private OpenTkVector2[]? nativeMeshLegacyUvSource;
    private Scene3DPreviewSnapshot? nativeMeshSnapshotSource;
    private Scene3DShaderDraw[]? nativeMeshCachedDraws;
    private int nativeMeshCachedStateHash;
    private Scene3DShaderDraw[]? nativeMeshCachedLegacyDraw;
    private OpenTkMatrix4 nativeMeshCachedLegacyModelMatrix;
    private readonly System.Collections.Generic.HashSet<int> nativeMeshUploadedMeshKeys = new();
    private readonly System.Collections.Generic.HashSet<int> nativeMeshUploadedMaterialKeys = new();
    private int nativeMeshWidth;
    private int nativeMeshHeight;
    private (NumericsVector3 Center, NumericsVector3 Extents) nativeMeshBounds;
    private bool nativeMeshMaterialReady;
    private int nativeMeshPresentationGeneration;
    private int nativeMeshRenderPending;
    private int nativeMeshRenderInFlight;
    private int _nativeMeshDisposed;

    internal Func<long>? ReadPreviewGenerationCallback { get; set; }
    internal Func<bool>? IsMeshPreviewSurfaceActiveCallback { get; set; }

    private bool IsNativeMeshPreviewStillCurrent(int localGeneration, long expectedPreviewGeneration)
    {
        if (Volatile.Read(ref _nativeMeshDisposed) != 0
            || nativeMeshRenderGate == null
            || nativeMeshRenderGate.IsClosed
            || _suspendedForHiddenTab
            || localGeneration != Volatile.Read(ref nativeMeshPresentationGeneration)
            || IsScene3DMode
            || IsMaterialShaderPreview
            || !showMesh)
        {
            return false;
        }

        if (ReadPreviewGenerationCallback is { } readGen && readGen() != expectedPreviewGeneration)
        {
            return false;
        }

        if (IsMeshPreviewSurfaceActiveCallback is { } isMeshSurfaceActive && !isMeshSurfaceActive())
        {
            return false;
        }

        return true;
    }

    internal void ScheduleNativeMeshRender() => RequestNativeMeshRender();

    internal void SuspendNativeMeshForHiddenTab()
    {
        Interlocked.Exchange(ref nativeMeshRenderPending, 0);
        Interlocked.Increment(ref nativeMeshPresentationGeneration);
    }

    internal void ResumeNativeMeshAfterHiddenTab()
    {
        if (_suspendedForHiddenTab || IsScene3DMode || IsMaterialShaderPreview || !showMesh || !HasNativeMeshImage)
        {
            return;
        }

        RequestNativeMeshRender();
    }

    internal void RequestNativeMeshRender()
    {
        if (Volatile.Read(ref _nativeMeshDisposed) != 0
            || nativeMeshRenderGate == null
            || nativeMeshRenderGate.IsClosed
            || _suspendedForHiddenTab
            || IsScene3DMode
            || IsMaterialShaderPreview
            || !showMesh
            || !HasNativeMeshImage)
        {
            return;
        }
        if (ShaderPreviewRendererFactory.Default.PreferredBackend is not
            (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12 or ShaderPreviewBackendKind.Vulkan))
        {
            return;
        }

        Interlocked.Exchange(ref nativeMeshRenderPending, 1);
        if (Interlocked.CompareExchange(ref nativeMeshRenderInFlight, 1, 0) != 0)
        {
            return;
        }

        global::Avalonia.Threading.Dispatcher.UIThread.Post(
            RunCoalescedNativeMeshRenderLoop,
            global::Avalonia.Threading.DispatcherPriority.Render);
    }

    private async void RunCoalescedNativeMeshRenderLoop()
    {
        try
        {
            while (Interlocked.Exchange(ref nativeMeshRenderPending, 0) != 0)
            {
                if (Volatile.Read(ref _nativeMeshDisposed) != 0
                    || nativeMeshRenderGate == null
                    || nativeMeshRenderGate.IsClosed
                    || _suspendedForHiddenTab
                    || IsScene3DMode
                    || IsMaterialShaderPreview
                    || !showMesh
                    || !HasNativeMeshImage)
                {
                    Interlocked.Exchange(ref nativeMeshRenderPending, 0);
                    break;
                }

                await RenderNativeMeshAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AssetStudio.Logger.Warning($"Native mesh preview camera update failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref nativeMeshRenderInFlight, 0);
            if (Volatile.Read(ref _nativeMeshDisposed) == 0
                && nativeMeshRenderGate != null
                && !nativeMeshRenderGate.IsClosed
                && global::Avalonia.Controls.TopLevel.GetTopLevel(this) != null
                && !_suspendedForHiddenTab
                && Volatile.Read(ref nativeMeshRenderPending) != 0
                && !IsScene3DMode
                && !IsMaterialShaderPreview
                && showMesh
                && HasNativeMeshImage
                && Interlocked.CompareExchange(ref nativeMeshRenderInFlight, 1, 0) == 0)
            {
                global::Avalonia.Threading.Dispatcher.UIThread.Post(
                    RunCoalescedNativeMeshRenderLoop,
                    global::Avalonia.Threading.DispatcherPriority.Render);
            }
        }
    }

    private static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) BuildNativeMeshCamera(
        bool hasSnapshotSource,
        NumericsVector3 boundsCenter,
        ViewportOrbit orbit,
        OpenTkMatrix4 legacyViewMatrix,
        int width,
        int height)
    {
        float aspect = width / (float)Math.Max(1, height);
        if (hasSnapshotSource)
        {
            var target = new NumericsVector3(orbit.Target.X, orbit.Target.Y, orbit.Target.Z);
            float distance = Math.Max(0.05f, orbit.Distance);
            float cosPitch = MathF.Cos(orbit.Pitch);
            var eye = target + new NumericsVector3(
                MathF.Sin(orbit.Yaw) * cosPitch * distance,
                MathF.Sin(orbit.Pitch) * distance,
                MathF.Cos(orbit.Yaw) * cosPitch * distance);
            var view = NumericsMatrix4x4.CreateLookAt(eye, target, NumericsVector3.UnitY);
            var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(
                50f * MathF.PI / 180f,
                aspect,
                0.01f,
                Math.Max(1000f, distance * 100f));
            return ShaderPreviewRenderer.ConvertSceneCamera(view, projection, eye);
        }

        var rawView = ToNumericsMatrix(legacyViewMatrix);
        float zoomScale = MathF.Max(0.01f, new NumericsVector3(rawView.M11, rawView.M12, rawView.M13).Length());
        float invScale = 1f / zoomScale;
        var rigidView = new NumericsMatrix4x4(
            rawView.M11 * invScale, rawView.M12 * invScale, rawView.M13 * invScale, 0f,
            rawView.M21 * invScale, rawView.M22 * invScale, rawView.M23 * invScale, 0f,
            rawView.M31 * invScale, rawView.M32 * invScale, rawView.M33 * invScale, 0f,
            rawView.M41 * invScale, rawView.M42 * invScale, rawView.M43 * invScale, 1f);
        float cameraDistance = Math.Clamp(3.2f / zoomScale, 0.15f, 500f);
        var legacyView = rigidView * NumericsMatrix4x4.CreateTranslation(0f, 0f, -cameraDistance);
        var legacyEye = NumericsMatrix4x4.Invert(legacyView, out var invLegacyView)
            ? new NumericsVector3(invLegacyView.M41, invLegacyView.M42, invLegacyView.M43)
            : boundsCenter + new NumericsVector3(0f, 0f, cameraDistance);
        var legacyProjection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(
            50f * MathF.PI / 180f,
            aspect,
            MathF.Max(0.001f, cameraDistance * 0.01f),
            MathF.Max(1000f, cameraDistance * 100f));
        return ShaderPreviewRenderer.ConvertSceneCamera(legacyView, legacyProjection, legacyEye);
    }

    internal Task RenderNativeMeshAsync() => RenderNativeMeshAsync(CancellationToken.None, false);

    private async Task RenderNativeMeshAsync(CancellationToken token, bool confirm)
    {
        if (Volatile.Read(ref _nativeMeshDisposed) != 0
            || nativeMeshRenderGate == null
            || nativeMeshRenderGate.IsClosed
            || _suspendedForHiddenTab
            || IsScene3DMode
            || IsMaterialShaderPreview
            || !showMesh)
        {
            return;
        }
        if (IsMeshPreviewSurfaceActiveCallback is { } initialActiveCheck && !initialActiveCheck())
        {
            return;
        }
        var backend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        if (backend is not (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12 or ShaderPreviewBackendKind.Vulkan))
        {
            return;
        }

        int generation = Volatile.Read(ref nativeMeshPresentationGeneration);
        long expectedPreviewGen = ReadPreviewGenerationCallback?.Invoke() ?? 0L;
        bool gateAcquired = false;
        try
        {
            await nativeMeshRenderGate.WaitAsync().ConfigureAwait(true);
            gateAcquired = true;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsNativeMeshPreviewStillCurrent(generation, expectedPreviewGen) ||
                backend != ShaderPreviewRendererFactory.Default.PreferredBackend)
            {
                return;
            }
            if (!TryGetNativeMeshSize(out int width, out int height))
            {
                return;
            }

            if (backend == ShaderPreviewBackendKind.Direct3D12)
            {
                await RenderDirect3D12MeshAsync(generation, expectedPreviewGen, width, height, token, confirm);
                return;
            }

            var surface = await GetNativeMeshSurfaceAsync().ConfigureAwait(true);
            if (!IsNativeMeshPreviewStillCurrent(generation, expectedPreviewGen))
            {
                return;
            }
            EnsureNativeMeshRenderer(surface.AdapterLuid);
            var draws = EnsureNativeMeshSources(isUnifiedAssetPreviewMode ? activeSceneSnapshot : null,
                vertexData, normalData, uvData, indiceData, modelMatrixData, null);
            if (draws.Length == 0)
            {
                return;
            }

            var (sceneView, sceneProjection, sceneEye) = BuildNativeMeshCamera(
                nativeMeshSnapshotSource is not null,
                nativeMeshBounds.Center,
                NavigationOrbit,
                viewMatrixData,
                width,
                height);

            Scene3DEffectiveLighting? lighting = null;
            if (nativeMeshSnapshotSource is { } snapshot)
            {
                var orbitTarget = new NumericsVector3(NavigationOrbit.Target.X, NavigationOrbit.Target.Y, NavigationOrbit.Target.Z);
                float orbitDist = Math.Max(0.05f, NavigationOrbit.Distance);
                float orbitCosPitch = MathF.Cos(NavigationOrbit.Pitch);
                var orbitEye = orbitTarget + new NumericsVector3(
                    MathF.Sin(NavigationOrbit.Yaw) * orbitCosPitch * orbitDist,
                    MathF.Sin(NavigationOrbit.Pitch) * orbitDist,
                    MathF.Cos(NavigationOrbit.Yaw) * orbitCosPitch * orbitDist);
                lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                    snapshot.SceneLights,
                    snapshot.SceneLights.Count > 0,
                    snapshot.Environment,
                    orbitEye);
            }

            if (nativeMeshDevice is VulkanPreviewDevice vk)
            {
                VulkanZeroCopyFramePacket packet;
                VulkanZeroCopyPresentRing ring;
                using (vk.EnterContextScope())
                {
                    ring = nativeMeshVulkanRing ??= new VulkanZeroCopyPresentRing(vk);
                    ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm);
                    var targetSlot = ring.AcquireNextWriteSlot(out int slot);
                    nativeMeshRenderer!.SetExternalPresentTarget(targetSlot);
                    try
                    {
                        _ = RenderNativeMeshFrame(draws, sceneView, sceneProjection, sceneEye, width, height, lighting);
                    }
                    finally
                    {
                        nativeMeshRenderer.ClearExternalPresentTarget();
                    }
                    packet = ring.EndFrameAndBuildPacket(slot);
                }
                if (!packet.IsZeroCopy)
                {
                    TryDiscardNativeMeshVulkanPacket(vk, ring, in packet);
                    throw new InvalidOperationException("Vulkan did not produce a zero-copy native mesh frame.");
                }
                bool presented;
                try
                {
                    presented = await surface.Vulkan.PresentMeshAsync(packet, vk, ring).ConfigureAwait(true);
                }
                catch (VulkanCompositionSurface.VulkanPresentDeferredTimeoutException)
                {
                    throw;
                }
                catch
                {
                    TryDiscardNativeMeshVulkanPacket(vk, ring, in packet);
                    throw;
                }
                if (!presented)
                {
                    TryDiscardNativeMeshVulkanPacket(vk, ring, in packet);
                    return;
                }
                if (!IsNativeMeshPreviewStillCurrent(generation, expectedPreviewGen))
                {
                    return;
                }
                NativeMeshPresentationActive = true;
                surface.SetVisible(true);
                return;
            }

            Scene3DShaderFrame d3dFrame;
            using (nativeMeshDevice?.EnterContextScope())
            {
                d3dFrame = RenderNativeMeshFrame(draws, sceneView, sceneProjection, sceneEye, width, height, lighting);
            }
            if (d3dFrame.SharedPresentHandle == 0)
            {
                throw new InvalidOperationException("The native mesh renderer did not produce a shared presentation texture.");
            }
            await surface.PresentAsync(
                d3dFrame.SharedPresentHandle,
                d3dFrame.Width,
                d3dFrame.Height,
                d3dFrame.PresentSlotIndex >= 0 ? d3dFrame.PresentSlotIndex : 0).ConfigureAwait(true);
            if (!IsNativeMeshPreviewStillCurrent(generation, expectedPreviewGen))
            {
                return;
            }
            NativeMeshPresentationActive = true;
            surface.SetVisible(true);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (gateAcquired)
            {
                try
                {
                    nativeMeshRenderGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    internal void ClearNativeMeshPresentation()
    {
        Interlocked.Increment(ref nativeMeshPresentationGeneration);
        Interlocked.Exchange(ref nativeMeshRenderPending, 0);
        NativeMeshPresentationActive = false;
        ReplaceDirect3D12MeshImage(null);
    }

    internal void DisposeNativeMeshRenderer(bool finalTeardown = false)
    {
        var task = DisposeNativeMeshRendererAsync(finalTeardown);
        if (!task.IsCompletedSuccessfully)
        {
            AsyncTaskObserver.Observe(task, "DisposeNativeMeshRenderer");
        }
    }

    internal Task DisposeNativeMeshRendererAsync(bool finalTeardown = true)
    {
        if (finalTeardown)
        {
            Interlocked.Exchange(ref _nativeMeshDisposed, 1);
            ReadPreviewGenerationCallback = null;
            IsMeshPreviewSurfaceActiveCallback = null;
        }

        ClearNativeMeshPresentation();
        if (nativeMeshRenderGate == null)
        {
            ReleaseNativeMeshRenderer();
            return Task.CompletedTask;
        }

        if (!finalTeardown)
        {
            return nativeMeshRenderGate.ResetAsync(ReleaseNativeMeshRenderer);
        }

        var closeTask = nativeMeshRenderGate.CloseAsync(ReleaseNativeMeshRenderer);
        if (closeTask.IsCompleted)
        {
            nativeMeshRenderGate.Dispose();
            return closeTask;
        }
        return DisposeNativeMeshGateAfterCloseAsync(closeTask);
    }

    private async Task DisposeNativeMeshGateAfterCloseAsync(Task closeTask)
    {
        try
        {
            await closeTask.ConfigureAwait(false);
        }
        finally
        {
            nativeMeshRenderGate.Dispose();
        }
    }

    internal void DisposeViewportCoordinators()
    {
        PickSession?.Dispose();
        _walkJobs?.Dispose();
    }

    // Only called while holding the render gate, after the compositor callback.
    private void ReleaseNativeMeshRenderer()
    {
        var ring = nativeMeshVulkanRing;
        var device = nativeMeshDevice;
        var renderer = nativeMeshRenderer;
        nativeMeshVulkanRing = null;
        nativeMeshRenderer = null;
        nativeMeshDevice = null;
        nativeMeshInterleavedSource = null;
        nativeMeshIndexSource = null;
        nativeMeshLegacyVertexSource = null;
        nativeMeshLegacyNormalSource = null;
        nativeMeshLegacyUvSource = null;
        nativeMeshSnapshotSource = null;
        nativeMeshCachedDraws = null;
        nativeMeshCachedStateHash = 0;
        nativeMeshCachedLegacyDraw = null;
        nativeMeshCachedLegacyModelMatrix = default;
        nativeMeshUploadedMeshKeys.Clear();
        nativeMeshUploadedMaterialKeys.Clear();
        nativeMeshMaterialReady = false;
        _nativeMeshLiveMaterial = null;
        nativeMeshBounds = default;
        try
        {
            if (ring != null)
            {
                if (device is VulkanPreviewDevice vkDevice)
                {
                    using var scope = vkDevice.EnterPresentationScope();
                    ring.Dispose();
                }
                else
                {
                    ring.Dispose();
                }
            }
        }
        finally
        {
            if (renderer != null)
            {
                renderer.Dispose();
            }
            else
            {
                device?.Dispose();
            }
        }
    }

    private static void TryDiscardNativeMeshVulkanPacket(
        VulkanPreviewDevice vk,
        VulkanZeroCopyPresentRing ring,
        in VulkanZeroCopyFramePacket packet)
    {
        try
        {
            using (vk.EnterContextScope())
            {
                ring.DiscardFrame(in packet);
            }
        }
        catch
        {
        }
    }

    private void EnsureNativeMeshRenderer(long? preferredAdapterLuid)
    {
        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        if (nativeMeshRenderer != null)
        {
            bool backendMatches = nativeMeshDevice?.BackendKind == preferredBackend;
            bool adapterMatches = preferredBackend is not (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12)
                || preferredAdapterLuid is not > 0
                || nativeMeshRenderer.DeviceAdapterLuid == preferredAdapterLuid.Value;
            if (backendMatches && adapterMatches)
            {
                return;
            }
            ReleaseNativeMeshRenderer();
        }
        IShaderPreviewDevice device = preferredBackend == ShaderPreviewBackendKind.Vulkan && preferredAdapterLuid is > 0
            ? new VulkanPreviewDevice(new VulkanContextOptions(PreferredAdapterLuid: preferredAdapterLuid))
            : ShaderPreviewRendererFactory.Default.CreateDevice(preferredAdapterLuid);
        ShaderPreviewRenderer.SceneRenderer renderer;
        try
        {
            renderer = new ShaderPreviewRenderer.SceneRenderer(device,
                enableSharedPresent: preferredBackend != ShaderPreviewBackendKind.Direct3D12);
        }
        catch
        {
            try { device.Dispose(); } catch { }
            throw;
        }
        nativeMeshDevice = device;
        nativeMeshRenderer = renderer;
    }

    private Scene3DShaderDraw[] EnsureNativeMeshSources(Scene3DPreviewSnapshot? source,
        OpenTkVector3[]? vertexData, OpenTkVector3[]? normalData, OpenTkVector2[]? uvData,
        int[]? indiceData, OpenTkMatrix4 modelMatrixData, MaterialLivePreviewOverride? live)
    {
        if (source is { Items.Count: > 0 } snapshot)
        {
            bool snapshotChanged = !ReferenceEquals(nativeMeshSnapshotSource, snapshot);
            var previousLive = _nativeMeshLiveMaterial;
            if (!ReferenceEquals(previousLive, live))
            {
                nativeMeshCachedDraws = null;
                _nativeMeshLiveMaterial = live;
            }
            if (snapshotChanged)
            {
                nativeMeshUploadedMeshKeys.Clear();
                nativeMeshUploadedMaterialKeys.Clear();
                nativeMeshSnapshotSource = snapshot;
                nativeMeshCachedDraws = null;
                nativeMeshCachedStateHash = 0;
                nativeMeshCachedLegacyDraw = null;
                nativeMeshInterleavedSource = null;
                nativeMeshIndexSource = null;
                nativeMeshMaterialReady = false;
            }

            var stateHasher = new HashCode();
            stateHasher.Add(snapshot.Items.Count);
            stateHasher.Add(snapshot.UniqueMeshes.Count);
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (item == null || !item.IsActive || item.IsCollider || item.MeshIndex < 0)
                {
                    continue;
                }
                stateHasher.Add(item.Index);
                stateHasher.Add(item.MeshIndex);
                stateHasher.Add(item.WorldMatrix);
                stateHasher.Add(item.CastShadows);
                stateHasher.Add(item.ReceiveShadows);
                stateHasher.Add(item.LightmapIndex);
                stateHasher.Add(item.RenderingLayerMask);
            }
            int stateHash = stateHasher.ToHashCode();
            if (!snapshotChanged && nativeMeshCachedDraws != null && stateHash == nativeMeshCachedStateHash)
            {
                return nativeMeshCachedDraws;
            }

            var meshByIndex = new System.Collections.Generic.Dictionary<int, Scene3DUniqueMesh>(snapshot.UniqueMeshes.Count);
            for (int i = 0; i < snapshot.UniqueMeshes.Count; i++)
            {
                var u = snapshot.UniqueMeshes[i];
                if (u != null)
                {
                    meshByIndex[u.MeshIndex] = u;
                }
            }

            var draws = new System.Collections.Generic.List<Scene3DShaderDraw>(snapshot.Items.Count);
            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);

            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (item == null || !item.IsActive || item.IsCollider || item.MeshIndex < 0)
                {
                    continue;
                }
                if (!meshByIndex.TryGetValue(item.MeshIndex, out var unique))
                {
                    continue;
                }

                int meshKey = item.MeshIndex + 1;
                if (!nativeMeshUploadedMeshKeys.Contains(meshKey))
                {
                    var payload = unique.PreparedGeometry ?? Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
                    if (!payload.IsValid)
                    {
                        continue;
                    }
                    nativeMeshRenderer!.AddMesh(meshKey, payload.InterleavedPosNormUv, payload.Indices);
                    nativeMeshUploadedMeshKeys.Add(meshKey);
                }

                int matKey = item.Index + 1;
                bool hasOverride = MaterialLivePreviewService.MatchesSceneItem(item, live);
                if (!nativeMeshUploadedMaterialKeys.Contains(matKey) || (!ReferenceEquals(live, previousLive)
                    && (hasOverride || MaterialLivePreviewService.MatchesSceneItem(item, previousLive))))
                {
                    nativeMeshRenderer!.SetFallbackMaterial(matKey, BuildNativePbrMaterial(snapshot, item, hasOverride ? live : null));
                    nativeMeshUploadedMaterialKeys.Add(matKey);
                }

                min = NumericsVector3.Min(min, item.WorldMin);
                max = NumericsVector3.Max(max, item.WorldMax);
                draws.Add(new Scene3DShaderDraw(
                    item.Index,
                    MaterialKey: matKey,
                    MeshKey: meshKey,
                    item.WorldMatrix,
                    0f,
                    IsFallbackPbr: true,
                    CastShadows: item.CastShadows,
                    ReceiveShadows: item.ReceiveShadows,
                    LightmapIndex: item.LightmapIndex,
                    LightmapScaleOffset: item.LightmapScaleOffset,
                    WorldCenterUnity: (item.WorldMin + item.WorldMax) * 0.5f,
                    WorldBoundsExtentUnity: NumericsVector3.Max((item.WorldMax - item.WorldMin) * 0.5f, new NumericsVector3(0.001f)),
                    RenderingLayerMask: item.RenderingLayerMask));
            }

            if (snapshotChanged)
            {
                nativeMeshBounds = float.IsFinite(min.X) && float.IsFinite(max.X)
                    ? ((min + max) * 0.5f, NumericsVector3.Max((max - min) * 0.5f, new NumericsVector3(0.001f)))
                    : (NumericsVector3.Zero, NumericsVector3.One);
            }

            nativeMeshCachedDraws = draws.Count == 0 ? Array.Empty<Scene3DShaderDraw>() : draws.ToArray();
            nativeMeshCachedStateHash = stateHash;
            return nativeMeshCachedDraws;
        }

        if (vertexData is not { Length: > 0 } vertices || indiceData is not { Length: >= 3 } indices)
        {
            return Array.Empty<Scene3DShaderDraw>();
        }
        bool changedLegacy = nativeMeshSnapshotSource != null
            || nativeMeshInterleavedSource == null
            || !ReferenceEquals(nativeMeshLegacyVertexSource, vertices)
            || !ReferenceEquals(nativeMeshLegacyNormalSource, normalData)
            || !ReferenceEquals(nativeMeshLegacyUvSource, uvData)
            || !ReferenceEquals(nativeMeshIndexSource, indices);
        if (changedLegacy)
        {
            var interleaved = new float[vertices.Length * 8];
            for (int i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i];
                OpenTkVector3 n = normalData != null && i < normalData.Length ? normalData[i] : OpenTkVector3.UnitY;
                OpenTkVector2 uv = uvData != null && i < uvData.Length ? uvData[i] : OpenTkVector2.Zero;
                int o = i * 8;
                interleaved[o] = p.X;
                interleaved[o + 1] = p.Y;
                interleaved[o + 2] = p.Z;
                interleaved[o + 3] = n.X;
                interleaved[o + 4] = n.Y;
                interleaved[o + 5] = n.Z;
                interleaved[o + 6] = uv.X;
                interleaved[o + 7] = uv.Y;
            }
            nativeMeshRenderer!.AddMesh(1, interleaved, indices);
            nativeMeshInterleavedSource = interleaved;
            nativeMeshIndexSource = indices;
            nativeMeshLegacyVertexSource = vertices;
            nativeMeshLegacyNormalSource = normalData;
            nativeMeshLegacyUvSource = uvData;
            nativeMeshSnapshotSource = null;
            nativeMeshCachedDraws = null;
            nativeMeshCachedStateHash = 0;
            nativeMeshCachedLegacyDraw = null;
            nativeMeshUploadedMeshKeys.Clear();
            nativeMeshUploadedMaterialKeys.Clear();
            nativeMeshBounds = ComputeNativeMeshBounds(interleaved);
            nativeMeshMaterialReady = false;
        }
        if (!nativeMeshMaterialReady)
        {
            nativeMeshRenderer!.SetFallbackMaterial(1, new FallbackPbrMaterialData(
                BaseColorLinear: NumericsVector4.One,
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.35f,
                NormalScale: 1f,
                OcclusionStrength: 1f));
            nativeMeshMaterialReady = true;
        }
        if (nativeMeshCachedLegacyDraw == null || nativeMeshCachedLegacyModelMatrix != modelMatrixData)
        {
            nativeMeshCachedLegacyModelMatrix = modelMatrixData;
            nativeMeshCachedLegacyDraw =
            [
                new Scene3DShaderDraw(0, 1, 1, ToNumericsMatrix(modelMatrixData), 0f, IsFallbackPbr: true,
                    WorldCenterUnity: nativeMeshBounds.Center, WorldBoundsExtentUnity: nativeMeshBounds.Extents)
            ];
        }
        return nativeMeshCachedLegacyDraw;
    }

    private Scene3DShaderFrame RenderNativeMeshFrame(
        System.Collections.Generic.IReadOnlyList<Scene3DShaderDraw> draws,
        NumericsMatrix4x4 view,
        NumericsMatrix4x4 projection,
        NumericsVector3 eye,
        int width,
        int height,
        Scene3DEffectiveLighting? lighting, bool readback = false, CancellationToken token = default) =>
        nativeMeshRenderer!.Render(
            draws,
            view,
            projection,
            eye,
            width,
            height,
            0f,
            token,
            Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                UseSharedPresent = !readback,
                RequireCpuReadback = readback,
                ReuseReadbackBuffer = readback,
                RetainViewportPixels = readback
            },
            sceneLighting: lighting);

    private FallbackPbrMaterialData BuildNativePbrMaterial(Scene3DPreviewSnapshot snapshot, Scene3DRenderItem item,
        MaterialLivePreviewOverride? live)
    {
        // Fallback PBR shades in Linear HDR regardless of project color space; ShaderTextureDecoder respects m_ColorSpace.
        var baseMap = TryReadNativeTexture(snapshot, item.TextureIndex, srgb: true);
        var normalMap = TryReadNativeTexture(snapshot, item.NormalTextureIndex, srgb: false);
        var maskMap = TryReadNativeTexture(snapshot, item.MaskTextureIndex, srgb: false);
        var emissionMap = TryReadNativeTexture(snapshot, item.EmissionTextureIndex, srgb: true);
        var detailAlbedoMap = TryReadNativeTexture(snapshot, item.DetailAlbedoTextureIndex, srgb: true);
        var detailNormalMap = TryReadNativeTexture(snapshot, item.DetailNormalTextureIndex, srgb: false);
        var heightMap = TryReadNativeTexture(snapshot, item.HeightTextureIndex, srgb: false);

        var data = ScenePbrMaterials.BuildFallbackPbrMaterialData(
            item,
            liveOverride: live,
            textureMeta: null,
            sessionTextureOverrides: null);

        return data with
        {
            BaseMap = live is { BaseColorTextureMode: not LiveTextureOverrideMode.KeepOriginal } ? data.BaseMap : baseMap,
            NormalMap = live is { NormalTextureMode: not LiveTextureOverrideMode.KeepOriginal } ? data.NormalMap : normalMap,
            MaskMap = live is { MaskTextureMode: not LiveTextureOverrideMode.KeepOriginal } ? data.MaskMap : maskMap,
            EmissionMap = live is { EmissionTextureMode: not LiveTextureOverrideMode.KeepOriginal } ? data.EmissionMap : emissionMap,
            DetailAlbedoMap = detailAlbedoMap,
            DetailNormalMap = detailNormalMap,
            HeightMap = heightMap,
            MaskMode = maskMap != null
                ? (FallbackMaskPackingMode)Math.Clamp(item.MaskPackingKind, 0, (int)FallbackMaskPackingMode.AlbedoAlphaSmoothness)
                : FallbackMaskPackingMode.None
        };
    }

    private static ShaderPreviewTexture? TryReadNativeTexture(Scene3DPreviewSnapshot snapshot, int textureIndex, bool srgb)
    {
        if (textureIndex < 0 || snapshot.DirectTexturesByIndex is not { } direct
            || !direct.TryGetValue(textureIndex, out var texture) || texture == null)
        {
            return null;
        }
        try
        {
            return ShaderPreviewService.ReadTexture(texture, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: srgb);
        }
        catch
        {
            return null;
        }
    }

    private bool TryGetNativeMeshSize(out int width, out int height)
    {
        width = Math.Max(1, (int)Math.Round(Bounds.Width));
        height = Math.Max(1, (int)Math.Round(Bounds.Height));
        nativeMeshWidth = width;
        nativeMeshHeight = height;
        return width >= 2 && height >= 2;
    }

    private static (NumericsVector3 Center, NumericsVector3 Extents) ComputeNativeMeshBounds(float[] interleaved)
    {
        var min = new NumericsVector3(float.PositiveInfinity);
        var max = new NumericsVector3(float.NegativeInfinity);
        for (int i = 0; i + 2 < interleaved.Length; i += 8)
        {
            var value = new NumericsVector3(interleaved[i], interleaved[i + 1], interleaved[i + 2]);
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z)) continue;
            min = NumericsVector3.Min(min, value);
            max = NumericsVector3.Max(max, value);
        }
        if (!float.IsFinite(min.X) || !float.IsFinite(max.X)) return (NumericsVector3.Zero, NumericsVector3.One);
        return ((min + max) * 0.5f, NumericsVector3.Max((max - min) * 0.5f, new NumericsVector3(0.001f)));
    }

    private static NumericsMatrix4x4 ToNumericsMatrix(OpenTkMatrix4 matrix) => new(
        matrix.M11, matrix.M12, matrix.M13, matrix.M14,
        matrix.M21, matrix.M22, matrix.M23, matrix.M24,
        matrix.M31, matrix.M32, matrix.M33, matrix.M34,
        matrix.M41, matrix.M42, matrix.M43, matrix.M44);

    private static NumericsVector3 ToNumericsVector3(AssetStudio.Vector3 value) =>
        new(value.X, value.Y, value.Z);

    private static NumericsVector4 ToNumericsVector4(AssetStudio.Vector4 value) =>
        new(value.X, value.Y, value.Z, value.W);

    private static NumericsMatrix4x4 ToNumericsMatrix(AssetStudio.Matrix4x4 matrix) => new(
        matrix.M00, matrix.M01, matrix.M02, matrix.M03,
        matrix.M10, matrix.M11, matrix.M12, matrix.M13,
        matrix.M20, matrix.M21, matrix.M22, matrix.M23,
        matrix.M30, matrix.M31, matrix.M32, matrix.M33);
}
