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
    private readonly HashSet<int> _scene3DShaderAnimatedMaterials = new();
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderUploadedSessionMeshes = new();
    private readonly Dictionary<int, Scene3DAnimatedMeshFrame> _scene3DShaderUploadedAnimatedMeshes = new();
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
        _scene3DShaderAnimatedMaterials.Clear();
        _scene3DShaderUploadedSessionMeshes.Clear();
        _scene3DShaderUploadedAnimatedMeshes.Clear();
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
            _scene3DShaderAnimatedMaterials.Clear();
            _scene3DShaderUploadedSessionMeshes.Clear();
            _scene3DShaderUploadedAnimatedMeshes.Clear();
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

        var sessionMeshUpdates = CollectSessionMeshUpdates(request.SessionMeshOverrides, out var removedSessionMeshKeys);
        var animatedMeshUpdates = CollectAnimatedMeshUpdates(request.AnimatedMeshes, out var removedAnimatedMeshKeys);

        var draws = new List<Scene3DShaderDraw>();
        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        hash.Add(request.OverrideVersion);
        bool hasAnimatedDraw = false;
        foreach (var visible in request.Items)
        {
            var item = visible.Item;
            if (request.LiveEditedItemIndices != null && request.LiveEditedItemIndices.Contains(item.Index))
            {
                continue;
            }

            if (!TryGetScene3DShaderMaterialKey(item, out int materialKey)
                || _scene3DShaderMaterialStates.GetValueOrDefault(materialKey) != Scene3DShaderAssetState.Ready)
            {
                continue;
            }

            int meshKey;
            if (_scene3DShaderUploadedAnimatedMeshes.ContainsKey(item.Index))
            {
                meshKey = AnimatedShaderMeshKey(item.Index);
            }
            else if (_scene3DShaderUploadedSessionMeshes.ContainsKey(item.MeshIndex))
            {
                meshKey = SessionShaderMeshKey(item.MeshIndex);
            }
            else if (_scene3DShaderMeshStates.GetValueOrDefault(item.MeshIndex) == Scene3DShaderAssetState.Ready)
            {
                meshKey = item.MeshIndex;
            }
            else
            {
                continue;
            }

            draws.Add(new Scene3DShaderDraw(
                item.Index,
                materialKey,
                meshKey,
                Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded),
                visible.ViewDepth));
            hash.Add(item.Index);
            hash.Add(meshKey);
            hash.Add(visible.WorldRightHanded);
            if (_scene3DShaderAnimatedMaterials.Contains(materialKey))
            {
                hasAnimatedDraw = true;
            }
        }

        bool hasDynamicMeshChanges = sessionMeshUpdates.Count > 0
            || removedSessionMeshKeys.Count > 0
            || animatedMeshUpdates.Count > 0
            || removedAnimatedMeshKeys.Count > 0;
        int signature = hash.ToHashCode();
        if (!hasAnimatedDraw && !hasDynamicMeshChanges && signature == _scene3DShaderLastSignature && !_scene3DShaderAssetsChanged)
        {
            return;
        }

        _scene3DShaderLastSignature = signature;
        _scene3DShaderAssetsChanged = false;
        if (draws.Count == 0 && !hasDynamicMeshChanges)
        {
            GLPreviewControl.SetScene3DShaderFrame(null);
            UpdateScene3DShaderStatus(0);
            return;
        }

        _scene3DShaderRendering = true;
        int generation = _scene3DShaderGeneration;
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(request.ViewRightHanded, request.ProjectionOpenGl, request.EyeRightHanded);
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        worker.InvokeAsync(renderer =>
            {
                foreach (int removedKey in removedSessionMeshKeys)
                {
                    renderer.RemoveMesh(removedKey);
                }
                foreach (int removedKey in removedAnimatedMeshKeys)
                {
                    renderer.RemoveMesh(removedKey);
                }
                foreach (var (meshKey, payload) in sessionMeshUpdates)
                {
                    renderer.AddMesh(meshKey, payload.InterleavedPosNormUv, payload.Indices);
                }
                foreach (var (meshKey, frame) in animatedMeshUpdates)
                {
                    if (frame.SourceMesh != null && frame.UnityPositions != null)
                    {
                        var (verts, inds) = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                            frame.SourceMesh,
                            frame.FirstSubMesh,
                            frame.SubMeshCount,
                            frame.UnityPositions,
                            frame.UnityNormals);
                        renderer.AddMesh(meshKey, verts, inds);
                    }
                    else
                    {
                        renderer.AddMesh(meshKey, frame.Vertices, frame.Indices);
                    }
                }

                if (draws.Count == 0)
                {
                    return (Scene3DShaderFrame?)null;
                }

                return renderer.Render(draws, view, projection, eye, request.PixelWidth, request.PixelHeight, time, CancellationToken.None);
            })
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
                    UpdateScene3DShaderStatus(task.Result?.RenderedItemIndices.Count ?? 0);
                }
                else if (task.Exception != null)
                {
                    Logger.Warning($"Scene shader view frame failed: {task.Exception.GetBaseException().Message}");
                    GLPreviewControl?.SetScene3DShaderFrame(null);
                    ViewModel.Scene3DPreview.ShaderViewStatusText = "Real shaders stopped: Direct3D 11 is not available.";
                    _scene3DShaderTimer?.Stop();
                }
            }), TaskScheduler.Default);
    }

    private static int SessionShaderMeshKey(int meshIndex) => -(meshIndex + 1);

    private static int AnimatedShaderMeshKey(int itemIndex) => -(1_000_000 + itemIndex);

    private List<(int MeshKey, Scene3DMeshGeometryPayload Payload)> CollectSessionMeshUpdates(
        IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>? desired,
        out List<int> removedKeys)
    {
        removedKeys = new List<int>();
        var updates = new List<(int, Scene3DMeshGeometryPayload)>();
        foreach (int existingMeshIndex in _scene3DShaderUploadedSessionMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingMeshIndex))
            {
                _scene3DShaderUploadedSessionMeshes.Remove(existingMeshIndex);
                removedKeys.Add(SessionShaderMeshKey(existingMeshIndex));
            }
        }

        if (desired != null)
        {
            foreach (var (meshIndex, payload) in desired)
            {
                if (payload == null || !payload.IsValid)
                {
                    continue;
                }

                if (!_scene3DShaderUploadedSessionMeshes.TryGetValue(meshIndex, out var previous) || !ReferenceEquals(previous, payload))
                {
                    _scene3DShaderUploadedSessionMeshes[meshIndex] = payload;
                    updates.Add((SessionShaderMeshKey(meshIndex), payload));
                }
            }
        }

        return updates;
    }

    private List<(int MeshKey, Scene3DAnimatedMeshFrame Frame)> CollectAnimatedMeshUpdates(
        IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? desired,
        out List<int> removedKeys)
    {
        removedKeys = new List<int>();
        var updates = new List<(int, Scene3DAnimatedMeshFrame)>();
        foreach (int existingItemIndex in _scene3DShaderUploadedAnimatedMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingItemIndex))
            {
                _scene3DShaderUploadedAnimatedMeshes.Remove(existingItemIndex);
                removedKeys.Add(AnimatedShaderMeshKey(existingItemIndex));
            }
        }

        if (desired != null)
        {
            foreach (var (itemIndex, frame) in desired)
            {
                if (frame.Vertices.Length < Scene3DMeshGeometryPayload.VertexFloatStride * 3 || frame.Indices.Length < 3)
                {
                    continue;
                }

                if (!_scene3DShaderUploadedAnimatedMeshes.TryGetValue(itemIndex, out var previous) || !ReferenceEquals(previous.Vertices, frame.Vertices))
                {
                    _scene3DShaderUploadedAnimatedMeshes[itemIndex] = frame;
                    updates.Add((AnimatedShaderMeshKey(itemIndex), frame));
                }
            }
        }

        return updates;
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
                    var (state, isAnimated) = await PrepareScene3DShaderMaterialAsync(worker, request.Snapshot, item, materialKey);
                    if (generation != _scene3DShaderGeneration)
                    {
                        return;
                    }

                    _scene3DShaderMaterialStates[materialKey] = state;
                    if (state == Scene3DShaderAssetState.Ready && isAnimated)
                    {
                        _scene3DShaderAnimatedMaterials.Add(materialKey);
                    }
                    else
                    {
                        _scene3DShaderAnimatedMaterials.Remove(materialKey);
                    }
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

    private async Task<(Scene3DShaderAssetState State, bool IsAnimated)> PrepareScene3DShaderMaterialAsync(Scene3DShaderViewWorker worker, Scene3DPreviewSnapshot snapshot, Scene3DRenderItem item, int materialKey)
    {
        try
        {
            var material = await ResolveScene3DShaderMaterialAsync(snapshot, item);
            if (material == null)
            {
                Logger.Warning($"Real shader view: material of '{item.Name}' could not be loaded.");
                return (Scene3DShaderAssetState.Unsupported, false);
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
                return (Scene3DShaderAssetState.Unsupported, false);
            }

            await worker.InvokeAsync(renderer =>
            {
                renderer.AddMaterial(materialKey, scene);
                return true;
            });
            return (Scene3DShaderAssetState.Ready, scene.IsAnimated);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Real shader unavailable for material '{item.MaterialName}': {ex.Message}");
            return (Scene3DShaderAssetState.Unsupported, false);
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
            var mesh = unique.SourceMesh;
            if (mesh == null && unique.MeshPathId != 0)
            {
                var meshItem = await ResolveScene3DAssetItemAsync(unique.MeshSourceFileName, unique.MeshPathId, ClassIDType.Mesh, unique.Name);
                mesh = meshItem == null ? null : meshItem.Asset as Mesh ?? ResolveAssetForPreview(meshItem) as Mesh;
            }

            if (mesh != null)
            {
                var (vertices, indices) = await Task.Run(() =>
                    D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, unique.FirstSubMesh, unique.SubMeshCount));
                await worker.InvokeAsync(renderer =>
                {
                    renderer.AddMesh(item.MeshIndex, vertices, indices);
                    return true;
                });
                return Scene3DShaderAssetState.Ready;
            }

            var payload = unique.PreparedGeometry;
            if (payload == null || !payload.IsValid)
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
