#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Viewport;

namespace AssetStudio.Avalonia;

public partial class MeshPreviewControl
{
    private Scene3DShaderFrame? _direct3D12MeshImage;
    private MaterialLivePreviewOverride? _nativeMeshLiveMaterial;
    private bool HasNativeMeshImage => NativeMeshPresentationActive || _direct3D12MeshImage != null;
    internal bool HasDirect3D12MeshImage => _direct3D12MeshImage != null;

    private void ReplaceDirect3D12MeshImage(Scene3DShaderFrame? next)
    {
        var prior = Interlocked.Exchange(ref _direct3D12MeshImage, next);
        if (prior == null || ReferenceEquals(prior, next)) return;
        prior.ViewportBuffer?.Release(prior);
        prior.CompleteViewportDraw(false);
    }

    private async Task RenderDirect3D12MeshAsync(int generation, long previewGeneration,
        int width, int height, CancellationToken token, bool confirm)
    {
        var route = GraphicsRouting.Current;
        if (route.Policy == ShaderTranslationPolicy.Require)
            throw new NotSupportedException("The mesh inspection material cannot satisfy required shader translation.");
        var adapter = PreferredD3D11AdapterLuid;
        var snapshot = isUnifiedAssetPreviewMode ? activeSceneSnapshot : null;
        var live = activeSceneLiveMaterialOverride;
        var vertices = vertexData;
        var normals = normalMode == 1 ? normal2Data : normalData;
        var uvs = uvData;
        var indices = indiceData;
        var model = modelMatrixData;
        var view = viewMatrixData;
        var orbit = new ViewportOrbit
        {
            Distance = NavigationOrbit.Distance,
            Target = NavigationOrbit.Target,
            Pitch = NavigationOrbit.Pitch,
            Yaw = NavigationOrbit.Yaw
        };
        var frame = await Task.Run(() =>
        {
            using var selection = GraphicsRouting.Push(route);
            EnsureNativeMeshRenderer(adapter);
            if (nativeMeshDevice is not D3D12PreviewDevice device || device.IsSoftware)
                throw new InvalidOperationException("The selected Direct3D 12 adapter was not created.");
            using var scope = device.EnterContextScope();
            var draws = EnsureNativeMeshSources(snapshot, vertices, normals, uvs, indices, model, live);
            if (draws.Length == 0)
                throw new InvalidOperationException("The selected mesh has no drawable geometry.");
            var camera = BuildNativeMeshCamera(snapshot != null, nativeMeshBounds.Center, orbit, view, width, height);
            var lighting = snapshot == null ? null : Scene3DSceneBuilder.ComputeEffectiveLighting(
                snapshot.SceneLights, snapshot.SceneLights.Count > 0, snapshot.Environment, orbit.Eye);
            return RenderNativeMeshFrame(draws, camera.View, camera.Projection, camera.Eye, width, height, lighting,
                readback: true, token);
        }, token).ConfigureAwait(true);

        bool published = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsNativeMeshPreviewStillCurrent(generation, previewGeneration) || route.Generation != GraphicsRouting.Session.Generation
                || !TryGetNativeMeshSize(out int currentWidth, out int currentHeight)
                || (width, height) != (currentWidth, currentHeight))
            {
                if (confirm) throw new OperationCanceledException("The mesh preview changed during rendering.");
                return;
            }
            if (!ScenePresentationChange.HasPayload(frame, ShaderPreviewBackendKind.Direct3D12, true, false)
                || frame.Width != width || frame.Height != height || frame.RenderedItemIndices.Count == 0)
                throw new InvalidOperationException("Direct3D 12 did not return a complete mesh frame.");
            var change = confirm ? new ScenePresentationChange(ShaderPreviewBackendKind.Direct3D12, expectGeometry: true) : null;
            if (change != null)
            {
                frame.ObserveViewportDraw(ok =>
                {
                    if (ok && ReferenceEquals(frame, Volatile.Read(ref _direct3D12MeshImage)))
                        change.Confirm(ShaderPreviewBackendKind.Direct3D12);
                    else
                        change.Fail(new InvalidOperationException("The viewport could not draw the Direct3D 12 mesh."));
                });
                change.Submitted();
            }
            ReplaceDirect3D12MeshImage(frame);
            published = true;
            NativeMeshPresentationActive = false;
            RequestNextFrameRendering();
            if (change != null)
            {
                try
                {
                    await change.WaitAsync(TimeSpan.FromMilliseconds(SceneRenderingCoordinator.ActivePresentWatchdogTimeoutMs), token);
                    if (!IsNativeMeshPreviewStillCurrent(generation, previewGeneration)
                        || route.Generation != GraphicsRouting.Session.Generation
                        || !ReferenceEquals(frame, Volatile.Read(ref _direct3D12MeshImage)))
                        throw new OperationCanceledException("The mesh preview changed during presentation.");
                }
                finally { change.Cancel(); }
            }
        }
        finally
        {
            if (!published) frame.ViewportBuffer?.Release(frame);
        }
    }

    private void DrawDirect3D12Mesh(Scene3DShaderFrame frame)
    {
        var storage = frame.ViewportBuffer;
        if (storage != null && !storage.BeginRead(frame)) return;
        bool presented = false;
        try
        {
            if (TryReleasePendingSceneShaderTextures() && EnsureSceneShaderCompositeProgram())
                presented = TryPresentUnifiedScene3DShaderFrame(frame);
            if (!presented) throw new InvalidOperationException("Direct3D 12 mesh transfer failed.");
        }
        finally
        {
            storage?.EndRead();
            frame.CompleteViewportDraw(presented);
        }
    }

    internal async Task ApplyMeshRendererAsync(ShaderPreviewBackendKind backend, CancellationToken token)
    {
        if (IsScene3DMode || IsMaterialShaderPreview || _suspendedForHiddenTab || !showMesh) return;
        if (backend == ShaderPreviewBackendKind.Direct3D12)
        {
            await RenderNativeMeshAsync(token, confirm: true).ConfigureAwait(true);
            if (!HasDirect3D12MeshImage) throw new InvalidOperationException("The mesh viewport is unavailable.");
        }
        else if (HasDirect3D12MeshImage)
        {
            await DisposeNativeMeshRendererAsync(finalTeardown: false).ConfigureAwait(true);
            if (backend == ShaderPreviewBackendKind.OpenGL)
                RequestNextFrameRendering();
            else
                await RenderNativeMeshAsync(token, confirm: true).ConfigureAwait(true);
        }
    }
}
