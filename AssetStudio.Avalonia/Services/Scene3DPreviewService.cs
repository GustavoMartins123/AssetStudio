#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed class Scene3DRenderItem
{
    public int Index { get; init; }
    public string Name { get; init; } = string.Empty;
    public string HierarchyPath { get; init; } = string.Empty;
    public int Layer { get; init; }
    public string LayerName { get; init; } = "Default";
    public bool IsActive { get; init; } = true;
    public bool IsCollider { get; init; }
    public ColliderKind? ColliderKind { get; init; }
    public bool IsTrigger { get; init; }
    public Mesh? SourceMesh { get; init; }
    public ColliderMeshGeometry? ColliderGeometry { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public System.Numerics.Vector3 WorldMin { get; init; }
    public System.Numerics.Vector3 WorldMax { get; init; }
    public System.Numerics.Vector4 Tint { get; init; } = System.Numerics.Vector4.One;
    public long GameObjectPathId { get; init; }
    public string SourceFileName { get; init; } = string.Empty;
}

public sealed record SceneLayerSummary(int Layer, string Name, int ItemCount);

public sealed class Scene3DPreviewSnapshot
{
    public string SceneTitle { get; init; } = string.Empty;
    public IReadOnlyList<Scene3DRenderItem> Items { get; init; } = Array.Empty<Scene3DRenderItem>();
    public IReadOnlyList<SceneLayerSummary> Layers { get; init; } = Array.Empty<SceneLayerSummary>();
    public System.Numerics.Vector3 BoundsMin { get; init; }
    public System.Numerics.Vector3 BoundsMax { get; init; }
    public int RendererItemCount { get; init; }
    public int ColliderItemCount { get; init; }
}

/// <summary>
/// 6-plane view frustum extracted from a row-vector ViewProjection matrix (Gribb-Hartmann method),
/// supporting exact AABB intersection testing for whole-scene 3D preview culling.
/// </summary>
public readonly struct ViewFrustum
{
    private readonly System.Numerics.Vector4 _left;
    private readonly System.Numerics.Vector4 _right;
    private readonly System.Numerics.Vector4 _bottom;
    private readonly System.Numerics.Vector4 _top;
    private readonly System.Numerics.Vector4 _near;
    private readonly System.Numerics.Vector4 _far;

    private ViewFrustum(
        System.Numerics.Vector4 left,
        System.Numerics.Vector4 right,
        System.Numerics.Vector4 bottom,
        System.Numerics.Vector4 top,
        System.Numerics.Vector4 near,
        System.Numerics.Vector4 far)
    {
        _left = left;
        _right = right;
        _bottom = bottom;
        _top = top;
        _near = near;
        _far = far;
    }

    public static ViewFrustum FromViewProjection(Matrix4x4 vp)
    {
        // Row-vector convention: clip = v * VP, so clip.x = dot(v, col0), clip.w = dot(v, col3).
        var col0 = new System.Numerics.Vector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var col1 = new System.Numerics.Vector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var col2 = new System.Numerics.Vector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var col3 = new System.Numerics.Vector4(vp.M14, vp.M24, vp.M34, vp.M44);

        return new ViewFrustum(
            left: NormalizePlane(col3 + col0),
            right: NormalizePlane(col3 - col0),
            bottom: NormalizePlane(col3 + col1),
            top: NormalizePlane(col3 - col1),
            near: NormalizePlane(col3 + col2),
            far: NormalizePlane(col3 - col2));
    }

    public bool IntersectsAabb(System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        return PlaneAcceptsAabb(_left, min, max)
            && PlaneAcceptsAabb(_right, min, max)
            && PlaneAcceptsAabb(_bottom, min, max)
            && PlaneAcceptsAabb(_top, min, max)
            && PlaneAcceptsAabb(_near, min, max)
            && PlaneAcceptsAabb(_far, min, max);
    }

    private static System.Numerics.Vector4 NormalizePlane(System.Numerics.Vector4 plane)
    {
        float len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-6f ? plane / len : plane;
    }

    private static bool PlaneAcceptsAabb(System.Numerics.Vector4 plane, System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        // Positive vertex (p-vertex) along plane normal
        float px = plane.X >= 0f ? max.X : min.X;
        float py = plane.Y >= 0f ? max.Y : min.Y;
        float pz = plane.Z >= 0f ? max.Z : min.Z;
        return plane.X * px + plane.Y * py + plane.Z * pz + plane.W >= 0f;
    }
}

/// <summary>
/// 6-DoF first-person free-fly camera state (WASD/QE movement + mouse-look yaw/pitch)
/// for exploring entire 3D scenes cleanly in pure managed code.
/// </summary>
public sealed class FreeFlyCameraState
{
    public const float MaxPitchRadians = 1.553343f; // ~89 degrees

    public System.Numerics.Vector3 Position { get; set; } = new(0f, 3f, 8f);
    public float YawRadians { get; set; } = MathF.PI; // looking towards -Z
    public float PitchRadians { get; set; } = -0.25f;
    public float FovDegrees { get; set; } = 60f;
    public float NearPlane { get; set; } = 0.05f;
    public float FarPlane { get; set; } = 5000f;
    public float MoveSpeed { get; set; } = 8f;
    public float LookSensitivity { get; set; } = 0.005f;

    public System.Numerics.Vector3 Forward
    {
        get
        {
            float cosPitch = MathF.Cos(PitchRadians);
            return System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(
                MathF.Sin(YawRadians) * cosPitch,
                MathF.Sin(PitchRadians),
                MathF.Cos(YawRadians) * cosPitch));
        }
    }

    public System.Numerics.Vector3 Right
    {
        get
        {
            var r = System.Numerics.Vector3.Cross(Forward, System.Numerics.Vector3.UnitY);
            return r.LengthSquared() > 1e-6f ? System.Numerics.Vector3.Normalize(r) : System.Numerics.Vector3.UnitX;
        }
    }

    public System.Numerics.Vector3 Up => System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(Right, Forward));

    public void Move(float forwardInput, float rightInput, float upInput, float deltaSeconds, float speedMultiplier = 1f)
    {
        if (deltaSeconds <= 0f) return;
        float step = MoveSpeed * Math.Max(0.1f, speedMultiplier) * deltaSeconds;
        var delta = Forward * forwardInput + Right * rightInput + System.Numerics.Vector3.UnitY * upInput;
        if (delta.LengthSquared() > 1e-6f)
        {
            Position += System.Numerics.Vector3.Normalize(delta) * step;
        }
    }

    public void RotateLook(float deltaYawRadians, float deltaPitchRadians)
    {
        YawRadians += deltaYawRadians;
        PitchRadians = Math.Clamp(PitchRadians + deltaPitchRadians, -MaxPitchRadians, MaxPitchRadians);
    }

    public void FocusBounds(System.Numerics.Vector3 min, System.Numerics.Vector3 max)
    {
        var center = (min + max) * 0.5f;
        var size = max - min;
        float radius = MathF.Max(1f, size.Length() * 0.5f);
        var offset = new System.Numerics.Vector3(radius * 0.9f, radius * 0.65f, radius * 1.4f);
        Position = center + offset;

        var dir = System.Numerics.Vector3.Normalize(center - Position);
        YawRadians = MathF.Atan2(dir.X, dir.Z);
        PitchRadians = Math.Clamp(MathF.Asin(Math.Clamp(dir.Y, -0.99f, 0.99f)), -MaxPitchRadians, MaxPitchRadians);

        NearPlane = Math.Clamp(radius * 0.002f, 0.02f, 2f);
        FarPlane = Math.Max(200f, radius * 25f);
        MoveSpeed = Math.Clamp(radius * 0.6f, 1f, 100f);
    }

    public Matrix4x4 ComputeViewMatrix()
        => Matrix4x4.CreateLookAt(Position, Position + Forward, System.Numerics.Vector3.UnitY);

    public Matrix4x4 ComputeProjectionMatrix(float aspectRatio)
    {
        float safeAspect = float.IsFinite(aspectRatio) && aspectRatio > 0.01f ? aspectRatio : 16f / 9f;
        float fovRad = Math.Clamp(FovDegrees, 20f, 120f) * (MathF.PI / 180f);
        return Matrix4x4.CreatePerspectiveFieldOfView(fovRad, safeAspect, Math.Max(0.01f, NearPlane), Math.Max(NearPlane + 1f, FarPlane));
    }

    public Matrix4x4 ComputeViewProjectionMatrix(float aspectRatio)
        => ComputeViewMatrix() * ComputeProjectionMatrix(aspectRatio);
}

public sealed record Scene3DFilterOptions(
    bool ShowRenderers,
    bool ShowColliders,
    bool ShowTriggers,
    bool ShowInactiveObjects,
    bool EnableFrustumCulling,
    IReadOnlySet<int>? VisibleLayers);

public sealed record Scene3DVisibilityResult(
    IReadOnlyList<Scene3DRenderItem> VisibleItems,
    int CulledByFrustumCount,
    int CulledByFilterCount);

/// <summary>
/// Builds a full-scene 3D preview graph (mesh renderers, skinned mesh renderers, and Box/Sphere/Capsule/Mesh colliders)
/// with accurate world transforms, Unity layer metadata, and pure frustum/filter culling evaluation.
/// </summary>
public static class Scene3DSceneBuilder
{
    public static string GetUnityLayerName(int layer) => layer switch
    {
        0 => "Default",
        1 => "TransparentFX",
        2 => "Ignore Raycast",
        4 => "Water",
        5 => "UI",
        _ => $"Layer {layer}"
    };

    public static Scene3DPreviewSnapshot BuildFromSerializedFiles(
        IReadOnlyList<SerializedFile> files,
        string? sceneTitle = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var gameObjects = files
            .SelectMany(static f => f.Objects.OfType<GameObject>())
            .ToList();
        string title = !string.IsNullOrWhiteSpace(sceneTitle)
            ? sceneTitle!
            : (files.Count == 1 ? files[0].fileName : $"Scene ({files.Count} files)");
        return BuildFromGameObjects(gameObjects, title);
    }

    public static Scene3DPreviewSnapshot BuildFromRootGameObjects(
        IReadOnlyList<GameObject> roots,
        string? sceneTitle = null,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var collected = new List<GameObject>();
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObject>();

        for (int i = roots.Count - 1; i >= 0; i--)
        {
            var r = roots[i];
            if (r != null && visited.Add(r))
            {
                stack.Push(r);
            }
        }

        while (stack.Count > 0)
        {
            var go = stack.Pop();
            collected.Add(go);

            var transform = ResolveTransform(go);
            if (transform?.m_Children == null) continue;
            for (int c = transform.m_Children.Length - 1; c >= 0; c--)
            {
                if (transform.m_Children[c].TryGet(out var childTr)
                    && childTr?.m_GameObject != null
                    && childTr.m_GameObject.TryGet(out var childGo)
                    && childGo != null
                    && visited.Add(childGo))
                {
                    stack.Push(childGo);
                }
            }
        }

        return BuildFromGameObjects(collected, sceneTitle, meshResolver, colliderMeshResolver);
    }

    public static Scene3DPreviewSnapshot BuildFromGameObjects(
        IReadOnlyList<GameObject> gameObjects,
        string? sceneTitle = null,
        Func<Renderer, Mesh?>? meshResolver = null,
        Func<PPtr<Mesh>, Mesh?>? colliderMeshResolver = null)
    {
        ArgumentNullException.ThrowIfNull(gameObjects);
        var items = new List<Scene3DRenderItem>();
        var worldMatrixCache = new Dictionary<Transform, Matrix4x4>(ReferenceEqualityComparer.Instance);
        var hierarchyPathCache = new Dictionary<Transform, string>(ReferenceEqualityComparer.Instance);

        System.Numerics.Vector3 sceneMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        System.Numerics.Vector3 sceneMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool hasBounds = false;
        int rendererCount = 0;
        int colliderCount = 0;

        foreach (var go in gameObjects)
        {
            if (go == null) continue;

            Transform? transform = ResolveTransform(go);
            Matrix4x4 world = transform != null ? ResolveWorldMatrix(transform, worldMatrixCache) : Matrix4x4.Identity;
            string path = transform != null ? ResolveHierarchyPath(transform, hierarchyPathCache) : (go.m_Name ?? "GameObject");
            int layer = Math.Clamp(go.m_Layer, 0, 31);
            string layerName = GetUnityLayerName(layer);
            bool active = go.m_IsActive;
            string sourceFile = go.assetsFile?.fileName ?? string.Empty;

            Mesh? resolvedMesh = null;
            if (meshResolver != null)
            {
                if (go.m_MeshRenderer != null)
                {
                    resolvedMesh = meshResolver(go.m_MeshRenderer);
                }
                if (resolvedMesh == null && go.m_SkinnedMeshRenderer != null)
                {
                    resolvedMesh = meshResolver(go.m_SkinnedMeshRenderer);
                }
                if (resolvedMesh == null && go.m_Components != null)
                {
                    foreach (var compPtr in go.m_Components)
                    {
                        if (compPtr.TryGet(out var comp) && comp is Renderer r)
                        {
                            resolvedMesh = meshResolver(r);
                            if (resolvedMesh != null) break;
                        }
                    }
                }
            }

            if (resolvedMesh == null)
            {
                if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var filterMesh))
                {
                    resolvedMesh = filterMesh;
                }
                else if (go.m_SkinnedMeshRenderer != null && go.m_SkinnedMeshRenderer.m_Mesh.TryGet(out var skinnedMesh))
                {
                    resolvedMesh = skinnedMesh;
                }
                else if (go.m_Components != null)
                {
                    foreach (var compPtr in go.m_Components)
                    {
                        if (!compPtr.TryGet(out var comp)) continue;
                        if (comp is MeshFilter mf && mf.m_Mesh.TryGet(out var mfMesh))
                        {
                            resolvedMesh = mfMesh;
                            break;
                        }
                        if (comp is SkinnedMeshRenderer smr && smr.m_Mesh.TryGet(out var smrMesh))
                        {
                            resolvedMesh = smrMesh;
                            break;
                        }
                    }
                }
            }

            if (resolvedMesh != null)
            {
                resolvedMesh.EnsureProcessed();
                if (resolvedMesh.m_VertexCount > 0 && resolvedMesh.m_Vertices is { Length: >= 3 })
                {
                    ComputeWorldBoundsFromMesh(resolvedMesh.m_Vertices, resolvedMesh.m_VertexCount, world, out var wMin, out var wMax);
                    items.Add(new Scene3DRenderItem
                    {
                        Index = items.Count,
                        Name = string.IsNullOrWhiteSpace(go.m_Name) ? resolvedMesh.m_Name : go.m_Name,
                        HierarchyPath = path,
                        Layer = layer,
                        LayerName = layerName,
                        IsActive = active,
                        IsCollider = false,
                        SourceMesh = resolvedMesh,
                        WorldMatrix = world,
                        WorldMin = wMin,
                        WorldMax = wMax,
                        Tint = active ? System.Numerics.Vector4.One : new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 0.55f),
                        GameObjectPathId = go.m_PathID,
                        SourceFileName = sourceFile
                    });
                    ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                    rendererCount++;
                }
            }

            // Collect physics colliders attached to this GameObject
            if (go.m_Components != null)
            foreach (var compPtr in go.m_Components)
            {
                if (!compPtr.TryGet(out var comp)) continue;
                if (comp.type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider))
                {
                    continue;
                }

                var colGeom = ColliderMeshConverter.TryBuildColliderMesh(comp, go.m_Name ?? string.Empty, meshResolver: colliderMeshResolver);
                if (colGeom == null || colGeom.Positions.Length == 0 || colGeom.TriangleIndices.Length < 3)
                {
                    continue;
                }

                ComputeWorldBoundsFromPoints(colGeom.Positions, world, out var cMin, out var cMax);
                var colTint = colGeom.IsTrigger
                    ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f) // amber trigger
                    : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f); // green solid collider

                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    Name = $"{(string.IsNullOrWhiteSpace(go.m_Name) ? "Collider" : go.m_Name)} [{colGeom.ColliderKind}]",
                    HierarchyPath = path,
                    Layer = layer,
                    LayerName = layerName,
                    IsActive = active,
                    IsCollider = true,
                    ColliderKind = colGeom.ColliderKind,
                    IsTrigger = colGeom.IsTrigger,
                    ColliderGeometry = colGeom,
                    WorldMatrix = world,
                    WorldMin = cMin,
                    WorldMax = cMax,
                    Tint = colTint,
                    GameObjectPathId = go.m_PathID,
                    SourceFileName = sourceFile
                });
                ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
                colliderCount++;
            }
        }

        if (!hasBounds)
        {
            sceneMin = new System.Numerics.Vector3(-1f, -1f, -1f);
            sceneMax = new System.Numerics.Vector3(1f, 1f, 1f);
        }

        var layers = items
            .GroupBy(static i => i.Layer)
            .OrderBy(static g => g.Key)
            .Select(static g => new SceneLayerSummary(g.Key, GetUnityLayerName(g.Key), g.Count()))
            .ToList();

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(sceneTitle) ? "Scene 3D Preview" : sceneTitle!,
            Items = items,
            Layers = layers,
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount
        };
    }

    public static Scene3DVisibilityResult EvaluateVisibility(
        IReadOnlyList<Scene3DRenderItem> items,
        Scene3DFilterOptions filters,
        ViewFrustum? frustum)
    {
        var visible = new List<Scene3DRenderItem>(items.Count);
        int culledFilter = 0;
        int culledFrustum = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!PassesFilter(item, filters))
            {
                culledFilter++;
                continue;
            }

            if (filters.EnableFrustumCulling && frustum.HasValue && !frustum.Value.IntersectsAabb(item.WorldMin, item.WorldMax))
            {
                culledFrustum++;
                continue;
            }

            visible.Add(item);
        }

        return new Scene3DVisibilityResult(visible, culledFrustum, culledFilter);
    }

    public static bool PassesFilter(Scene3DRenderItem item, Scene3DFilterOptions filters)
    {
        if (!item.IsActive && !filters.ShowInactiveObjects) return false;
        if (item.IsCollider)
        {
            if (!filters.ShowColliders) return false;
            if (item.IsTrigger && !filters.ShowTriggers) return false;
        }
        else if (!filters.ShowRenderers)
        {
            return false;
        }

        if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
        {
            return false;
        }

        return true;
    }

    private static Transform? ResolveTransform(GameObject go)
    {
        if (go.m_Transform != null) return go.m_Transform;
        foreach (var compPtr in go.m_Components)
        {
            if (compPtr.TryGet(out var comp) && comp is Transform tr)
            {
                return tr;
            }
        }
        return null;
    }

    private static Matrix4x4 ResolveWorldMatrix(Transform tr, Dictionary<Transform, Matrix4x4> cache)
        => ResolveWorldMatrixCore(tr, cache, new HashSet<Transform>(ReferenceEqualityComparer.Instance));

    private static Matrix4x4 ResolveWorldMatrixCore(Transform tr, Dictionary<Transform, Matrix4x4> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        if (!visiting.Add(tr)) return Matrix4x4.Identity;

        var local = BuildLocalMatrix(tr);
        Matrix4x4 world = local;
        if (tr.m_Father != null && tr.m_Father.TryGet(out var parent) && parent != null)
        {
            world = local * ResolveWorldMatrixCore(parent, cache, visiting);
        }

        visiting.Remove(tr);
        cache[tr] = world;
        return world;
    }

    private static Matrix4x4 BuildLocalMatrix(Transform tr)
    {
        var s = Matrix4x4.CreateScale(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z);
        var q = new System.Numerics.Quaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
        if (q.LengthSquared() < 1e-8f) q = System.Numerics.Quaternion.Identity;
        else q = System.Numerics.Quaternion.Normalize(q);
        var r = Matrix4x4.CreateFromQuaternion(q);
        var t = Matrix4x4.CreateTranslation(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
        return s * r * t;
    }

    private static string ResolveHierarchyPath(Transform tr, Dictionary<Transform, string> cache)
        => ResolveHierarchyPathCore(tr, cache, new HashSet<Transform>(ReferenceEqualityComparer.Instance));

    private static string ResolveHierarchyPathCore(Transform tr, Dictionary<Transform, string> cache, HashSet<Transform> visiting)
    {
        if (cache.TryGetValue(tr, out var cached)) return cached;
        if (!visiting.Add(tr)) return string.Empty;

        string selfName = tr.m_GameObject != null && tr.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go?.m_Name)
            ? go!.m_Name
            : $"Transform_{tr.m_PathID}";
        string full = selfName;
        if (tr.m_Father != null && tr.m_Father.TryGet(out var parent) && parent != null)
        {
            string parentPath = ResolveHierarchyPathCore(parent, cache, visiting);
            if (!string.IsNullOrEmpty(parentPath)) full = $"{parentPath}/{selfName}";
        }

        visiting.Remove(tr);
        cache[tr] = full;
        return full;
    }

    private static void ComputeWorldBoundsFromMesh(float[] vertices, int vertexCount, Matrix4x4 world, out System.Numerics.Vector3 min, out System.Numerics.Vector3 max)
    {
        min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        int count = Math.Min(vertexCount, vertices.Length / 3);
        for (int i = 0; i < count; i++)
        {
            var local = new System.Numerics.Vector3(vertices[i * 3 + 0], vertices[i * 3 + 1], vertices[i * 3 + 2]);
            var wp = System.Numerics.Vector3.Transform(local, world);
            if (!float.IsFinite(wp.X) || !float.IsFinite(wp.Y) || !float.IsFinite(wp.Z)) continue;
            min = System.Numerics.Vector3.Min(min, wp);
            max = System.Numerics.Vector3.Max(max, wp);
        }
        if (float.IsInfinity(min.X))
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
        }
    }

    private static void ComputeWorldBoundsFromPoints(AssetStudio.Vector3[] points, Matrix4x4 world, out System.Numerics.Vector3 min, out System.Numerics.Vector3 max)
    {
        min = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        max = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        for (int i = 0; i < points.Length; i++)
        {
            var wp = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(points[i].X, points[i].Y, points[i].Z), world);
            if (!float.IsFinite(wp.X) || !float.IsFinite(wp.Y) || !float.IsFinite(wp.Z)) continue;
            min = System.Numerics.Vector3.Min(min, wp);
            max = System.Numerics.Vector3.Max(max, wp);
        }
        if (float.IsInfinity(min.X))
        {
            min = System.Numerics.Vector3.Zero;
            max = System.Numerics.Vector3.Zero;
        }
    }

    private static void ExpandSceneBounds(
        System.Numerics.Vector3 itemMin,
        System.Numerics.Vector3 itemMax,
        ref System.Numerics.Vector3 sceneMin,
        ref System.Numerics.Vector3 sceneMax,
        ref bool hasBounds)
    {
        if (!hasBounds)
        {
            sceneMin = itemMin;
            sceneMax = itemMax;
            hasBounds = true;
        }
        else
        {
            sceneMin = System.Numerics.Vector3.Min(sceneMin, itemMin);
            sceneMax = System.Numerics.Vector3.Max(sceneMax, itemMax);
        }
    }
}
