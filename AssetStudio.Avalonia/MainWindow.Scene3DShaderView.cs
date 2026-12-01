#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int Scene3DShaderViewIntervalMs = 120;

    private enum Scene3DShaderAssetState { Pending, Ready, Unsupported }

    private Scene3DShaderViewWorker? _scene3DShaderWorker;
    private DispatcherTimer? _scene3DShaderTimer;
    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot;
    private readonly Dictionary<Scene3DEditKey, int> _scene3DShaderMaterialKeys = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMaterialStates = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMeshStates = new();
    private readonly Stopwatch _scene3DShaderClock = new();
    private bool _scene3DShaderRendering;
    private bool _scene3DShaderPreparing;
    private bool _scene3DShaderAssetsChanged;
    private int _scene3DShaderGeneration;
    private int _scene3DShaderLastSignature;
    private int _scene3DShaderLastRenderedCount;

    private void InitializeScene3DShaderViewHooks()
    {
        ViewModel.Scene3DPreview.ShaderViewToggled += enabled =>
        {
            if (enabled)
            {
                StartScene3DShaderView();
            }
            else
            {
                StopScene3DShaderView();
            }
        };
    }

    private void StartScene3DShaderView()
    {
        if (!OperatingSystem.IsWindows() || IsWindowClosingOrClosed)
        {
            ViewModel.Scene3DPreview.IsShaderViewEnabled = false;
            return;
        }

        _scene3DShaderClock.Restart();
        _scene3DShaderLastSignature = 0;
        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
        _scene3DShaderTimer.Start();
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Preparing real shaders...";
        TickScene3DShaderView();
    }

    private void StopScene3DShaderView()
    {
        _scene3DShaderGeneration++;
        _scene3DShaderTimer?.Stop();
        _scene3DShaderWorker?.Dispose();
        _scene3DShaderWorker = null;
        _scene3DShaderSnapshot = null;
        _scene3DShaderMaterialKeys.Clear();
        _scene3DShaderMaterialStates.Clear();
        _scene3DShaderMeshStates.Clear();
        _scene3DShaderRendering = false;
        _scene3DShaderPreparing = false;
        _scene3DShaderClock.Reset();
        ViewModel.Scene3DPreview.ShaderViewStatusText = string.Empty;
        GLPreviewControl?.SetScene3DShaderFrame(null);
    }

    private void ResetScene3DShaderView()
    {
        if (ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            ViewModel.Scene3DPreview.IsShaderViewEnabled = false;
        }
        else
        {
            StopScene3DShaderView();
        }
    }

    private DispatcherTimer CreateScene3DShaderTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs) };
        timer.Tick += (_, _) => TickScene3DShaderView();
        return timer;
    }

    private void TickScene3DShaderView()
    {
        if (!ViewModel.Scene3DPreview.IsShaderViewEnabled || IsWindowClosingOrClosed || GLPreviewControl == null)
        {
            return;
        }

        var request = GLPreviewControl.CaptureScene3DShaderViewRequest();
        if (request == null)
        {
            return;
        }

        var worker = _scene3DShaderWorker;
        if (worker == null || !ReferenceEquals(request.Snapshot, _scene3DShaderSnapshot))
        {
            _scene3DShaderGeneration++;
            _scene3DShaderWorker?.Dispose();
            worker = _scene3DShaderWorker = new Scene3DShaderViewWorker();
            _scene3DShaderSnapshot = request.Snapshot;
            _scene3DShaderMaterialKeys.Clear();
            _scene3DShaderMaterialStates.Clear();
            _scene3DShaderMeshStates.Clear();
            _scene3DShaderRendering = false;
            _scene3DShaderPreparing = false;
            _scene3DShaderLastSignature = 0;
            GLPreviewControl.SetScene3DShaderFrame(null);
        }

        if (!_scene3DShaderPreparing)
        {
            _ = PrepareScene3DShaderAssetsAsync(worker, request, _scene3DShaderGeneration);
        }

        if (_scene3DShaderRendering)
        {
            return;
        }

        var draws = new List<Scene3DShaderDraw>();
        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        foreach (var visible in request.Items)
        {
            var item = visible.Item;
            if (!TryGetScene3DShaderMaterialKey(item, out int materialKey)
                || _scene3DShaderMaterialStates.GetValueOrDefault(materialKey) != Scene3DShaderAssetState.Ready
                || _scene3DShaderMeshStates.GetValueOrDefault(item.MeshIndex) != Scene3DShaderAssetState.Ready)
            {
                continue;
            }

            draws.Add(new Scene3DShaderDraw(
                item.Index,
                materialKey,
                item.MeshIndex,
                Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded),
                visible.ViewDepth));
            hash.Add(item.Index);
            hash.Add(visible.WorldRightHanded);
        }

        int signature = hash.ToHashCode();
        if (signature == _scene3DShaderLastSignature && !_scene3DShaderAssetsChanged)
        {
            return;
        }

        _scene3DShaderLastSignature = signature;
        _scene3DShaderAssetsChanged = false;
        if (draws.Count == 0)
        {
            GLPreviewControl.SetScene3DShaderFrame(null);
            UpdateScene3DShaderStatus(0);
            return;
        }

        _scene3DShaderRendering = true;
        int generation = _scene3DShaderGeneration;
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(request.ViewRightHanded, request.ProjectionOpenGl, request.EyeRightHanded);
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        worker.InvokeAsync(renderer => renderer.Render(draws, view, projection, eye, request.PixelWidth, request.PixelHeight, time, CancellationToken.None))
            .ContinueWith(task => Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                _scene3DShaderRendering = false;
                if (task.IsCompletedSuccessfully)
                {
                    GLPreviewControl?.SetScene3DShaderFrame(task.Result);
                    UpdateScene3DShaderStatus(task.Result.RenderedItemIndices.Count);
                }
                else if (task.Exception != null)
                {
                    Logger.Warning($"Scene shader view frame failed: {task.Exception.GetBaseException().Message}");
                    ViewModel.Scene3DPreview.ShaderViewStatusText = "Real shaders stopped: Direct3D 11 is not available.";
                    _scene3DShaderTimer?.Stop();
                }
            }), TaskScheduler.Default);
    }

    private bool TryGetScene3DShaderMaterialKey(Scene3DRenderItem item, out int key)
    {
        key = 0;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            return false;
        }

        var editKey = item.MaterialPathId != 0
            ? Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId)
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);
        if (!_scene3DShaderMaterialKeys.TryGetValue(editKey, out key))
        {
            key = _scene3DShaderMaterialKeys.Count + 1;
            _scene3DShaderMaterialKeys[editKey] = key;
        }

        return true;
    }

    private async Task PrepareScene3DShaderAssetsAsync(Scene3DShaderViewWorker worker, Scene3DShaderViewRequest request, int generation)
    {
        _scene3DShaderPreparing = true;
        try
        {
            foreach (var visible in request.Items.OrderBy(static v => v.ViewDepth))
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                var item = visible.Item;
                if (TryGetScene3DShaderMaterialKey(item, out int materialKey) && !_scene3DShaderMaterialStates.ContainsKey(materialKey))
                {
                    _scene3DShaderMaterialStates[materialKey] = Scene3DShaderAssetState.Pending;
                    var state = await PrepareScene3DShaderMaterialAsync(worker, request.Snapshot, item, materialKey);
                    if (generation != _scene3DShaderGeneration)
                    {
                        return;
                    }

                    _scene3DShaderMaterialStates[materialKey] = state;
                    _scene3DShaderAssetsChanged |= state == Scene3DShaderAssetState.Ready;
                    UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount);
                }

                if (_scene3DShaderMaterialStates.GetValueOrDefault(materialKey) == Scene3DShaderAssetState.Ready
                    && !_scene3DShaderMeshStates.ContainsKey(item.MeshIndex))
                {
                    _scene3DShaderMeshStates[item.MeshIndex] = Scene3DShaderAssetState.Pending;
                    var state = await PrepareScene3DShaderMeshAsync(worker, request.Snapshot, item);
                    if (generation != _scene3DShaderGeneration)
                    {
                        return;
                    }

                    _scene3DShaderMeshStates[item.MeshIndex] = state;
                    _scene3DShaderAssetsChanged |= state == Scene3DShaderAssetState.Ready;
                }
            }
        }
        finally
        {
            if (generation == _scene3DShaderGeneration)
            {
                _scene3DShaderPreparing = false;
            }
        }
    }

    private async Task<Material?> ResolveScene3DShaderMaterialAsync(Scene3DPreviewSnapshot snapshot, Scene3DRenderItem item)
    {
        if (item.MaterialPathId != 0)
        {
            var materialItem = await ResolveScene3DAssetItemAsync(item.MaterialSourceFileName, item.MaterialPathId, ClassIDType.Material, item.MaterialName);
            return materialItem == null ? null : materialItem.Asset as Material ?? ResolveAssetForPreview(materialItem) as Material;
        }

        var goItem = await ResolveScene3DAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        var go = goItem == null ? null : goItem.Asset as GameObject ?? ResolveAssetForPreview(goItem) as GameObject;
        if (go == null)
        {
            return null;
        }

        int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh) : 0;
        return await Task.Run(() =>
        {
            EnsureLocalHierarchyObjectsLoadedForFile(go.assetsFile);
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            Renderer? renderer = (Renderer?)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
            var materials = renderer?.m_Materials;
            if (materials == null || materials.Length == 0)
            {
                return null;
            }

            var reference = materials[Math.Min(slot, materials.Length - 1)];
            if (reference == null || reference.IsNull)
            {
                return null;
            }

            if (!reference.TryGet(out var material))
            {
                EnsureIndexedExternalSourcesLoaded(go.assetsFile);
                reference.ResetCache();
                reference.TryGet(out material);
            }

            return material;
        });
    }

    private async Task<Scene3DShaderAssetState> PrepareScene3DShaderMaterialAsync(Scene3DShaderViewWorker worker, Scene3DPreviewSnapshot snapshot, Scene3DRenderItem item, int materialKey)
    {
        try
        {
            var material = await ResolveScene3DShaderMaterialAsync(snapshot, item);
            if (material == null)
            {
                Logger.Warning($"Real shader view: material of '{item.Name}' could not be loaded.");
                return Scene3DShaderAssetState.Unsupported;
            }

            var scene = await Task.Run(() =>
            {
                if (material.m_Shader == null || !material.m_Shader.TryGet(out var shader))
                {
                    EnsureIndexedExternalSourcesLoaded(material.assetsFile);
                    material.m_Shader?.ResetCache();
                    if (material.m_Shader == null || !material.m_Shader.TryGet(out shader))
                    {
                        Logger.Warning($"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
                        return null;
                    }
                }

                if (!ShaderPreviewService.UsesShaderPreview(shader.version))
                {
                    Logger.Warning($"Real shader view: Unity {string.Join(".", shader.version)} shaders are not supported yet.");
                    return null;
                }

                var prepared = PrepareScene3DShaderScene(shader, material);
                if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
                {
                    Logger.Warning($"Real shader view: '{prepared.ShaderName}' on '{material.m_Name}' stays approximate because {reason}.");
                    return null;
                }

                return prepared;
            });
            if (scene == null)
            {
                return Scene3DShaderAssetState.Unsupported;
            }

            await worker.InvokeAsync(renderer =>
            {
                renderer.AddMaterial(materialKey, scene);
                return true;
            });
            return Scene3DShaderAssetState.Ready;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Real shader unavailable for material '{item.MaterialName}': {ex.Message}");
            return Scene3DShaderAssetState.Unsupported;
        }
    }

    private async Task<Scene3DShaderAssetState> PrepareScene3DShaderMeshAsync(Scene3DShaderViewWorker worker, Scene3DPreviewSnapshot snapshot, Scene3DRenderItem item)
    {
        if ((uint)item.MeshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return Scene3DShaderAssetState.Unsupported;
        }

        try
        {
            var unique = snapshot.UniqueMeshes[item.MeshIndex];
            var payload = unique.PreparedGeometry;
            if (payload == null || !payload.IsValid)
            {
                var mesh = unique.SourceMesh;
                if (mesh == null)
                {
                    var meshItem = await ResolveScene3DAssetItemAsync(unique.MeshSourceFileName, unique.MeshPathId, ClassIDType.Mesh, unique.Name);
                    mesh = meshItem == null ? null : meshItem.Asset as Mesh ?? ResolveAssetForPreview(meshItem) as Mesh;
                }

                if (mesh == null)
                {
                    return Scene3DShaderAssetState.Unsupported;
                }

                payload = await Task.Run(() => Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, unique.FirstSubMesh, unique.SubMeshCount));
            }

            if (!payload.IsValid)
            {
                return Scene3DShaderAssetState.Unsupported;
            }

            await worker.InvokeAsync(renderer =>
            {
                renderer.AddMesh(item.MeshIndex, payload.InterleavedPosNormUv, payload.Indices);
                return true;
            });
            return Scene3DShaderAssetState.Ready;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Real shader mesh unavailable for '{item.Name}': {ex.Message}");
            return Scene3DShaderAssetState.Unsupported;
        }
    }

    private ShaderPreviewScene PrepareScene3DShaderScene(Shader shader, Material material)
    {
        if (!ShaderPreviewService.HasUniversalSubShader(shader))
        {
            return PrepareShaderScene(shader, material, CancellationToken.None);
        }

        using var evictionSuspension = assetsManager.LruCache.SuspendEviction();
        return ShaderPreviewService.PrepareUniversal(shader, material, EnsureIndexedExternalSourcesLoaded,
            ResolveSemanticRelationHandleForPreview, CancellationToken.None, sceneCameraTextures: true);
    }

    private void UpdateScene3DShaderStatus(int renderedCount)
    {
        _scene3DShaderLastRenderedCount = renderedCount;
        int ready = _scene3DShaderMaterialStates.Values.Count(static s => s == Scene3DShaderAssetState.Ready);
        int unsupported = _scene3DShaderMaterialStates.Values.Count(static s => s == Scene3DShaderAssetState.Unsupported);
        int pending = _scene3DShaderMaterialStates.Values.Count(static s => s == Scene3DShaderAssetState.Pending);
        ViewModel.Scene3DPreview.ShaderViewStatusText = pending > 0 || _scene3DShaderPreparing
            ? $"{renderedCount} objects with real shaders · {ready} materials ready, {unsupported} approximate, loading more..."
            : $"{renderedCount} objects with real shaders · {ready} materials ready, {unsupported} approximate";
    }
}
