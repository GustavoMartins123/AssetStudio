#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaColor = Avalonia.Media.Color;
using AvaloniaHorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using AvaloniaVerticalAlignment = Avalonia.Layout.VerticalAlignment;

using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;
using NumMat4 = System.Numerics.Matrix4x4;

namespace AssetStudio.Avalonia;

public readonly record struct Scene3DOverlayLine(
    NumVec3 Start,
    NumVec3 End,
    NumVec4 Color);

public readonly record struct Scene3DOverlayTriangle(
    NumVec3 A,
    NumVec3 B,
    NumVec3 C,
    NumVec4 Color,
    float Metallic = 0f,
    float Roughness = 0.75f);

public sealed class Scene3DOverlaySnapshot
{
    internal Scene3DOverlaySnapshot(
        NumMat4 viewProjection,
        NumVec3 cameraPosition,
        IReadOnlyList<Scene3DOverlayLine> lines,
        IReadOnlyList<Scene3DOverlayTriangle> triangles,
        bool includesWalkAvatar)
    {
        ViewProjection = viewProjection;
        CameraPosition = cameraPosition;
        Lines = lines;
        Triangles = triangles;
        IncludesWalkAvatar = includesWalkAvatar;
    }

    public NumMat4 ViewProjection { get; }
    public NumVec3 CameraPosition { get; }
    public IReadOnlyList<Scene3DOverlayLine> Lines { get; }
    public IReadOnlyList<Scene3DOverlayTriangle> Triangles { get; }
    public bool IncludesWalkAvatar { get; }
    public bool IsEmpty => Lines.Count == 0 && Triangles.Count == 0;
}

public partial class MeshPreviewControl
{
    private readonly List<Scene3DOverlayLine> sceneNativeOverlayLines = new(256);
    private readonly List<Scene3DOverlayTriangle> sceneNativeOverlayTriangles = new(512);
    private Scene3DOverlayControl? sceneNativeOverlayControl;

    internal Control CreateSceneOverlayControl()
        => sceneNativeOverlayControl ??= new Scene3DOverlayControl(this);

    internal bool HasActiveSceneOverlayContent()
    {
        var snapshot = activeSceneSnapshot;
        var vm = activeSceneViewModel;
        if (snapshot == null || vm == null || !isScene3DMode)
        {
            return false;
        }

        if (ResolveEffectiveSpatialOverlayFlags(vm) != Scene3DSpatialOverlayFlags.None)
        {
            return true;
        }

        if ((uint)scene3DSelectedItemIndex < (uint)snapshot.Items.Count)
        {
            return true;
        }

        if (IsTransformGizmoActive)
        {
            return true;
        }

        if (IsWalkModeActive && sceneWalkController.IsThirdPerson && !UsesNativeWalkAvatar)
        {
            return true;
        }

        return false;
    }

    internal void InvalidateSceneOverlay()
    {
        if (sceneNativeOverlayControl != null && HasActiveSceneOverlayContent())
        {
            sceneNativeOverlayControl.InvalidateVisual();
        }
    }

    internal void ForceInvalidateSceneOverlay()
        => sceneNativeOverlayControl?.InvalidateVisual();

    internal Scene3DOverlaySnapshot CaptureScene3DOverlaySnapshot(
        NumMat4 viewProjection,
        NumVec3 cameraPosition)
    {
        bool includesWalkAvatar = PopulateScene3DOverlayScratch(cameraPosition);
        return new Scene3DOverlaySnapshot(
            viewProjection,
            cameraPosition,
            sceneNativeOverlayLines.Count == 0 ? Array.Empty<Scene3DOverlayLine>() : sceneNativeOverlayLines.ToArray(),
            sceneNativeOverlayTriangles.Count == 0 ? Array.Empty<Scene3DOverlayTriangle>() : sceneNativeOverlayTriangles.ToArray(),
            includesWalkAvatar);
    }

    private bool PopulateScene3DOverlayScratch(NumVec3 cameraPosition)
    {
        sceneNativeOverlayLines.Clear();
        sceneNativeOverlayTriangles.Clear();

        var snapshot = activeSceneSnapshot;
        var vm = activeSceneViewModel;
        if (snapshot == null || vm == null || !isScene3DMode)
        {
            return false;
        }

        EnsureNativeSpatialOverlayData(snapshot, vm);
        AppendNativeSpatialOverlayLines();
        AppendNativeSelection(snapshot);
        AppendNativeGizmo(cameraPosition);
        return AppendNativeWalkAvatar();
    }

    private void EnsureNativeSpatialOverlayData(
        Scene3DPreviewSnapshot snapshot,
        Scene3DPreviewViewModel vm)
    {
        var flags = ResolveEffectiveSpatialOverlayFlags(vm);
        if (flags == Scene3DSpatialOverlayFlags.None)
        {
            return;
        }

        if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0)
        {
            EnsureWalkColliderIndexIfNeeded(snapshot, vm, allowAsync: true);
        }

        bool needsBuild = sceneSpatialOverlayBuffer == null
            || sceneSpatialOverlayDirty
            || sceneSpatialOverlayBuiltFlags != flags
            || !ReferenceEquals(sceneSpatialOverlayBuiltSnapshot, snapshot)
            || sceneSpatialOverlayBuiltTriggers != vm.ShowTriggers
            || sceneSpatialOverlayBuiltInactive != vm.ShowInactiveObjects
            || sceneSpatialOverlayBuiltLayerMask != vm.VisibleLayerMask
            || sceneSpatialOverlayBuiltRejectAllLayers != vm.HasAllLayersHidden;
        if (!needsBuild)
        {
            return;
        }

        sceneSpatialOverlayBuffer ??= new Scene3DSpatialOverlayBuffer();
        sceneSpatialOverlayBuffer.Build(
            flags,
            snapshot,
            sceneColliderIndex,
            includeTriggerColliders: vm.ShowTriggers,
            includeInactiveColliders: vm.ShowInactiveObjects,
            visibleLayerMask: vm.VisibleLayerMask,
            rejectAllLayers: vm.HasAllLayersHidden);
        sceneSpatialOverlayBuiltFlags = flags;
        sceneSpatialOverlayBuiltSnapshot = snapshot;
        sceneSpatialOverlayBuiltTriggers = vm.ShowTriggers;
        sceneSpatialOverlayBuiltInactive = vm.ShowInactiveObjects;
        sceneSpatialOverlayBuiltLayerMask = vm.VisibleLayerMask;
        sceneSpatialOverlayBuiltRejectAllLayers = vm.HasAllLayersHidden;
        sceneSpatialOverlayDirty = false;
    }

    private void AppendNativeSpatialOverlayLines()
    {
        var buffer = sceneSpatialOverlayBuffer;
        if (buffer == null || buffer.IsEmpty)
        {
            return;
        }

        var data = buffer.VertexData;
        for (int i = 0; i + Scene3DSpatialOverlayBuffer.FloatsPerSegment <= data.Length; i += Scene3DSpatialOverlayBuffer.FloatsPerSegment)
        {
            var color = new NumVec4(data[i + 3], data[i + 4], data[i + 5], 0.92f);
            sceneNativeOverlayLines.Add(new Scene3DOverlayLine(
                new NumVec3(data[i], data[i + 1], data[i + 2]),
                new NumVec3(data[i + 6], data[i + 7], data[i + 8]),
                color));
        }
    }

    private void AppendNativeSelection(Scene3DPreviewSnapshot snapshot)
    {
        if ((uint)scene3DSelectedItemIndex >= (uint)snapshot.Items.Count)
        {
            return;
        }

        var item = snapshot.Items[scene3DSelectedItemIndex];
        Scene3DLiveTransformOverride? transformOverride = null;
        lock (scene3DUploadLock)
        {
            var overrides = EffectiveSceneTransformOverridesLocked();
            if (overrides.Length > 0)
            {
                transformOverride = FindTransformOverrideForItem(item, overrides);
            }
        }

        ComputeEffectiveWorldBounds(
            item,
            snapshot,
            transformOverride,
            out _,
            out var min,
            out var max,
            out _);
        var pad = NumVec3.Max(new NumVec3(0.01f), (max - min) * 0.01f);
        min -= pad;
        max += pad;
        var color = new NumVec4(1f, 0.84f, 0.18f, 0.95f);

        AddNativeLine(min, new NumVec3(max.X, min.Y, min.Z), color);
        AddNativeLine(new NumVec3(max.X, min.Y, min.Z), new NumVec3(max.X, min.Y, max.Z), color);
        AddNativeLine(new NumVec3(max.X, min.Y, max.Z), new NumVec3(min.X, min.Y, max.Z), color);
        AddNativeLine(new NumVec3(min.X, min.Y, max.Z), min, color);
        AddNativeLine(new NumVec3(min.X, max.Y, min.Z), new NumVec3(max.X, max.Y, min.Z), color);
        AddNativeLine(new NumVec3(max.X, max.Y, min.Z), new NumVec3(max.X, max.Y, max.Z), color);
        AddNativeLine(new NumVec3(max.X, max.Y, max.Z), new NumVec3(min.X, max.Y, max.Z), color);
        AddNativeLine(new NumVec3(min.X, max.Y, max.Z), new NumVec3(min.X, max.Y, min.Z), color);
        AddNativeLine(min, new NumVec3(min.X, max.Y, min.Z), color);
        AddNativeLine(new NumVec3(max.X, min.Y, min.Z), new NumVec3(max.X, max.Y, min.Z), color);
        AddNativeLine(new NumVec3(max.X, min.Y, max.Z), max, color);
        AddNativeLine(new NumVec3(min.X, min.Y, max.Z), new NumVec3(min.X, max.Y, max.Z), color);
    }

    private void AppendNativeGizmo(NumVec3 cameraPosition)
    {
        if (!IsTransformGizmoActive)
        {
            return;
        }

        Scene3DGizmoMath.ComputeGizmoBasisRH(
            scene3DGizmoWorldMatrixRH,
            scene3DGizmoSpace,
            scene3DGizmoMode,
            out var pivot,
            out var axisX,
            out var axisY,
            out var axisZ);
        float scale = Scene3DGizmoMath.ComputeGizmoWorldScale(pivot, cameraPosition);
        var active = scene3DGizmoDragAxis != Scene3DGizmoAxis.None
            ? scene3DGizmoDragAxis
            : scene3DGizmoHoveredAxis;
        var colorX = active == Scene3DGizmoAxis.X ? new NumVec3(1f, 0.92f, 0.18f) : new NumVec3(0.95f, 0.24f, 0.24f);
        var colorY = active == Scene3DGizmoAxis.Y ? new NumVec3(1f, 0.92f, 0.18f) : new NumVec3(0.24f, 0.88f, 0.32f);
        var colorZ = active == Scene3DGizmoAxis.Z ? new NumVec3(1f, 0.92f, 0.18f) : new NumVec3(0.24f, 0.58f, 0.98f);
        var colorCenter = active == Scene3DGizmoAxis.Uniform ? new NumVec3(1f, 0.92f, 0.18f) : new NumVec3(0.94f, 0.96f, 0.98f);

        var vertices = sceneGizmoVertScratch;
        vertices.Clear();
        if (scene3DGizmoMode == Scene3DGizmoMode.Translate)
        {
            AppendGizmoCube(vertices, pivot, axisX, axisY, axisZ, scale * 0.0655f, colorCenter);
            AppendGizmoArrow(vertices, pivot, axisX, axisY, axisZ, scale, active == Scene3DGizmoAxis.X, colorX);
            AppendGizmoArrow(vertices, pivot, axisY, axisZ, axisX, scale, active == Scene3DGizmoAxis.Y, colorY);
            AppendGizmoArrow(vertices, pivot, axisZ, axisX, axisY, scale, active == Scene3DGizmoAxis.Z, colorZ);
        }
        else if (scene3DGizmoMode == Scene3DGizmoMode.Rotate)
        {
            AppendGizmoCube(vertices, pivot, axisX, axisY, axisZ, scale * 0.0555f, colorCenter);
            AppendGizmoRing(vertices, pivot, axisX, axisY, axisZ, scale * 0.95f, scale * (active == Scene3DGizmoAxis.X ? 0.036f : 0.022f), colorX);
            AppendGizmoRing(vertices, pivot, axisY, axisZ, axisX, scale * 0.95f, scale * (active == Scene3DGizmoAxis.Y ? 0.036f : 0.022f), colorY);
            AppendGizmoRing(vertices, pivot, axisZ, axisX, axisY, scale * 0.95f, scale * (active == Scene3DGizmoAxis.Z ? 0.036f : 0.022f), colorZ);
        }
        else
        {
            AppendGizmoCube(vertices, pivot, axisX, axisY, axisZ, scale * (active == Scene3DGizmoAxis.Uniform ? 0.125f : 0.095f), colorCenter);
            AppendGizmoScaleHandle(vertices, pivot, axisX, axisY, axisZ, scale, active == Scene3DGizmoAxis.X, colorX);
            AppendGizmoScaleHandle(vertices, pivot, axisY, axisZ, axisX, scale, active == Scene3DGizmoAxis.Y, colorY);
            AppendGizmoScaleHandle(vertices, pivot, axisZ, axisX, axisY, scale, active == Scene3DGizmoAxis.Z, colorZ);
        }

        for (int i = 0; i + 20 < vertices.Count; i += 27)
        {
            sceneNativeOverlayTriangles.Add(new Scene3DOverlayTriangle(
                new NumVec3(vertices[i], vertices[i + 1], vertices[i + 2]),
                new NumVec3(vertices[i + 9], vertices[i + 10], vertices[i + 11]),
                new NumVec3(vertices[i + 18], vertices[i + 19], vertices[i + 20]),
                new NumVec4(vertices[i + 6], vertices[i + 7], vertices[i + 8], 0.96f)));
        }
    }

    private bool AppendNativeWalkAvatar()
    {
        if (!IsWalkModeActive
            || !sceneWalkController.IsThirdPerson
            || !NativeScenePresentationActive
            || UsesNativeWalkAvatar)
        {
            return false;
        }

        // Full rigged WalkAvatar renders on GPU (D3D11/D3D12/Vulkan/OpenGL). On the 2D overlay
        // fallback path only, render the lightweight procedural capsule proxy rather than
        // CPU-skinning a high-poly rigged mesh on the Avalonia UI thread.
        var visual = sceneWalkController.AvatarVisual;
        if (visual == null)
        {
            return false;
        }

        visual.EnsureDimensions(sceneWalkController.Config.SafeRadius(), sceneWalkController.Config.SafeHeight());
        var vertices = visual.InterleavedPositionsAndNormals;
        var indices = visual.TriangleIndices;
        if (vertices.IsEmpty || indices.IsEmpty)
        {
            return false;
        }

        var world = sceneWalkController.ComputeAvatarWorldMatrix();
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int ia = indices[i] * 6;
            int ib = indices[i + 1] * 6;
            int ic = indices[i + 2] * 6;
            if ((uint)(ic + 2) >= (uint)vertices.Length)
            {
                break;
            }

            var a = NumVec3.Transform(new NumVec3(vertices[ia], vertices[ia + 1], vertices[ia + 2]), world);
            var b = NumVec3.Transform(new NumVec3(vertices[ib], vertices[ib + 1], vertices[ib + 2]), world);
            var c = NumVec3.Transform(new NumVec3(vertices[ic], vertices[ic + 1], vertices[ic + 2]), world);
            sceneNativeOverlayTriangles.Add(new Scene3DOverlayTriangle(a, b, c, new NumVec4(0.28f, 0.78f, 0.96f, 0.92f)));
        }

        return true;
    }

    private void AddNativeLine(NumVec3 start, NumVec3 end, NumVec4 color)
        => sceneNativeOverlayLines.Add(new Scene3DOverlayLine(start, end, color));

    private sealed class Scene3DOverlayControl : Control
    {
        private readonly MeshPreviewControl owner;
        private readonly List<ProjectedOverlayTriangle> projectedTriangles = new(1024);
        private readonly Dictionary<uint, IImmutableBrush> frameBrushes = new(64);
        private readonly Dictionary<uint, IPen> framePens = new(32);
        private readonly Dictionary<uint, List<(Point A, Point B)>> lineBuckets = new(16);
        private readonly List<List<(Point A, Point B)>> pooledLineLists = new(16);

        private readonly record struct ProjectedOverlayTriangle(
            Point A,
            Point B,
            Point C,
            float Depth,
            uint PackedColor);

        internal Scene3DOverlayControl(MeshPreviewControl owner)
        {
            this.owner = owner;
            IsHitTestVisible = false;
            ClipToBounds = true;
            HorizontalAlignment = AvaloniaHorizontalAlignment.Stretch;
            VerticalAlignment = AvaloniaVerticalAlignment.Stretch;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (Bounds.Width <= 1.0 || Bounds.Height <= 1.0)
            {
                return;
            }

            var vm = owner.activeSceneViewModel;
            var scene = owner.activeSceneSnapshot;
            if (vm == null || scene == null || !owner.isScene3DMode)
            {
                return;
            }

            float aspect = (float)(Bounds.Width / Bounds.Height);
            owner.ComputeActiveScene3DMatrices(
                vm,
                aspect,
                out var view,
                out var projection,
                out var cameraPosition);
            owner.PopulateScene3DOverlayScratch(cameraPosition);
            var overlayLines = owner.sceneNativeOverlayLines;
            var overlayTriangles = owner.sceneNativeOverlayTriangles;
            if (overlayLines.Count == 0 && overlayTriangles.Count == 0)
            {
                return;
            }

            var viewProjection = view * projection;
            var width = (float)Bounds.Width;
            var height = (float)Bounds.Height;
            projectedTriangles.Clear();
            frameBrushes.Clear();
            framePens.Clear();
            try
            {
                if (overlayTriangles.Count > 0)
                {
                    owner.ResolveWalkCharacterLighting(
                        out var lightDirection,
                        out var lightColor,
                        out var ambientSky,
                        out var ambientGround);
                    for (int i = 0; i < overlayTriangles.Count; i++)
                    {
                        var triangle = overlayTriangles[i];
                        if (!TryProject(triangle.A, viewProjection, width, height, out var a, out var za)
                            || !TryProject(triangle.B, viewProjection, width, height, out var b, out var zb)
                            || !TryProject(triangle.C, viewProjection, width, height, out var c, out var zc))
                        {
                            continue;
                        }

                        float area = (float)((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
                        if (MathF.Abs(area) < 0.01f)
                        {
                            continue;
                        }

                        var normal = NumVec3.Cross(triangle.B - triangle.A, triangle.C - triangle.A);
                        if (normal.LengthSquared() < 1e-10f)
                        {
                            continue;
                        }
                        normal = NumVec3.Normalize(normal);
                        var viewDirection = NumVec3.Normalize(cameraPosition - ((triangle.A + triangle.B + triangle.C) / 3f));
                        float facing = MathF.Max(0f, NumVec3.Dot(normal, viewDirection));
                        if (facing <= 0.0001f)
                        {
                            normal = -normal;
                        }
                        float diffuse = MathF.Max(0f, NumVec3.Dot(normal, lightDirection));
                        var ambient = normal.Y >= 0f ? ambientSky : ambientGround;
                        float roughness = Math.Clamp(triangle.Roughness, 0.08f, 1f);
                        float metallic = Math.Clamp(triangle.Metallic, 0f, 1f);
                        var reflected = NumVec3.Reflect(-lightDirection, normal);
                        float specular = MathF.Pow(MathF.Max(0f, NumVec3.Dot(reflected, viewDirection)),
                            8f + (1f - roughness) * 112f) * (0.04f + metallic * 0.92f);
                        var baseColor = new NumVec3(
                            Math.Clamp(triangle.Color.X, 0f, 1f),
                            Math.Clamp(triangle.Color.Y, 0f, 1f),
                            Math.Clamp(triangle.Color.Z, 0f, 1f));
                        var shaded = new NumVec3(
                            baseColor.X * (ambient.X * 0.62f + lightColor.X * diffuse * 0.72f) + specular * lightColor.X,
                            baseColor.Y * (ambient.Y * 0.62f + lightColor.Y * diffuse * 0.72f) + specular * lightColor.Y,
                            baseColor.Z * (ambient.Z * 0.62f + lightColor.Z * diffuse * 0.72f) + specular * lightColor.Z);
                        shaded = NumVec3.Clamp(shaded, NumVec3.Zero, NumVec3.One);
                        uint packed = PackRgba(new NumVec4(shaded, Math.Clamp(triangle.Color.W, 0f, 1f)));
                        projectedTriangles.Add(new ProjectedOverlayTriangle(
                            a,
                            b,
                            c,
                            (za + zb + zc) / 3f,
                            packed));
                    }

                    projectedTriangles.Sort(static (left, right) => right.Depth.CompareTo(left.Depth));
                    DrawBatchedTriangles(context);
                }

                if (overlayLines.Count > 0)
                {
                    DrawBatchedLines(context, overlayLines, viewProjection, width, height);
                }
            }
            finally
            {
                frameBrushes.Clear();
                framePens.Clear();
                foreach (var bucket in lineBuckets.Values)
                {
                    bucket.Clear();
                    pooledLineLists.Add(bucket);
                }
                lineBuckets.Clear();
            }
        }

        private void DrawBatchedTriangles(DrawingContext context)
        {
            int count = projectedTriangles.Count;
            int index = 0;
            while (index < count)
            {
                uint colorKey = projectedTriangles[index].PackedColor;
                int runEnd = index + 1;
                while (runEnd < count && projectedTriangles[runEnd].PackedColor == colorKey)
                {
                    runEnd++;
                }

                var geometry = new StreamGeometry();
                using (var geometryContext = geometry.Open())
                {
                    for (int i = index; i < runEnd; i++)
                    {
                        var tri = projectedTriangles[i];
                        geometryContext.BeginFigure(tri.A, isFilled: true);
                        geometryContext.LineTo(tri.B);
                        geometryContext.LineTo(tri.C);
                        geometryContext.EndFigure(isClosed: true);
                    }
                }

                context.DrawGeometry(GetFrameBrush(colorKey), null, geometry);
                index = runEnd;
            }
        }

        private void DrawBatchedLines(
            DrawingContext context,
            List<Scene3DOverlayLine> lines,
            NumMat4 viewProjection,
            float width,
            float height)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (!TryProject(line.Start, viewProjection, width, height, out var a, out _)
                    || !TryProject(line.End, viewProjection, width, height, out var b, out _))
                {
                    continue;
                }

                uint colorKey = PackRgba(line.Color);
                if (!lineBuckets.TryGetValue(colorKey, out var bucket))
                {
                    if (pooledLineLists.Count > 0)
                    {
                        int last = pooledLineLists.Count - 1;
                        bucket = pooledLineLists[last];
                        pooledLineLists.RemoveAt(last);
                    }
                    else
                    {
                        bucket = new List<(Point A, Point B)>(64);
                    }
                    lineBuckets[colorKey] = bucket;
                }
                bucket.Add((a, b));
            }

            foreach (var entry in lineBuckets)
            {
                var segments = entry.Value;
                if (segments.Count == 0)
                {
                    continue;
                }

                var geometry = new StreamGeometry();
                using (var geometryContext = geometry.Open())
                {
                    for (int i = 0; i < segments.Count; i++)
                    {
                        var (a, b) = segments[i];
                        geometryContext.BeginFigure(a, isFilled: false);
                        geometryContext.LineTo(b);
                        geometryContext.EndFigure(isClosed: false);
                    }
                }

                context.DrawGeometry(null, GetFramePen(entry.Key), geometry);
            }
        }

        private IImmutableBrush GetFrameBrush(uint packedColor)
        {
            if (!frameBrushes.TryGetValue(packedColor, out var brush))
            {
                brush = new ImmutableSolidColorBrush(UnpackRgba(packedColor));
                frameBrushes[packedColor] = brush;
            }
            return brush;
        }

        private IPen GetFramePen(uint packedColor)
        {
            if (!framePens.TryGetValue(packedColor, out var pen))
            {
                pen = new ImmutablePen(GetFrameBrush(packedColor), 1.0);
                framePens[packedColor] = pen;
            }
            return pen;
        }

        private static uint PackRgba(NumVec4 color)
        {
            static byte ToByte(float value)
                => (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

            return ((uint)ToByte(color.W) << 24)
                | ((uint)ToByte(color.X) << 16)
                | ((uint)ToByte(color.Y) << 8)
                | ToByte(color.Z);
        }

        private static AvaloniaColor UnpackRgba(uint packed) => new(
            (byte)(packed >> 24),
            (byte)(packed >> 16),
            (byte)(packed >> 8),
            (byte)packed);

        private static bool TryProject(
            NumVec3 world,
            NumMat4 viewProjection,
            float width,
            float height,
            out Point point,
            out float depth)
        {
            var clip = NumVec4.Transform(new NumVec4(world, 1f), viewProjection);
            if (!float.IsFinite(clip.X)
                || !float.IsFinite(clip.Y)
                || !float.IsFinite(clip.W)
                || clip.W <= 1e-5f)
            {
                point = default;
                depth = 0f;
                return false;
            }

            float invW = 1f / clip.W;
            float ndcX = clip.X * invW;
            float ndcY = clip.Y * invW;
            if (!float.IsFinite(ndcX) || !float.IsFinite(ndcY))
            {
                point = default;
                depth = 0f;
                return false;
            }

            point = new Point(
                (ndcX * 0.5f + 0.5f) * width,
                (1f - (ndcY * 0.5f + 0.5f)) * height);
            depth = clip.Z * invW;
            return true;
        }
    }
}
