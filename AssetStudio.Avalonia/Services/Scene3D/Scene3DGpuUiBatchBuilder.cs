#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum Scene3DUiCanvasBucket
{
    WorldSpace = 0,
    ScreenSpaceCamera = 1,
    ScreenSpaceOverlay = 2,
    UiToolkitOverlay = 3,
    UiToolkitTargetTexture = 4
}

public enum Scene3DUiShaderMode
{
    Standard = 0,
    SdfText = 1,
    RoundedRect = 2
}

public enum Scene3DUiStencilCommandKind
{
    None = 0,
    PushMaskWrite = 1,
    PopMaskDecrement = 2,
    ResetStencil = 3
}

[StructLayout(LayoutKind.Sequential)]
public struct Scene3DUiGpuVertex
{
    public Vector3 Position;
    public Vector2 Uv0;
    public Vector2 ClipPos;
    public Vector4 Color;
    public Vector4 Extra;
}

[StructLayout(LayoutKind.Sequential)]
public struct Scene3DUiConstants
{
    public Matrix4x4 WorldViewProj;
    public Vector4 ClipRect;
    public Vector4 MaskSoftness;
    public Vector4 UiColor;
    public Vector4 ModeAndRounding;
    public Vector4 SdfParams0;
    public Vector4 SdfParams1;
    public Vector4 SdfParams2;
    public Vector4 SdfOutlineColor;
    public Vector4 SdfUnderlayColor;
    public Vector4 BorderColor;
    public Vector4 CornerRadii;
    public Vector4 ElementRect;
}

public sealed class Scene3DGpuUiBatch
{
    public Scene3DUiCanvasBucket Bucket { get; init; }
    public int StartIndex { get; init; }
    public int IndexCount { get; init; }
    public Scene3DUiShaderMode ShaderMode { get; init; }
    public int SortingLayerID { get; init; }
    public int SortingOrder { get; init; }
    public long CanvasPathId { get; init; }
    public float PlaneDistance { get; init; } = 100f;
    public long CameraPathId { get; init; }
    public int TargetDisplay { get; init; }
    public long TargetTexturePathId { get; init; }
    public bool DepthTestEnabled { get; init; }
    public bool DepthWriteEnabled { get; init; }
    public bool WriteColorEnabled { get; init; } = true;
    public Scene3DUiStencilCommandKind StencilCommand { get; init; }
    public int StencilRef { get; init; }
    public float AlphaClipThreshold { get; init; }
    public string? TextureKey { get; init; }
    public bool TextureIsSdfAlpha8 { get; init; }
    public Scene3DUiConstants Constants { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public Vector3 WorldAnchorPosition { get; init; }
    public int SubmissionOrder { get; init; }
}

public sealed class Scene3DGpuUiBatchSet : IDisposable
{
    private bool _disposed;
    private int _nextBorrowedTextureId;
    private readonly Dictionary<SKBitmap, string> _borrowedTextureKeys = new(ReferenceEqualityComparer.Instance);

    public List<Scene3DUiGpuVertex> Vertices { get; } = new(512);
    public List<int> Indices { get; } = new(768);
    public List<Scene3DGpuUiBatch> Batches { get; } = new(32);
    public Dictionary<string, SKBitmap> DynamicTextures { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, SKBitmap> BorrowedTextures { get; } = new(StringComparer.Ordinal);
    public int MaxStencilDepthUsed { get; internal set; }

    public IReadOnlyList<Scene3DGpuUiBatch> GetOrderedBatches(Scene3DUiCanvasBucket bucket)
    {
        var list = new List<Scene3DGpuUiBatch>();
        for (int i = 0; i < Batches.Count; i++)
        {
            if (Batches[i].Bucket == bucket)
            {
                list.Add(Batches[i]);
            }
        }

        list.Sort(static (a, b) =>
        {
            int cmp = a.SortingLayerID.CompareTo(b.SortingLayerID);
            if (cmp != 0) return cmp;
            cmp = a.SortingOrder.CompareTo(b.SortingOrder);
            return cmp != 0 ? cmp : a.SubmissionOrder.CompareTo(b.SubmissionOrder);
        });

        return list;
    }

    public void RegisterDynamicTexture(string key, SKBitmap bitmap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (BorrowedTextures.Remove(key, out var oldBorrowed))
        {
            _borrowedTextureKeys.Remove(oldBorrowed);
        }
        if (DynamicTextures.TryGetValue(key, out var existing) && !ReferenceEquals(existing, bitmap))
        {
            existing.Dispose();
        }
        DynamicTextures[key] = bitmap;
    }

    public string RegisterBorrowedTexture(SKBitmap bitmap, string? preferredKey = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(bitmap);
        if (!string.IsNullOrEmpty(preferredKey)
            && DynamicTextures.TryGetValue(preferredKey, out var owned)
            && ReferenceEquals(owned, bitmap))
        {
            return preferredKey;
        }
        if (_borrowedTextureKeys.TryGetValue(bitmap, out var existingKey))
        {
            return existingKey;
        }
        if (!string.IsNullOrEmpty(preferredKey)
            && !DynamicTextures.ContainsKey(preferredKey))
        {
            if (BorrowedTextures.TryGetValue(preferredKey, out var existing))
            {
                if (ReferenceEquals(existing, bitmap))
                {
                    _borrowedTextureKeys[bitmap] = preferredKey;
                    return preferredKey;
                }
            }
            else
            {
                BorrowedTextures[preferredKey] = bitmap;
                _borrowedTextureKeys[bitmap] = preferredKey;
                return preferredKey;
            }
        }

        string syntheticKey;
        do
        {
            syntheticKey = $"__borrowed_ui_tex_{_nextBorrowedTextureId++}";
        }
        while (BorrowedTextures.ContainsKey(syntheticKey) || DynamicTextures.ContainsKey(syntheticKey));

        BorrowedTextures[syntheticKey] = bitmap;
        _borrowedTextureKeys[bitmap] = syntheticKey;
        return syntheticKey;
    }

    public void Clear()
    {
        Vertices.Clear();
        Indices.Clear();
        Batches.Clear();
        MaxStencilDepthUsed = 0;
        _nextBorrowedTextureId = 0;
        BorrowedTextures.Clear();
        _borrowedTextureKeys.Clear();
        foreach (var bmp in DynamicTextures.Values)
        {
            bmp.Dispose();
        }
        DynamicTextures.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Clear();
    }
}

public sealed class Scene3DGpuUiBatchBuilder
{
    public const string WhiteTextureKey = "__scene3d_ui_white__";

    private readonly struct ActiveRectClip
    {
        public readonly bool Enabled;
        public readonly Vector4 Bounds;
        public readonly Vector2 Softness;
        public readonly SKMatrix SpaceMatrix;
        public readonly SKMatrix InverseSpaceMatrix;

        public ActiveRectClip(bool enabled, Vector4 bounds, Vector2 softness, SKMatrix spaceMatrix, SKMatrix inverseSpaceMatrix)
        {
            Enabled = enabled;
            Bounds = bounds;
            Softness = softness;
            SpaceMatrix = spaceMatrix;
            InverseSpaceMatrix = inverseSpaceMatrix;
        }
    }

    private readonly struct ActiveStencilFrame
    {
        public readonly UiMaskClipEntry Entry;
        public readonly int GroupSortingOrder;
        public readonly ActiveRectClip OuterRectClip;

        public ActiveStencilFrame(UiMaskClipEntry entry, int groupSortingOrder, ActiveRectClip outerRectClip)
        {
            Entry = entry;
            GroupSortingOrder = groupSortingOrder;
            OuterRectClip = outerRectClip;
        }
    }

    private readonly struct NodeTransformContext
    {
        public readonly SKMatrix CanvasMatrix;
        public readonly Matrix4x4? WorldMatrix3D;
        public readonly bool IsWorldSpace3D;

        public NodeTransformContext(SKMatrix canvasMatrix, Matrix4x4? worldMatrix3D, bool isWorldSpace3D)
        {
            CanvasMatrix = canvasMatrix;
            WorldMatrix3D = worldMatrix3D;
            IsWorldSpace3D = isWorldSpace3D;
        }

        public Vector3 MapPoint(float x, float y)
        {
            if (IsWorldSpace3D && WorldMatrix3D.HasValue)
            {
                return Vector3.Transform(new Vector3(x, -y, 0f), WorldMatrix3D.Value);
            }

            var p = CanvasMatrix.MapPoint(x, y);
            return new Vector3(p.X, p.Y, 0f);
        }

        public SKPoint MapCanvasPointForClip(float x, float y) => CanvasMatrix.MapPoint(x, y);
    }

    private readonly struct TmpGpuGradient
    {
        public readonly Vector4 TopLeft;
        public readonly Vector4 TopRight;
        public readonly Vector4 BottomLeft;
        public readonly Vector4 BottomRight;

        public TmpGpuGradient(Vector4 tl, Vector4 tr, Vector4 bl, Vector4 br)
        {
            TopLeft = tl;
            TopRight = tr;
            BottomLeft = bl;
            BottomRight = br;
        }

        public Vector4 Sample(float u, float v)
        {
            float cu = Math.Clamp(u, 0f, 1f);
            float cv = Math.Clamp(v, 0f, 1f);
            var top = Vector4.Lerp(TopLeft, TopRight, cu);
            var bot = Vector4.Lerp(BottomLeft, BottomRight, cu);
            return Vector4.Lerp(top, bot, cv);
        }
    }

    private readonly struct TmpGpuLineItem
    {
        public readonly string Text;
        public readonly float FontSize;
        public readonly Vector4 Color;
        public readonly bool UseGradient;
        public readonly bool Bold;
        public readonly bool Italic;
        public readonly bool Underline;
        public readonly bool Strikethrough;
        public readonly Vector4? MarkColor;
        public readonly UiPreviewTmpSpriteGlyph? SpriteGlyph;
        public readonly UiPreviewTmpSpriteAssetEntry? SpriteAsset;
        public readonly float Width;

        public TmpGpuLineItem(
            string text, float fontSize, Vector4 color, bool useGradient, bool bold, bool italic,
            bool underline, bool strikethrough, Vector4? markColor, UiPreviewTmpSpriteGlyph? spriteGlyph,
            UiPreviewTmpSpriteAssetEntry? spriteAsset, float width)
        {
            Text = text;
            FontSize = fontSize;
            Color = color;
            UseGradient = useGradient;
            Bold = bold;
            Italic = italic;
            Underline = underline;
            Strikethrough = strikethrough;
            MarkColor = markColor;
            SpriteGlyph = spriteGlyph;
            SpriteAsset = spriteAsset;
            Width = width;
        }
    }

    private sealed class TmpGpuLine
    {
        public List<TmpGpuLineItem> Items { get; } = new();
        public float Width { get; set; }
        public float Height { get; set; }
        public float Ascent { get; set; }
    }

    public static Matrix4x4 BuildOverlayOrthoMatrix(int viewportWidth, int viewportHeight)
    {
        float w = MathF.Max(1f, viewportWidth);
        float h = MathF.Max(1f, viewportHeight);
        return new Matrix4x4(
            2f / w, 0f, 0f, 0f,
            0f, -2f / h, 0f, 0f,
            0f, 0f, 1f, 0f,
            -1f, 1f, 0f, 1f);
    }

    public static Matrix4x4 BuildScreenSpaceCameraWorldMatrix(
        in Matrix4x4 cameraView,
        float planeDistance,
        float fovYRadians,
        float aspect,
        float canvasWidth,
        float canvasHeight)
    {
        float dist = float.IsFinite(planeDistance) && planeDistance > 0.01f ? planeDistance : 100f;
        float fov = float.IsFinite(fovYRadians) && fovYRadians > 0.01f ? fovYRadians : (60f * MathF.PI / 180f);
        float safeAspect = float.IsFinite(aspect) && aspect > 0.01f ? aspect : (16f / 9f);
        float safeCw = MathF.Max(1e-3f, canvasWidth);
        float safeCh = MathF.Max(1e-3f, canvasHeight);

        float frustumHeight = 2f * dist * MathF.Tan(fov * 0.5f);
        float frustumWidth = frustumHeight * safeAspect;

        if (!Matrix4x4.Invert(cameraView, out var cameraWorld))
        {
            cameraWorld = Matrix4x4.Identity;
        }

        float sx = frustumWidth / safeCw;
        float sy = -frustumHeight / safeCh;
        var canvasToCameraLocal = Matrix4x4.CreateTranslation(-safeCw * 0.5f, -safeCh * 0.5f, 0f)
            * Matrix4x4.CreateScale(sx, sy, 1f)
            * Matrix4x4.CreateTranslation(0f, 0f, -dist);
        return canvasToCameraLocal * cameraWorld;
    }

    public static Matrix4x4 ComputeWorldMatrixFromTransform(UiPreviewRectData rt)
    {
        var pos = new Vector3(
            float.IsFinite(rt.LocalPosition.X) ? rt.LocalPosition.X : 0f,
            float.IsFinite(rt.LocalPosition.Y) ? rt.LocalPosition.Y : 0f,
            float.IsFinite(rt.LocalPosition.Z) ? rt.LocalPosition.Z : 0f);
        var rot = new Quaternion(rt.LocalRotation.X, rt.LocalRotation.Y, rt.LocalRotation.Z, rt.LocalRotation.W);
        float lenSq = rot.LengthSquared();
        rot = float.IsFinite(lenSq) && lenSq > 1e-8f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        var scale = new Vector3(
            float.IsFinite(rt.LocalScale.X) && MathF.Abs(rt.LocalScale.X) > 1e-7f ? rt.LocalScale.X : 1f,
            float.IsFinite(rt.LocalScale.Y) && MathF.Abs(rt.LocalScale.Y) > 1e-7f ? rt.LocalScale.Y : 1f,
            float.IsFinite(rt.LocalScale.Z) && MathF.Abs(rt.LocalScale.Z) > 1e-7f ? rt.LocalScale.Z : 1f);
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos);
    }

    public static Scene3DGpuUiBatchSet BuildFromCanvasDocuments(
        IReadOnlyList<UiPreviewDocument> documents,
        int viewportWidth,
        int viewportHeight,
        in Matrix4x4 cameraViewProj,
        in Matrix4x4 cameraView,
        float cameraFovYRadians,
        float cameraAspect,
        Func<long, Matrix4x4?>? canvasWorldMatrixProvider = null,
        Scene3DGpuUiBatchSet? reuse = null)
    {
        var target = reuse ?? new Scene3DGpuUiBatchSet();
        if (reuse != null)
        {
            target.Clear();
        }

        if (documents == null || documents.Count == 0)
        {
            return target;
        }

        int safeW = Math.Max(1, viewportWidth);
        int safeH = Math.Max(1, viewportHeight);
        var overlayOrtho = BuildOverlayOrthoMatrix(safeW, safeH);

        for (int i = 0; i < documents.Count; i++)
        {
            var doc = documents[i];
            if (doc == null || doc.Roots.Count == 0)
            {
                continue;
            }

            AppendCanvasDocument(
                target,
                doc,
                safeW,
                safeH,
                cameraViewProj,
                cameraView,
                overlayOrtho,
                cameraFovYRadians,
                cameraAspect,
                canvasWorldMatrixProvider);
        }

        return target;
    }

    public static void AppendUiToolkitDocument(
        Scene3DGpuUiBatchSet target,
        UiToolkitComputedDocument doc,
        int viewportWidth,
        int viewportHeight)
    {
        Scene3DUiToolkitLayoutRenderer.EmitGpuBatches(doc, viewportWidth, viewportHeight, target);
    }

    public static void AppendCanvasDocument(
        Scene3DGpuUiBatchSet target,
        UiPreviewDocument doc,
        int viewportWidth,
        int viewportHeight,
        in Matrix4x4 cameraViewProj,
        in Matrix4x4 cameraView,
        in Matrix4x4 overlayOrthoMatrix,
        float cameraFovYRadians,
        float cameraAspect,
        Func<long, Matrix4x4?>? canvasWorldMatrixProvider = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(doc);

        int safeW = Math.Max(1, viewportWidth);
        int safeH = Math.Max(1, viewportHeight);
        var canvasInfo = doc.Canvas;
        var bucket = canvasInfo.RenderMode switch
        {
            2 => Scene3DUiCanvasBucket.WorldSpace,
            1 => Scene3DUiCanvasBucket.ScreenSpaceCamera,
            _ => Scene3DUiCanvasBucket.ScreenSpaceOverlay
        };

        bool isWorldSpace = bucket == Scene3DUiCanvasBucket.WorldSpace;
        var layout = UiCanvasPreviewRenderer.ComputeLayout(doc, safeW, safeH, showInactive: false, preserveWorldSpaceTransform: isWorldSpace);

        long rootCanvasPathId = doc.Roots.Count > 0 ? doc.Roots[0].GameObjectPathId : 0;
        Matrix4x4 worldMatrix;
        Matrix4x4 worldViewProj;
        bool depthTest;
        Dictionary<UiPreviewNode, Matrix4x4>? nodeWorldMatrices3D = null;

        if (isWorldSpace)
        {
            var provided = canvasWorldMatrixProvider?.Invoke(rootCanvasPathId);
            worldMatrix = provided ?? (doc.Roots.Count > 0 ? ComputeWorldMatrixFromTransform(doc.Roots[0].Rect) : Matrix4x4.Identity);
            // WorldSpace vertices are transformed straight into world space so 3D child X/Y/Z tilts remain exact.
            worldViewProj = cameraViewProj;
            depthTest = true;
            nodeWorldMatrices3D = BuildWorldSpaceNodeMatrices3D(doc.Roots, layout.ByPathId, worldMatrix);
        }
        else if (bucket == Scene3DUiCanvasBucket.ScreenSpaceCamera)
        {
            worldMatrix = BuildScreenSpaceCameraWorldMatrix(
                cameraView,
                canvasInfo.PlaneDistance,
                cameraFovYRadians,
                cameraAspect,
                layout.CanvasWidth,
                layout.CanvasHeight);
            worldViewProj = worldMatrix * cameraViewProj;
            depthTest = true;
        }
        else
        {
            float sx = safeW / MathF.Max(1e-3f, layout.CanvasWidth);
            float sy = safeH / MathF.Max(1e-3f, layout.CanvasHeight);
            worldMatrix = Matrix4x4.CreateScale(sx, sy, 1f);
            worldViewProj = worldMatrix * overlayOrthoMatrix;
            depthTest = false;
        }

        var whiteBmp = EnsureWhiteTexture(target);
        var worldAnchor = Vector3.Transform(Vector3.Zero, worldMatrix);
        var rects = layout.ComputedRects;

        // Defer a ShowMaskGraphic mask only when a visible child at the same sorting order will push it.
        var computedByNode = new Dictionary<UiPreviewNode, UiPreviewComputedRect>(rects.Count, ReferenceEqualityComparer.Instance);
        var firstVisibleStencilChildSort = new Dictionary<UiPreviewNode, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            computedByNode[r.Node] = r;
            if (!r.IsVisible || r.EffectiveAlpha <= 0.001f)
            {
                continue;
            }
            if (layout.MaskClipsByRect.TryGetValue(r, out var mList))
            {
                var st = ExtractStencilMaskEntries(mList);
                for (int s = 0; s < st.Count; s++)
                {
                    var mn = st[s].MaskNode;
                    if (mn != null && !st[s].IsRectMask2D && !ReferenceEquals(mn, r.Node))
                    {
                        firstVisibleStencilChildSort.TryAdd(mn, r.EffectiveSortingOrder);
                    }
                }
            }
        }

        var deferredMaskNodes = new HashSet<UiPreviewNode>(ReferenceEqualityComparer.Instance);
        foreach (var kv in firstVisibleStencilChildSort)
        {
            var maskNode = kv.Key;
            if (maskNode.Mask != null && !maskNode.Mask.IsRectMask2D && maskNode.Mask.ShowMaskGraphic
                && computedByNode.TryGetValue(maskNode, out var maskComp)
                && maskComp.EffectiveSortingOrder == kv.Value)
            {
                deferredMaskNodes.Add(maskNode);
            }
        }

        var emittedMaskGraphicNodes = new HashSet<UiPreviewNode>(ReferenceEqualityComparer.Instance);
        var activeStencilStack = new List<ActiveStencilFrame>();
        int prevSortOrder = canvasInfo.SortingOrder;
        float refPpu = doc.Scaler.ReferencePixelsPerUnit > 0f ? doc.Scaler.ReferencePixelsPerUnit : 100f;

        for (int i = 0; i < rects.Count; i++)
        {
            var computed = rects[i];
            if (!computed.IsVisible || computed.EffectiveAlpha <= 0.001f)
            {
                continue;
            }

            layout.MaskClipsByRect.TryGetValue(computed, out var nodeMasks);
            var desiredStencilMasks = ExtractStencilMaskEntries(nodeMasks);
            SyncStencilMaskStack(
                target,
                activeStencilStack,
                desiredStencilMasks,
                computed.EffectiveSortingOrder,
                prevSortOrder,
                deferredMaskNodes,
                emittedMaskGraphicNodes,
                computedByNode,
                layout.MaskClipsByRect,
                nodeWorldMatrices3D,
                isWorldSpace,
                bucket,
                canvasInfo,
                rootCanvasPathId,
                depthTest,
                worldMatrix,
                worldViewProj,
                worldAnchor,
                refPpu,
                doc.Resources,
                whiteBmp);

            var rectClip = BuildActiveRectClip(nodeMasks);
            var node = computed.Node;
            bool isDeferredStencilMaskGraphic = node.Mask != null && !node.Mask.IsRectMask2D && deferredMaskNodes.Contains(node);
            bool suppressMaskGraphic = isDeferredStencilMaskGraphic || (node.Mask != null && !node.Mask.IsRectMask2D && !node.Mask.ShowMaskGraphic);
            int effectiveSortOrder = computed.EffectiveSortingOrder;

            Matrix4x4? w3d = null;
            if (nodeWorldMatrices3D != null && nodeWorldMatrices3D.TryGetValue(node, out var mat3d))
            {
                w3d = mat3d;
            }
            var xform = new NodeTransformContext(computed.WorldMatrix, w3d, isWorldSpace);

            if (!suppressMaskGraphic)
            {
                if (node.Image != null)
                {
                    EmitImageBatches(target, computed, xform, node.Image, bucket, canvasInfo, rootCanvasPathId, effectiveSortOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, activeStencilStack.Count, rectClip, refPpu, doc.Resources, whiteBmp);
                }

                if (node.RawImage != null)
                {
                    EmitRawImageBatch(target, computed, xform, node.RawImage, bucket, canvasInfo, rootCanvasPathId, effectiveSortOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, activeStencilStack.Count, rectClip, doc.Resources, whiteBmp);
                }
            }

            if (node.LegacyText != null)
            {
                EmitLegacyTextBatches(target, computed, xform, node.LegacyText, bucket, canvasInfo, rootCanvasPathId, effectiveSortOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, activeStencilStack.Count, rectClip, doc.Resources);
            }

            if (node.TmpText != null)
            {
                EmitTmpTextBatches(target, computed, xform, node.TmpText, bucket, canvasInfo, rootCanvasPathId, effectiveSortOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, activeStencilStack.Count, rectClip, doc.Resources, whiteBmp);
            }

            prevSortOrder = effectiveSortOrder;
        }

        while (activeStencilStack.Count > 0)
        {
            var frame = activeStencilStack[activeStencilStack.Count - 1];
            activeStencilStack.RemoveAt(activeStencilStack.Count - 1);
            EmitStencilMaskQuad(
                target,
                frame.Entry,
                frame.OuterRectClip,
                computedByNode,
                nodeWorldMatrices3D,
                isWorldSpace,
                Scene3DUiStencilCommandKind.PopMaskDecrement,
                stencilRef: activeStencilStack.Count,
                writeColor: false,
                groupSortOrder: Math.Max(frame.GroupSortingOrder, prevSortOrder),
                bucket,
                canvasInfo,
                rootCanvasPathId,
                depthTest,
                worldMatrix,
                worldViewProj,
                worldAnchor,
                refPpu,
                doc.Resources,
                whiteBmp);
        }
    }

    public static SKBitmap EnsureWhiteTexture(Scene3DGpuUiBatchSet target)
    {
        if (target.DynamicTextures.TryGetValue(WhiteTextureKey, out var existing))
        {
            return existing;
        }

        var white = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
        white.SetPixel(0, 0, SKColors.White);
        target.RegisterDynamicTexture(WhiteTextureKey, white);
        return white;
    }

    private static Dictionary<UiPreviewNode, Matrix4x4> BuildWorldSpaceNodeMatrices3D(
        IReadOnlyList<UiPreviewNode> roots,
        IReadOnlyDictionary<long, UiPreviewComputedRect> byPathId,
        in Matrix4x4 rootCanvasWorldMatrix)
    {
        var result = new Dictionary<UiPreviewNode, Matrix4x4>(ReferenceEqualityComparer.Instance);

        void Walk(UiPreviewNode node, in Matrix4x4 parentWorld, UiPreviewComputedRect? parentCompRect, float parentW, float parentH, AssetStudio.Vector2 parentPivot, bool isRoot)
        {
            var rt = node.Rect;
            float w = 0f;
            float h = 0f;
            Matrix4x4 nodeWorld;
            UiPreviewComputedRect? selfCompRect = null;
            if (byPathId.TryGetValue(node.GameObjectPathId, out var matchedComp) && matchedComp.Node == node)
            {
                selfCompRect = matchedComp;
            }

            if (isRoot)
            {
                w = selfCompRect != null
                    ? selfCompRect.LocalRect.Width
                    : MathF.Abs(float.IsFinite(rt.SizeDelta.X) ? rt.SizeDelta.X : 0f);
                h = selfCompRect != null
                    ? selfCompRect.LocalRect.Height
                    : MathF.Abs(float.IsFinite(rt.SizeDelta.Y) ? rt.SizeDelta.Y : 0f);
                nodeWorld = parentWorld;
            }
            else
            {
                float px = float.IsFinite(rt.Pivot.X) ? rt.Pivot.X : 0.5f;
                float py = float.IsFinite(rt.Pivot.Y) ? rt.Pivot.Y : 0.5f;
                if (selfCompRect != null)
                {
                    w = selfCompRect.LocalRect.Width;
                    h = selfCompRect.LocalRect.Height;
                }
                else
                {
                    w = MathF.Abs((rt.AnchorMax.X - rt.AnchorMin.X) * parentW + rt.SizeDelta.X);
                    h = MathF.Abs((rt.AnchorMax.Y - rt.AnchorMin.Y) * parentH + rt.SizeDelta.Y);
                }

                float localX;
                float localY;
                if (selfCompRect != null && parentCompRect != null && parentCompRect.WorldMatrix.TryInvert(out var invParent2D))
                {
                    var rel2D = SKMatrix.Concat(invParent2D, selfCompRect.WorldMatrix);
                    localX = float.IsFinite(rel2D.TransX) ? rel2D.TransX : 0f;
                    localY = float.IsFinite(rel2D.TransY) ? -rel2D.TransY : 0f;
                }
                else
                {
                    float aMinX = (rt.AnchorMin.X - parentPivot.X) * parentW;
                    float aMaxX = (rt.AnchorMax.X - parentPivot.X) * parentW;
                    float aMinY = (rt.AnchorMin.Y - parentPivot.Y) * parentH;
                    float aMaxY = (rt.AnchorMax.Y - parentPivot.Y) * parentH;
                    localX = aMinX + (aMaxX - aMinX) * px + rt.AnchoredPosition.X;
                    localY = aMinY + (aMaxY - aMinY) * py + rt.AnchoredPosition.Y;
                }
                float localZ = float.IsFinite(rt.LocalPosition.Z) ? rt.LocalPosition.Z : 0f;

                var q = new Quaternion(rt.LocalRotation.X, rt.LocalRotation.Y, rt.LocalRotation.Z, rt.LocalRotation.W);
                float lenSq = q.LengthSquared();
                q = float.IsFinite(lenSq) && lenSq > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
                var sc = new Vector3(
                    float.IsFinite(rt.LocalScale.X) ? rt.LocalScale.X : 1f,
                    float.IsFinite(rt.LocalScale.Y) ? rt.LocalScale.Y : 1f,
                    float.IsFinite(rt.LocalScale.Z) ? rt.LocalScale.Z : 1f);
                var localToParent = Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(localX, localY, localZ);
                nodeWorld = localToParent * parentWorld;
            }

            result[node] = nodeWorld;
            var selfPivot = new AssetStudio.Vector2(float.IsFinite(rt.Pivot.X) ? rt.Pivot.X : 0.5f, float.IsFinite(rt.Pivot.Y) ? rt.Pivot.Y : 0.5f);
            for (int i = 0; i < node.Children.Count; i++)
            {
                Walk(node.Children[i], nodeWorld, selfCompRect, w, h, selfPivot, isRoot: false);
            }
        }

        for (int i = 0; i < roots.Count; i++)
        {
            Walk(roots[i], rootCanvasWorldMatrix, parentCompRect: null, 0f, 0f, new AssetStudio.Vector2(0.5f, 0.5f), isRoot: true);
        }

        return result;
    }

    private static List<UiMaskClipEntry> ExtractStencilMaskEntries(IReadOnlyList<UiMaskClipEntry>? masks)
    {
        var list = new List<UiMaskClipEntry>();
        if (masks == null || masks.Count == 0)
        {
            return list;
        }

        SKMatrix? rectSpace = null;
        for (int i = 0; i < masks.Count; i++)
        {
            var m = masks[i];
            if (!m.IsRectMask2D)
            {
                list.Add(m);
            }
            else if (rectSpace == null)
            {
                rectSpace = m.WorldMatrix;
            }
            else if (!IsAxisAlignedRelativeTo(rectSpace.Value, m.WorldMatrix))
            {
                list.Add(m);
            }
        }

        return list;
    }

    private static bool IsAxisAlignedRelativeTo(SKMatrix referenceSpace, SKMatrix candidate)
    {
        if (!referenceSpace.TryInvert(out var invRef))
        {
            return false;
        }

        var rel = SKMatrix.Concat(invRef, candidate);
        return MathF.Abs(rel.SkewX) <= 1e-3f && MathF.Abs(rel.SkewY) <= 1e-3f && MathF.Abs(rel.Persp0) <= 1e-4f && MathF.Abs(rel.Persp1) <= 1e-4f;
    }

    private static ActiveRectClip BuildActiveRectClip(IReadOnlyList<UiMaskClipEntry>? masks)
    {
        if (masks == null || masks.Count == 0)
        {
            return new ActiveRectClip(false, Vector4.Zero, Vector2.Zero, SKMatrix.Identity, SKMatrix.Identity);
        }

        bool hasRect = false;
        SKMatrix space = SKMatrix.Identity;
        SKMatrix invSpace = SKMatrix.Identity;
        float minX = float.NegativeInfinity;
        float minY = float.NegativeInfinity;
        float maxX = float.PositiveInfinity;
        float maxY = float.PositiveInfinity;
        float softX = 0f;
        float softY = 0f;

        for (int i = 0; i < masks.Count; i++)
        {
            var m = masks[i];
            if (!m.IsRectMask2D)
            {
                continue;
            }

            if (!hasRect)
            {
                if (!m.WorldMatrix.TryInvert(out invSpace))
                {
                    continue;
                }
                space = m.WorldMatrix;
                minX = m.LocalClipRect.Left;
                minY = m.LocalClipRect.Top;
                maxX = m.LocalClipRect.Right;
                maxY = m.LocalClipRect.Bottom;
                softX = MathF.Max(0f, m.Softness.X);
                softY = MathF.Max(0f, m.Softness.Y);
                hasRect = true;
            }
            else if (IsAxisAlignedRelativeTo(space, m.WorldMatrix))
            {
                var rel = SKMatrix.Concat(invSpace, m.WorldMatrix);
                var mapped = rel.MapRect(m.LocalClipRect);
                minX = MathF.Max(minX, mapped.Left);
                minY = MathF.Max(minY, mapped.Top);
                maxX = MathF.Min(maxX, mapped.Right);
                maxY = MathF.Min(maxY, mapped.Bottom);
                softX = MathF.Max(softX, m.Softness.X);
                softY = MathF.Max(softY, m.Softness.Y);
            }
        }

        if (!hasRect)
        {
            return new ActiveRectClip(false, Vector4.Zero, Vector2.Zero, SKMatrix.Identity, SKMatrix.Identity);
        }

        return new ActiveRectClip(true, new Vector4(minX, minY, maxX, maxY), new Vector2(softX, softY), space, invSpace);
    }

    private static ActiveRectClip IntersectWithSubRectClip(ActiveRectClip outer, SKMatrix localToCanvas, SKRect subRectLocal)
    {
        if (!localToCanvas.TryInvert(out var invLocal))
        {
            return outer;
        }

        if (!outer.Enabled)
        {
            return new ActiveRectClip(
                true,
                new Vector4(subRectLocal.Left, subRectLocal.Top, subRectLocal.Right, subRectLocal.Bottom),
                Vector2.Zero,
                localToCanvas,
                invLocal);
        }

        if (IsAxisAlignedRelativeTo(outer.SpaceMatrix, localToCanvas))
        {
            var rel = SKMatrix.Concat(outer.InverseSpaceMatrix, localToCanvas);
            var mapped = rel.MapRect(subRectLocal);
            var bounds = new Vector4(
                MathF.Max(outer.Bounds.X, mapped.Left),
                MathF.Max(outer.Bounds.Y, mapped.Top),
                MathF.Min(outer.Bounds.Z, mapped.Right),
                MathF.Min(outer.Bounds.W, mapped.Bottom));
            return new ActiveRectClip(true, bounds, outer.Softness, outer.SpaceMatrix, outer.InverseSpaceMatrix);
        }

        return outer;
    }

    private static void SyncStencilMaskStack(
        Scene3DGpuUiBatchSet target,
        List<ActiveStencilFrame> activeStack,
        List<UiMaskClipEntry> desired,
        int currentSortOrder,
        int prevSortOrder,
        HashSet<UiPreviewNode> deferredMaskNodes,
        HashSet<UiPreviewNode> emittedMaskGraphicNodes,
        Dictionary<UiPreviewNode, UiPreviewComputedRect> computedByNode,
        IReadOnlyDictionary<UiPreviewComputedRect, IReadOnlyList<UiMaskClipEntry>> masksByRect,
        Dictionary<UiPreviewNode, Matrix4x4>? nodeWorldMatrices3D,
        bool isWorldSpace,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        float refPpu,
        UiPreviewResourceBank resources,
        SKBitmap whiteBmp)
    {
        int common = 0;
        int minLen = Math.Min(activeStack.Count, desired.Count);
        while (common < minLen && StencilEntriesEqual(activeStack[common].Entry, desired[common]))
        {
            common++;
        }

        while (activeStack.Count > common)
        {
            var popped = activeStack[activeStack.Count - 1];
            activeStack.RemoveAt(activeStack.Count - 1);
            EmitStencilMaskQuad(
                target,
                popped.Entry,
                popped.OuterRectClip,
                computedByNode,
                nodeWorldMatrices3D,
                isWorldSpace,
                Scene3DUiStencilCommandKind.PopMaskDecrement,
                stencilRef: activeStack.Count,
                writeColor: false,
                groupSortOrder: Math.Max(popped.GroupSortingOrder, prevSortOrder),
                bucket,
                canvasInfo,
                rootCanvasPathId,
                depthTest,
                worldMatrix,
                worldViewProj,
                worldAnchor,
                refPpu,
                resources,
                whiteBmp);
        }

        for (int i = common; i < desired.Count; i++)
        {
            var pushed = desired[i];
            int groupSort = currentSortOrder;
            ActiveRectClip outerClip = new(false, Vector4.Zero, Vector2.Zero, SKMatrix.Identity, SKMatrix.Identity);
            if (pushed.MaskNode != null && computedByNode.TryGetValue(pushed.MaskNode, out var maskComp))
            {
                if (masksByRect.TryGetValue(maskComp, out var maskParents))
                {
                    outerClip = BuildActiveRectClip(maskParents);
                }
            }

            int stencilDepth = activeStack.Count + 1;
            bool showGraphic = !pushed.IsRectMask2D
                && pushed.MaskNode != null
                && deferredMaskNodes.Contains(pushed.MaskNode)
                && !emittedMaskGraphicNodes.Contains(pushed.MaskNode);

            bool emitted = EmitStencilMaskQuad(
                target,
                pushed,
                outerClip,
                computedByNode,
                nodeWorldMatrices3D,
                isWorldSpace,
                Scene3DUiStencilCommandKind.PushMaskWrite,
                stencilRef: stencilDepth,
                writeColor: showGraphic,
                groupSortOrder: groupSort,
                bucket,
                canvasInfo,
                rootCanvasPathId,
                depthTest,
                worldMatrix,
                worldViewProj,
                worldAnchor,
                refPpu,
                resources,
                whiteBmp);
            if (emitted)
            {
                activeStack.Add(new ActiveStencilFrame(pushed, groupSort, outerClip));
                if (stencilDepth > target.MaxStencilDepthUsed)
                {
                    target.MaxStencilDepthUsed = stencilDepth;
                }
                if (showGraphic && pushed.MaskNode != null)
                {
                    emittedMaskGraphicNodes.Add(pushed.MaskNode);
                }
            }
        }
    }

    private static bool StencilEntriesEqual(UiMaskClipEntry a, UiMaskClipEntry b) =>
        a.IsRectMask2D == b.IsRectMask2D
        && ReferenceEquals(a.MaskNode, b.MaskNode)
        && a.LocalClipRect == b.LocalClipRect
        && a.WorldMatrix == b.WorldMatrix;

    private static bool EmitStencilMaskQuad(
        Scene3DGpuUiBatchSet target,
        UiMaskClipEntry mask,
        ActiveRectClip outerRectClip,
        Dictionary<UiPreviewNode, UiPreviewComputedRect> computedByNode,
        Dictionary<UiPreviewNode, Matrix4x4>? nodeWorldMatrices3D,
        bool isWorldSpace,
        Scene3DUiStencilCommandKind cmd,
        int stencilRef,
        bool writeColor,
        int groupSortOrder,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        float refPpu,
        UiPreviewResourceBank resources,
        SKBitmap whiteBmp)
    {
        Matrix4x4? w3d = null;
        if (mask.MaskNode != null && nodeWorldMatrices3D != null && nodeWorldMatrices3D.TryGetValue(mask.MaskNode, out var mat3d))
        {
            w3d = mat3d;
        }
        var xform = new NodeTransformContext(mask.WorldMatrix, w3d, isWorldSpace);

        string texKey = WhiteTextureKey;
        SKBitmap texBmp = whiteBmp;
        int startIndex = target.Indices.Count;
        var rect = mask.LocalClipRect;
        float alphaMult = 1f;
        if (mask.MaskNode != null && computedByNode.TryGetValue(mask.MaskNode, out var mc))
        {
            alphaMult = mc.EffectiveAlpha;
        }

        if (!mask.IsRectMask2D && mask.MaskNode?.Image != null)
        {
            var img = mask.MaskNode.Image;
            var color = ToVec4(img.Color, writeColor ? alphaMult : 1f);
            bool hasSprite = !string.IsNullOrEmpty(img.ResourceKey) && resources.TryGetBitmap(img.ResourceKey, out var sprBmp) && sprBmp is { Width: > 0, Height: > 0 };
            if (hasSprite)
            {
                texKey = img.ResourceKey!;
                texBmp = resources.TryGetBitmap(img.ResourceKey, out var sb) && sb != null ? sb : whiteBmp;
            }

            var dst = rect;
            if (img.PreserveAspect && hasSprite && (img.ImageType == 0 || img.ImageType == 3))
            {
                dst = FitPreserveAspect(dst, texBmp.Width, texBmp.Height);
            }

            if (hasSprite && img.ImageType == 1)
            {
                AppendSlicedQuads(target, xform, dst, texBmp.Width, texBmp.Height, img.SpriteBorder, ComputePpuScale(refPpu, img), img.FillCenter, color, outerRectClip);
            }
            else if (hasSprite && img.ImageType == 2)
            {
                AppendTiledQuads(target, xform, dst, texBmp.Width, texBmp.Height, img.SpriteBorder, ComputePpuScale(refPpu, img), img.FillCenter, color, outerRectClip);
            }
            else if (img.ImageType == 3 && img.FillAmount < 0.9999f)
            {
                if (img.FillAmount > 0.0001f)
                {
                    AppendFilledQuads(target, xform, dst, img, color, outerRectClip);
                }
            }
            else
            {
                AppendTransformedQuad(target, xform, dst, new SKRect(0f, 0f, 1f, 1f), color, Vector4.Zero, outerRectClip);
            }
        }
        else if (!mask.IsRectMask2D && mask.MaskNode?.RawImage != null)
        {
            var raw = mask.MaskNode.RawImage;
            var color = ToVec4(raw.Color, writeColor ? alphaMult : 1f);
            if (!string.IsNullOrEmpty(raw.ResourceKey) && resources.TryGetBitmap(raw.ResourceKey, out var rawBmp) && rawBmp is { Width: > 0, Height: > 0 })
            {
                texKey = raw.ResourceKey!;
                texBmp = rawBmp;
            }
            var uv = raw.UvRect;
            float u0 = uv.X;
            float u1 = uv.X + (MathF.Abs(uv.Z) > 1e-4f ? uv.Z : 1f);
            float v0 = 1f - (uv.Y + (MathF.Abs(uv.W) > 1e-4f ? uv.W : 1f));
            float v1 = 1f - uv.Y;
            AppendTransformedQuad(target, xform, rect, new SKRect(u0, v0, u1, v1), color, Vector4.Zero, outerRectClip);
        }
        else
        {
            AppendTransformedQuad(target, xform, rect, new SKRect(0f, 0f, 1f, 1f), Vector4.One, Vector4.Zero, outerRectClip);
        }

        if (target.Indices.Count == startIndex)
        {
            return false;
        }

        var constants = new Scene3DUiConstants
        {
            WorldViewProj = worldViewProj,
            ClipRect = outerRectClip.Enabled ? outerRectClip.Bounds : Vector4.Zero,
            MaskSoftness = new Vector4(outerRectClip.Softness.X, outerRectClip.Softness.Y, outerRectClip.Enabled ? 1f : 0f, 1f / 255f),
            UiColor = Vector4.One,
            ModeAndRounding = Vector4.Zero,
            ElementRect = new Vector4(rect.Width, rect.Height, 0f, 1f)
        };

        target.Batches.Add(new Scene3DGpuUiBatch
        {
            Bucket = bucket,
            StartIndex = startIndex,
            IndexCount = target.Indices.Count - startIndex,
            ShaderMode = Scene3DUiShaderMode.Standard,
            SortingLayerID = canvasInfo.SortingLayerId,
            SortingOrder = groupSortOrder,
            CanvasPathId = rootCanvasPathId,
            PlaneDistance = canvasInfo.PlaneDistance,
            CameraPathId = canvasInfo.CameraPathId,
            TargetDisplay = canvasInfo.TargetDisplay,
            DepthTestEnabled = depthTest,
            DepthWriteEnabled = false,
            WriteColorEnabled = writeColor,
            StencilCommand = cmd,
            StencilRef = stencilRef,
            AlphaClipThreshold = 1f / 255f,
            TextureKey = target.RegisterBorrowedTexture(texBmp, texKey),
            Constants = constants,
            WorldMatrix = worldMatrix,
            WorldAnchorPosition = worldAnchor,
            SubmissionOrder = target.Batches.Count
        });
        return true;
    }

    private static void EmitImageBatches(
        Scene3DGpuUiBatchSet target,
        UiPreviewComputedRect computed,
        NodeTransformContext xform,
        UiPreviewImageData image,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        int stencilRef,
        ActiveRectClip rectClip,
        float refPpu,
        UiPreviewResourceBank resources,
        SKBitmap whiteBmp)
    {
        var col = ToVec4(image.Color, computed.EffectiveAlpha);
        if (col.W <= 0.001f)
        {
            return;
        }

        string texKey = WhiteTextureKey;
        SKBitmap texBmp = whiteBmp;
        bool hasSprite = resources.TryGetBitmap(image.ResourceKey, out var loadedBmp) && loadedBmp is { Width: > 0, Height: > 0 };
        if (hasSprite)
        {
            texKey = image.ResourceKey!;
            texBmp = loadedBmp!;
        }

        var dst = computed.LocalRect;
        if (image.PreserveAspect && hasSprite && (image.ImageType == 0 || image.ImageType == 3))
        {
            dst = FitPreserveAspect(dst, texBmp.Width, texBmp.Height);
        }

        int startIndex = target.Indices.Count;
        if (hasSprite && image.ImageType == 1)
        {
            AppendSlicedQuads(target, xform, dst, texBmp.Width, texBmp.Height, image.SpriteBorder, ComputePpuScale(refPpu, image), image.FillCenter, col, rectClip);
        }
        else if (hasSprite && image.ImageType == 2)
        {
            AppendTiledQuads(target, xform, dst, texBmp.Width, texBmp.Height, image.SpriteBorder, ComputePpuScale(refPpu, image), image.FillCenter, col, rectClip);
        }
        else if (image.ImageType == 3 && image.FillAmount < 0.9999f)
        {
            if (image.FillAmount <= 0.0001f)
            {
                return;
            }
            AppendFilledQuads(target, xform, dst, image, col, rectClip);
        }
        else
        {
            AppendTransformedQuad(target, xform, dst, new SKRect(0f, 0f, 1f, 1f), col, Vector4.Zero, rectClip);
        }

        if (target.Indices.Count == startIndex)
        {
            return;
        }

        var constants = CreateStandardConstants(worldViewProj, rectClip, dst.Width, dst.Height, opacity: 1f);
        target.Batches.Add(new Scene3DGpuUiBatch
        {
            Bucket = bucket,
            StartIndex = startIndex,
            IndexCount = target.Indices.Count - startIndex,
            ShaderMode = Scene3DUiShaderMode.Standard,
            SortingLayerID = canvasInfo.SortingLayerId,
            SortingOrder = sortingOrder,
            CanvasPathId = rootCanvasPathId,
            PlaneDistance = canvasInfo.PlaneDistance,
            CameraPathId = canvasInfo.CameraPathId,
            TargetDisplay = canvasInfo.TargetDisplay,
            DepthTestEnabled = depthTest,
            DepthWriteEnabled = false,
            StencilRef = stencilRef,
            TextureKey = target.RegisterBorrowedTexture(texBmp, texKey),
            Constants = constants,
            WorldMatrix = worldMatrix,
            WorldAnchorPosition = worldAnchor,
            SubmissionOrder = target.Batches.Count
        });
    }

    private static void EmitRawImageBatch(
        Scene3DGpuUiBatchSet target,
        UiPreviewComputedRect computed,
        NodeTransformContext xform,
        UiPreviewRawImageData rawImage,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        int stencilRef,
        ActiveRectClip rectClip,
        UiPreviewResourceBank resources,
        SKBitmap whiteBmp)
    {
        var col = ToVec4(rawImage.Color, computed.EffectiveAlpha);
        if (col.W <= 0.001f)
        {
            return;
        }

        string texKey = WhiteTextureKey;
        SKBitmap texBmp = whiteBmp;
        if (resources.TryGetBitmap(rawImage.ResourceKey, out var bmp) && bmp is { Width: > 0, Height: > 0 })
        {
            texKey = rawImage.ResourceKey!;
            texBmp = bmp;
        }

        var uv = rawImage.UvRect;
        float u0 = uv.X;
        float u1 = uv.X + (MathF.Abs(uv.Z) > 1e-4f ? uv.Z : 1f);
        float v0 = 1f - (uv.Y + (MathF.Abs(uv.W) > 1e-4f ? uv.W : 1f));
        float v1 = 1f - uv.Y;

        int startIndex = target.Indices.Count;
        AppendTransformedQuad(target, xform, computed.LocalRect, new SKRect(u0, v0, u1, v1), col, Vector4.Zero, rectClip);

        var constants = CreateStandardConstants(worldViewProj, rectClip, computed.LocalRect.Width, computed.LocalRect.Height, opacity: 1f);
        target.Batches.Add(new Scene3DGpuUiBatch
        {
            Bucket = bucket,
            StartIndex = startIndex,
            IndexCount = target.Indices.Count - startIndex,
            ShaderMode = Scene3DUiShaderMode.Standard,
            SortingLayerID = canvasInfo.SortingLayerId,
            SortingOrder = sortingOrder,
            CanvasPathId = rootCanvasPathId,
            PlaneDistance = canvasInfo.PlaneDistance,
            CameraPathId = canvasInfo.CameraPathId,
            TargetDisplay = canvasInfo.TargetDisplay,
            DepthTestEnabled = depthTest,
            DepthWriteEnabled = false,
            StencilRef = stencilRef,
            TextureKey = target.RegisterBorrowedTexture(texBmp, texKey),
            Constants = constants,
            WorldMatrix = worldMatrix,
            WorldAnchorPosition = worldAnchor,
            SubmissionOrder = target.Batches.Count
        });
    }

    private static void EmitLegacyTextBatches(
        Scene3DGpuUiBatchSet target,
        UiPreviewComputedRect computed,
        NodeTransformContext xform,
        UiPreviewTextData textData,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        int stencilRef,
        ActiveRectClip rectClip,
        UiPreviewResourceBank resources)
    {
        if (string.IsNullOrEmpty(textData.Text) || computed.EffectiveAlpha <= 0.001f)
        {
            return;
        }

        if (resources.TryGetBitmapFont(textData.BitmapFontResourceKey, out var bmpFont) &&
            bmpFont is { AtlasBitmap: not null, CharactersByUnicode.Count: > 0 })
        {
            var atlasBmp = bmpFont.AtlasBitmap;
            float scale = bmpFont.FontSize > 0.01f ? MathF.Max(1f, textData.FontSize) / bmpFont.FontSize : 1f;
            float lineHeight = MathF.Max(1f, bmpFont.LineSpacing * scale * MathF.Max(0.2f, textData.LineSpacing));
            float ascent = bmpFont.Ascent > 0f ? bmpFont.Ascent * scale : textData.FontSize * 0.85f;
            var col = ToVec4(textData.Color, computed.EffectiveAlpha);
            int hAlign = textData.Alignment % 3;
            int vAlign = textData.Alignment / 3;
            var lines = textData.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            float totalH = lines.Length * lineHeight;
            float curY = vAlign switch
            {
                1 => computed.LocalRect.Top + (computed.LocalRect.Height - totalH) * 0.5f,
                2 => computed.LocalRect.Bottom - totalH,
                _ => computed.LocalRect.Top
            };

            var effectiveClip = textData.VerticalOverflow == 0
                ? IntersectWithSubRectClip(rectClip, xform.CanvasMatrix, computed.LocalRect)
                : rectClip;

            int startIndex = target.Indices.Count;
            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li];
                float lineW = MeasureBitmapFontLineWidth(bmpFont, line, scale, textData.FontSize);
                float penX = hAlign switch
                {
                    1 => computed.LocalRect.Left + (computed.LocalRect.Width - lineW) * 0.5f,
                    2 => computed.LocalRect.Right - lineW,
                    _ => computed.LocalRect.Left
                };
                float baselineY = curY + ascent;
                uint prev = 0;
                bool hasPrev = false;

                for (int ci = 0; ci < line.Length; ci++)
                {
                    uint cp = line[ci];
                    if (hasPrev)
                    {
                        penX += bmpFont.GetKerning(prev, cp) * scale;
                    }
                    if (bmpFont.CharactersByUnicode.TryGetValue(cp, out var ch))
                    {
                        float dw = MathF.Abs(ch.VertWidth) * scale;
                        float dh = MathF.Abs(ch.VertHeight) * scale;
                        if (dw > 0.1f && dh > 0.1f)
                        {
                            float rawU0 = ch.UvX;
                            float rawU1 = ch.UvX + ch.UvWidth;
                            float u0 = MathF.Min(rawU0, rawU1);
                            float u1 = MathF.Max(rawU0, rawU1);
                            float v0 = 1f - MathF.Max(ch.UvY, ch.UvY + ch.UvHeight);
                            float v1 = 1f - MathF.Min(ch.UvY, ch.UvY + ch.UvHeight);
                            var dst = SKRect.Create(penX + ch.VertX * scale, baselineY - ch.VertY * scale, dw, dh);
                            AppendTransformedQuad(target, xform, dst, new SKRect(u0, v0, u1, v1), col, Vector4.Zero, effectiveClip, flippedUv: ch.Flipped);
                        }
                        penX += (ch.Advance > 0f ? ch.Advance : MathF.Abs(ch.VertWidth)) * scale;
                    }
                    else
                    {
                        penX += textData.FontSize * 0.35f;
                    }
                    prev = cp;
                    hasPrev = true;
                }
                curY += lineHeight;
            }

            if (target.Indices.Count > startIndex)
            {
                var constants = CreateStandardConstants(worldViewProj, effectiveClip, computed.LocalRect.Width, computed.LocalRect.Height, 1f);
                target.Batches.Add(new Scene3DGpuUiBatch
                {
                    Bucket = bucket,
                    StartIndex = startIndex,
                    IndexCount = target.Indices.Count - startIndex,
                    ShaderMode = Scene3DUiShaderMode.Standard,
                    SortingLayerID = canvasInfo.SortingLayerId,
                    SortingOrder = sortingOrder,
                    CanvasPathId = rootCanvasPathId,
                    PlaneDistance = canvasInfo.PlaneDistance,
                    CameraPathId = canvasInfo.CameraPathId,
                    TargetDisplay = canvasInfo.TargetDisplay,
                    DepthTestEnabled = depthTest,
                    DepthWriteEnabled = false,
                    StencilRef = stencilRef,
                    TextureKey = target.RegisterBorrowedTexture(atlasBmp, bmpFont.ResourceKey),
                    Constants = constants,
                    WorldMatrix = worldMatrix,
                    WorldAnchorPosition = worldAnchor,
                    SubmissionOrder = target.Batches.Count
                });
            }
            return;
        }

        EmitRasterizedTextQuad(
            target, computed, xform, textData.Text, textData.FontSize, textData.FontName,
            ToSkColor(textData.Color, computed.EffectiveAlpha), textData.Alignment % 3, textData.Alignment / 3,
            (textData.FontStyle & 1) != 0, (textData.FontStyle & 2) != 0,
            bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, stencilRef, rectClip);
    }

    private static void EmitTmpTextBatches(
        Scene3DGpuUiBatchSet target,
        UiPreviewComputedRect computed,
        NodeTransformContext xform,
        UiPreviewTmpTextData tmpData,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        int stencilRef,
        ActiveRectClip rectClip,
        UiPreviewResourceBank resources,
        SKBitmap whiteBmp)
    {
        if (string.IsNullOrEmpty(tmpData.Text) || computed.EffectiveAlpha <= 0.001f)
        {
            return;
        }

        resources.TryGetTmpFont(tmpData.TmpFontResourceKey, out var tmpFont);
        resources.TryGetTmpSpriteAsset(tmpData.SpriteAssetResourceKey, out var spriteAsset);
        List<UiPreviewTmpFontCacheEntry>? subMeshFonts = null;
        List<UiPreviewTmpSpriteAssetEntry>? subMeshSpriteAssets = null;
        if (tmpData.SubMeshes.Count > 0)
        {
            for (int sm = 0; sm < tmpData.SubMeshes.Count; sm++)
            {
                var sub = tmpData.SubMeshes[sm];
                if (!string.IsNullOrEmpty(sub.FontResourceKey) && resources.TryGetTmpFont(sub.FontResourceKey, out var subFont) && subFont != null)
                {
                    if (tmpFont == null)
                    {
                        tmpFont = subFont;
                    }
                    else if (!ReferenceEquals(subFont, tmpFont))
                    {
                        subMeshFonts ??= new List<UiPreviewTmpFontCacheEntry>();
                        if (!subMeshFonts.Contains(subFont)) subMeshFonts.Add(subFont);
                    }
                }
                if (sub.IsSpriteSubMesh && !string.IsNullOrEmpty(sub.SpriteAssetResourceKey) && resources.TryGetTmpSpriteAsset(sub.SpriteAssetResourceKey, out var subSprite) && subSprite != null)
                {
                    if (spriteAsset == null)
                    {
                        spriteAsset = subSprite;
                    }
                    else if (!ReferenceEquals(subSprite, spriteAsset))
                    {
                        subMeshSpriteAssets ??= new List<UiPreviewTmpSpriteAssetEntry>();
                        if (!subMeshSpriteAssets.Contains(subSprite)) subMeshSpriteAssets.Add(subSprite);
                    }
                }
            }
        }

        if (tmpFont is not { HasRenderableAtlas: true })
        {
            int hBits = tmpData.HorizontalAlignment != 0 ? tmpData.HorizontalAlignment : (tmpData.TextAlignment & 0xFF);
            int vBits = tmpData.VerticalAlignment != 0 ? tmpData.VerticalAlignment : (tmpData.TextAlignment & 0xFF00);
            int hAlign = (hBits & (2 | 32)) != 0 ? 1 : ((hBits & 4) != 0 ? 2 : 0);
            int vAlign = (vBits & (512 | 2048 | 4096)) != 0 ? 1 : ((vBits & 1024) != 0 ? 2 : 0);
            string fallbackText = tmpData.Text;
            if ((tmpData.FontStyle & (16 | 32)) != 0) fallbackText = UiCanvasPreviewRenderer.TransformNonTagText(fallbackText, toUpper: true, tmpData.RichText);
            else if ((tmpData.FontStyle & 8) != 0) fallbackText = UiCanvasPreviewRenderer.TransformNonTagText(fallbackText, toUpper: false, tmpData.RichText);
            EmitRasterizedTextQuad(
                target, computed, xform, fallbackText, tmpData.FontSize, tmpData.FontName,
                ToSkColor(tmpData.Color, computed.EffectiveAlpha), hAlign, vAlign,
                (tmpData.FontStyle & 1) != 0, (tmpData.FontStyle & 2) != 0,
                bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldViewProj, worldAnchor, stencilRef, rectClip);
            return;
        }

        string casedText = tmpData.Text;
        if ((tmpData.FontStyle & (16 | 32)) != 0) casedText = UiCanvasPreviewRenderer.TransformNonTagText(casedText, toUpper: true, tmpData.RichText);
        else if ((tmpData.FontStyle & 8) != 0) casedText = UiCanvasPreviewRenderer.TransformNonTagText(casedText, toUpper: false, tmpData.RichText);

        var contentRect = new SKRect(
            computed.LocalRect.Left + tmpData.Margin.X,
            computed.LocalRect.Top + tmpData.Margin.Y,
            computed.LocalRect.Right - tmpData.Margin.Z,
            computed.LocalRect.Bottom - tmpData.Margin.W);
        if (contentRect.Right < contentRect.Left) contentRect.Right = contentRect.Left;
        if (contentRect.Bottom < contentRect.Top) contentRect.Bottom = contentRect.Top;

        bool clipOverflow = tmpData.OverflowMode is 1 or 2 or 3 or 5;
        var effectiveClip = clipOverflow
            ? IntersectWithSubRectClip(rectClip, xform.CanvasMatrix, contentRect)
            : rectClip;

        var tokens = UiCanvasPreviewRenderer.ParseTmpRichTokens(
            casedText,
            tmpData.RichText,
            (tmpData.FontStyle & 1) != 0,
            (tmpData.FontStyle & 2) != 0,
            (tmpData.FontStyle & 4) != 0,
            (tmpData.FontStyle & 64) != 0,
            spriteAsset,
            subMeshSpriteAssets);

        float baseFontSize = MathF.Max(1f, tmpData.FontSize);
        if (tmpData.EnableAutoSizing && contentRect.Width > 1f && contentRect.Height > 1f)
        {
            float lo = MathF.Max(1f, tmpData.FontSizeMin);
            float hi = MathF.Max(lo, tmpData.FontSizeMax);
            float best = lo;
            for (int iter = 0; iter < 10; iter++)
            {
                float mid = (lo + hi) * 0.5f;
                var testLines = LayoutTmpGpuLines(tokens, tmpFont, tmpData, mid, contentRect.Width, computed.EffectiveAlpha, resources, subMeshFonts);
                float totalTestH = 0f;
                float maxTestW = 0f;
                for (int li = 0; li < testLines.Count; li++)
                {
                    totalTestH += testLines[li].Height;
                    if (testLines[li].Width > maxTestW) maxTestW = testLines[li].Width;
                }
                if (totalTestH <= contentRect.Height + 0.5f && maxTestW <= contentRect.Width + 0.5f)
                {
                    best = mid;
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
            baseFontSize = best;
        }

        var lines = LayoutTmpGpuLines(tokens, tmpFont, tmpData, baseFontSize, contentRect.Width, computed.EffectiveAlpha, resources, subMeshFonts);
        if (lines.Count == 0)
        {
            return;
        }

        int hBits2 = tmpData.HorizontalAlignment != 0 ? tmpData.HorizontalAlignment : (tmpData.TextAlignment & 0xFF);
        int vBits2 = tmpData.VerticalAlignment != 0 ? tmpData.VerticalAlignment : (tmpData.TextAlignment & 0xFF00);
        int hAlign2 = (hBits2 & (2 | 32)) != 0 ? 1 : ((hBits2 & 4) != 0 ? 2 : 0);
        int vAlign2 = (vBits2 & (512 | 2048 | 4096)) != 0 ? 1 : ((vBits2 & 1024) != 0 ? 2 : 0);

        float totalH = 0f;
        for (int i = 0; i < lines.Count; i++) totalH += lines[i].Height;
        float curY = vAlign2 switch
        {
            1 => contentRect.Top + (contentRect.Height - totalH) * 0.5f,
            2 => contentRect.Bottom - totalH,
            _ => contentRect.Top
        };

        float charSpacingPx = tmpData.CharacterSpacing * 0.01f * baseFontSize;
        var sdf = tmpData.SdfMaterial;
        TmpGpuGradient? gradient = tmpData.EnableVertexGradient
            ? new TmpGpuGradient(
                MultiplyVec4(tmpData.TopLeft, tmpData.Color, computed.EffectiveAlpha),
                MultiplyVec4(tmpData.TopRight, tmpData.Color, computed.EffectiveAlpha),
                MultiplyVec4(tmpData.BottomLeft, tmpData.Color, computed.EffectiveAlpha),
                MultiplyVec4(tmpData.BottomRight, tmpData.Color, computed.EffectiveAlpha))
            : null;

        var markVerts = new List<Scene3DUiGpuVertex>();
        var markIdxs = new List<int>();
        var decoVerts = new List<Scene3DUiGpuVertex>();
        var decoIdxs = new List<int>();
        var perSpriteQuads = new Dictionary<UiPreviewTmpSpriteAssetEntry, (List<Scene3DUiGpuVertex> Verts, List<int> Idxs)>(ReferenceEqualityComparer.Instance);
        var perAtlasQuads = new Dictionary<(string FontKey, int AtlasIndex, bool IsSdf), (UiPreviewTmpFontCacheEntry Font, SKBitmap Atlas, List<Scene3DUiGpuVertex> Verts, List<int> Idxs)>();

        for (int li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            float penX = hAlign2 switch
            {
                1 => contentRect.Left + (contentRect.Width - line.Width) * 0.5f,
                2 => contentRect.Right - line.Width,
                _ => contentRect.Left
            };
            float baselineY = curY + line.Ascent;

            for (int r = 0; r < line.Items.Count; r++)
            {
                var item = line.Items[r];

                if (item.MarkColor.HasValue && item.Width > 0.01f)
                {
                    AppendTransformedQuadInto(markVerts, markIdxs, xform, SKRect.Create(penX, curY, item.Width, line.Height), new SKRect(0f, 0f, 1f, 1f), item.MarkColor.Value, Vector4.Zero, effectiveClip, flippedUv: false);
                }

                var activeSpriteAsset = item.SpriteAsset ?? spriteAsset;
                if (item.SpriteGlyph is { } sg && activeSpriteAsset?.SpriteSheetBitmap is { } sheetBmp && sg.AtlasWidth > 0.01f && sg.AtlasHeight > 0.01f)
                {
                    float sprScale = sg.Height > 0.01f ? (item.FontSize / sg.Height) * sg.Scale : 1f;
                    float dw = MathF.Max(1f, sg.Width * sprScale);
                    float dh = MathF.Max(1f, sg.Height * sprScale);
                    float srcT = sheetBmp.Height - sg.AtlasY - sg.AtlasHeight;
                    var dst = SKRect.Create(penX + sg.BearingX * sprScale, baselineY - sg.BearingY * sprScale, dw, dh);
                    var uvRect = new SKRect(sg.AtlasX / sheetBmp.Width, srcT / sheetBmp.Height, (sg.AtlasX + sg.AtlasWidth) / sheetBmp.Width, (srcT + sg.AtlasHeight) / sheetBmp.Height);
                    if (!perSpriteQuads.TryGetValue(activeSpriteAsset, out var sprGroup))
                    {
                        sprGroup = (new List<Scene3DUiGpuVertex>(16), new List<int>(24));
                        perSpriteQuads[activeSpriteAsset] = sprGroup;
                    }
                    AppendTransformedQuadInto(sprGroup.Verts, sprGroup.Idxs, xform, dst, uvRect, item.Color, Vector4.Zero, effectiveClip, flippedUv: false);
                    penX += item.Width;
                    continue;
                }

                float runStartX = penX;
                float boldBias = item.Bold ? MathF.Max(0f, sdf.WeightBold * 0.1f) : 0f;
                UiPreviewTmpFontCacheEntry? prevFont = null;
                uint prevGlyphIdx = 0;
                uint prevUnicode = 0;

                for (int ci = 0; ci < item.Text.Length; ci++)
                {
                    uint cp = item.Text[ci];
                    if (char.IsHighSurrogate(item.Text[ci]) && ci + 1 < item.Text.Length && char.IsLowSurrogate(item.Text[ci + 1]))
                    {
                        cp = (uint)char.ConvertToUtf32(item.Text[ci], item.Text[ci + 1]);
                        ci++;
                    }

                    if (!TryResolveTmpGlyph(tmpFont, cp, resources, out var glyphFont, out var g, secondaryFonts: subMeshFonts) || glyphFont == null)
                    {
                        penX += item.FontSize * 0.30f + charSpacingPx;
                        prevFont = null;
                        continue;
                    }

                    float s = (item.FontSize / MathF.Max(1e-4f, glyphFont.PointSize)) * (g.Scale > 0f ? g.Scale : 1f);
                    float adjXPlace = 0f;
                    float adjYPlace = 0f;
                    if (tmpData.EnableKerning && ReferenceEquals(prevFont, glyphFont) &&
                        glyphFont.TryGetPairAdjustment(prevGlyphIdx, g.GlyphIndex, prevUnicode, cp, out var pair))
                    {
                        penX += (pair.FirstXAdvance + pair.SecondXAdvance) * s;
                        adjXPlace = pair.SecondXPlacement * s;
                        adjYPlace = pair.SecondYPlacement * s;
                    }

                    var sdfBmp = glyphFont.GetSdfAtlasPage(g.AtlasIndex);
                    var atlasBmp = sdfBmp ?? glyphFont.GetAlphaAtlasPage(g.AtlasIndex);
                    if (atlasBmp != null && g.AtlasWidth > 0.01f && g.AtlasHeight > 0.01f && g.Width > 0.01f && g.Height > 0.01f)
                    {
                        bool isSdfPage = sdfBmp != null;
                        var groupKey = (glyphFont.ResourceKey, g.AtlasIndex, isSdfPage);
                        if (!perAtlasQuads.TryGetValue(groupKey, out var group))
                        {
                            group = (glyphFont, atlasBmp, new List<Scene3DUiGpuVertex>(64), new List<int>(96));
                            perAtlasQuads[groupKey] = group;
                        }

                        float atlasW = MathF.Max(1f, atlasBmp.Width);
                        float atlasH = MathF.Max(1f, atlasBmp.Height);
                        float bleed = MathF.Min(glyphFont.AtlasPadding, isSdfPage ? MathF.Max(glyphFont.AtlasPadding, 2f) : 1.5f);

                        float rawL = g.AtlasX;
                        float rawR = g.AtlasX + g.AtlasWidth;
                        float rawT = atlasH - g.AtlasY - g.AtlasHeight;
                        float rawB = atlasH - g.AtlasY;

                        float srcL = MathF.Max(0f, rawL - bleed);
                        float srcR = MathF.Min(atlasW, rawR + bleed);
                        float srcT = MathF.Max(0f, rawT - bleed);
                        float srcB = MathF.Min(atlasH, rawB + bleed);

                        var dst = SKRect.Create(
                            penX + adjXPlace + (g.HorizontalBearingX - (rawL - srcL)) * s,
                            baselineY - adjYPlace - (g.HorizontalBearingY + (rawT - srcT)) * s,
                            (g.Width + (rawL - srcL) + (srcR - rawR)) * s,
                            (g.Height + (rawT - srcT) + (srcB - rawB)) * s);
                        var uvRect = new SKRect(srcL / atlasW, srcT / atlasH, srcR / atlasW, srcB / atlasH);
                        float topShear = item.Italic ? (baselineY - dst.Top) * 0.22f : 0f;
                        float botShear = item.Italic ? (baselineY - dst.Bottom) * 0.22f : 0f;

                        if (item.UseGradient && gradient.HasValue)
                        {
                            float u0 = contentRect.Width > 0.01f ? (dst.Left - contentRect.Left) / contentRect.Width : 0f;
                            float u1 = contentRect.Width > 0.01f ? (dst.Right - contentRect.Left) / contentRect.Width : 1f;
                            float v0 = contentRect.Height > 0.01f ? (dst.Top - contentRect.Top) / contentRect.Height : 0f;
                            float v1 = contentRect.Height > 0.01f ? (dst.Bottom - contentRect.Top) / contentRect.Height : 1f;
                            var gVal = gradient.Value;
                            AppendTransformedQuadGradient(
                                group.Verts, group.Idxs, xform, dst, uvRect,
                                gVal.Sample(u0, v0), gVal.Sample(u1, v0), gVal.Sample(u1, v1), gVal.Sample(u0, v1),
                                new Vector4(boldBias, item.Bold ? 1f : 0f, 0f, 0f), effectiveClip, topShear, botShear);
                        }
                        else
                        {
                            AppendTransformedQuadInto(group.Verts, group.Idxs, xform, dst, uvRect, item.Color, new Vector4(boldBias, item.Bold ? 1f : 0f, 0f, 0f), effectiveClip, flippedUv: false, topShear, botShear);
                        }
                    }

                    penX += g.HorizontalAdvance * s + charSpacingPx;
                    prevFont = glyphFont;
                    prevGlyphIdx = g.GlyphIndex;
                    prevUnicode = cp;
                }

                float runWidth = penX - runStartX;
                if (runWidth > 0.01f && (item.Underline || item.Strikethrough))
                {
                    float thickness = MathF.Max(1f, item.FontSize * 0.06f);
                    if (item.Underline)
                    {
                        float uy = baselineY + item.FontSize * 0.14f;
                        AppendTransformedQuadInto(decoVerts, decoIdxs, xform, SKRect.Create(runStartX, uy - thickness * 0.5f, runWidth, thickness), new SKRect(0f, 0f, 1f, 1f), item.Color, Vector4.Zero, effectiveClip, flippedUv: false);
                    }
                    if (item.Strikethrough)
                    {
                        float sy = baselineY - item.FontSize * 0.30f;
                        AppendTransformedQuadInto(decoVerts, decoIdxs, xform, SKRect.Create(runStartX, sy - thickness * 0.5f, runWidth, thickness), new SKRect(0f, 0f, 1f, 1f), item.Color, Vector4.Zero, effectiveClip, flippedUv: false);
                    }
                }
            }

            curY += line.Height;
        }

        if (markIdxs.Count > 0)
        {
            FlushGeometryBatch(target, markVerts, markIdxs, Scene3DUiShaderMode.Standard, WhiteTextureKey, whiteBmp, false, CreateStandardConstants(worldViewProj, effectiveClip, contentRect.Width, contentRect.Height, 1f), bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldAnchor, stencilRef);
        }

        foreach (var kv in perAtlasQuads)
        {
            var (fontKey, atlasIdx, isSdfPage) = kv.Key;
            var group = kv.Value;
            if (group.Idxs.Count == 0) continue;

            var constants = new Scene3DUiConstants
            {
                WorldViewProj = worldViewProj,
                ClipRect = effectiveClip.Enabled ? effectiveClip.Bounds : Vector4.Zero,
                MaskSoftness = new Vector4(effectiveClip.Softness.X, effectiveClip.Softness.Y, effectiveClip.Enabled ? 1f : 0f, 0f),
                UiColor = Vector4.One,
                ModeAndRounding = new Vector4(isSdfPage ? 1f : 0f, 0f, 0f, bucket == Scene3DUiCanvasBucket.WorldSpace ? 1f : 0f),
                SdfParams0 = new Vector4(sdf.FaceDilate, sdf.HasOutline ? sdf.OutlineWidth : 0f, sdf.OutlineSoftness, sdf.GradientScale),
                SdfParams1 = new Vector4(group.Atlas.Width, group.Atlas.Height, sdf.ScaleRatioA, sdf.ScaleRatioC),
                SdfParams2 = new Vector4(sdf.UnderlayOffsetX, sdf.UnderlayOffsetY, sdf.UnderlayDilate, sdf.UnderlaySoftness),
                SdfOutlineColor = ToVec4(sdf.OutlineColor, 1f),
                SdfUnderlayColor = sdf.HasUnderlay ? ToVec4(sdf.UnderlayColor, 1f) : Vector4.Zero,
                ElementRect = new Vector4(contentRect.Width, contentRect.Height, 0f, 1f)
            };

            FlushGeometryBatch(target, group.Verts, group.Idxs, isSdfPage ? Scene3DUiShaderMode.SdfText : Scene3DUiShaderMode.Standard, $"{fontKey}#atlas{atlasIdx}", group.Atlas, isSdfPage, constants, bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldAnchor, stencilRef);
        }

        foreach (var kv in perSpriteQuads)
        {
            if (kv.Value.Idxs.Count > 0 && kv.Key.SpriteSheetBitmap is { } sbBmp)
            {
                FlushGeometryBatch(target, kv.Value.Verts, kv.Value.Idxs, Scene3DUiShaderMode.Standard, kv.Key.ResourceKey, sbBmp, false, CreateStandardConstants(worldViewProj, effectiveClip, contentRect.Width, contentRect.Height, 1f), bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldAnchor, stencilRef);
            }
        }

        if (decoIdxs.Count > 0)
        {
            FlushGeometryBatch(target, decoVerts, decoIdxs, Scene3DUiShaderMode.Standard, WhiteTextureKey, whiteBmp, false, CreateStandardConstants(worldViewProj, effectiveClip, contentRect.Width, contentRect.Height, 1f), bucket, canvasInfo, rootCanvasPathId, sortingOrder, depthTest, worldMatrix, worldAnchor, stencilRef);
        }
    }

    private static List<TmpGpuLine> LayoutTmpGpuLines(
        List<UiCanvasPreviewRenderer.TmpRichToken> tokens,
        UiPreviewTmpFontCacheEntry tmpFont,
        UiPreviewTmpTextData tmpData,
        float baseFontSize,
        float maxWidth,
        float effectiveAlpha,
        UiPreviewResourceBank resources,
        IReadOnlyList<UiPreviewTmpFontCacheEntry>? secondaryFonts = null)
    {
        float extraLinePx = tmpData.LineSpacing * 0.01f * baseFontSize;
        float charSpacingPx = tmpData.CharacterSpacing * 0.01f * baseFontSize;
        float defaultLineH = MathF.Max(baseFontSize * 0.6f, (tmpFont.LineHeight > 0f && tmpFont.PointSize > 0f
            ? tmpFont.LineHeight * (baseFontSize / tmpFont.PointSize)
            : baseFontSize * 1.2f) + extraLinePx);
        float defaultAscent = tmpFont.AscentLine > 0f && tmpFont.PointSize > 0f
            ? tmpFont.AscentLine * (baseFontSize / tmpFont.PointSize)
            : baseFontSize * 0.85f;
        bool hasWrap = tmpData.WordWrapping && float.IsFinite(maxWidth) && maxWidth > 1f;
        var baseCol = ToVec4(tmpData.Color, effectiveAlpha);

        var lines = new List<TmpGpuLine>();
        var current = new TmpGpuLine { Height = defaultLineH, Ascent = defaultAscent };

        void FinalizeLine()
        {
            lines.Add(current);
            current = new TmpGpuLine { Height = defaultLineH, Ascent = defaultAscent };
        }

        for (int ti = 0; ti < tokens.Count; ti++)
        {
            var tok = tokens[ti];
            var sp = tok.Span;
            if (sp.IsLineBreak)
            {
                FinalizeLine();
                continue;
            }

            float itemSize = MathF.Max(1f, sp.AbsSize ?? (baseFontSize * sp.SizeMultiplier + sp.SizeDelta));
            var itemCol = sp.ColorOverride.HasValue
                ? new Vector4(sp.ColorOverride.Value.Red / 255f, sp.ColorOverride.Value.Green / 255f, sp.ColorOverride.Value.Blue / 255f, (sp.ColorOverride.Value.Alpha / 255f) * effectiveAlpha)
                : baseCol;
            if (sp.AlphaOverride.HasValue) itemCol.W = (sp.AlphaOverride.Value / 255f) * effectiveAlpha;
            Vector4? markCol = sp.MarkColor.HasValue
                ? new Vector4(sp.MarkColor.Value.Red / 255f, sp.MarkColor.Value.Green / 255f, sp.MarkColor.Value.Blue / 255f, (sp.MarkColor.Value.Alpha / 255f) * effectiveAlpha)
                : null;
            bool useGrad = tmpData.EnableVertexGradient && !sp.ColorOverride.HasValue && !sp.AlphaOverride.HasValue;

            if (tok.SpriteGlyph is { } sg)
            {
                float sprScale = sg.Height > 0.01f ? (itemSize / sg.Height) * sg.Scale : 1f;
                float sw = MathF.Max(itemSize * 0.5f, (sg.Advance > 0f ? sg.Advance : sg.Width) * sprScale) + charSpacingPx;
                if (hasWrap && current.Items.Count > 0 && current.Width + sw > maxWidth + 0.5f)
                {
                    FinalizeLine();
                }
                current.Items.Add(new TmpGpuLineItem(string.Empty, itemSize, tok.SpriteTint.HasValue ? itemCol : Vector4.One, false, sp.Bold, sp.Italic, sp.Underline, sp.Strikethrough, markCol, sg, tok.SpriteAsset, sw));
                current.Width += sw;
                continue;
            }

            if (string.IsNullOrEmpty(sp.Text)) continue;
            float runW = MeasureTmpTextWidth(tmpFont, sp.Text, itemSize, charSpacingPx, resources, tmpData.EnableKerning, secondaryFonts);
            if (!hasWrap || current.Width + runW <= maxWidth + 0.5f)
            {
                current.Items.Add(new TmpGpuLineItem(sp.Text, itemSize, itemCol, useGrad, sp.Bold, sp.Italic, sp.Underline, sp.Strikethrough, markCol, null, null, runW));
                current.Width += runW;
                continue;
            }

            // Word-wrap long spans cleanly across spaces
            int pos = 0;
            while (pos < sp.Text.Length)
            {
                int nextSpace = sp.Text.IndexOf(' ', pos);
                int end = nextSpace >= 0 ? nextSpace + 1 : sp.Text.Length;
                string word = sp.Text.Substring(pos, end - pos);
                float ww = MeasureTmpTextWidth(tmpFont, word, itemSize, charSpacingPx, resources, tmpData.EnableKerning, secondaryFonts);
                if (current.Items.Count > 0 && current.Width + ww > maxWidth + 0.5f)
                {
                    FinalizeLine();
                }
                current.Items.Add(new TmpGpuLineItem(word, itemSize, itemCol, useGrad, sp.Bold, sp.Italic, sp.Underline, sp.Strikethrough, markCol, null, null, ww));
                current.Width += ww;
                pos = end;
            }
        }

        if (current.Items.Count > 0 || lines.Count == 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    private static void FlushGeometryBatch(
        Scene3DGpuUiBatchSet target,
        List<Scene3DUiGpuVertex> verts,
        List<int> idxs,
        Scene3DUiShaderMode shaderMode,
        string textureKey,
        SKBitmap textureBmp,
        bool isSdfAlpha8,
        in Scene3DUiConstants constants,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        Vector3 worldAnchor,
        int stencilRef)
    {
        int baseVert = target.Vertices.Count;
        int startIdx = target.Indices.Count;
        target.Vertices.AddRange(verts);
        for (int i = 0; i < idxs.Count; i++)
        {
            target.Indices.Add(baseVert + idxs[i]);
        }

        target.Batches.Add(new Scene3DGpuUiBatch
        {
            Bucket = bucket,
            StartIndex = startIdx,
            IndexCount = idxs.Count,
            ShaderMode = shaderMode,
            SortingLayerID = canvasInfo.SortingLayerId,
            SortingOrder = sortingOrder,
            CanvasPathId = rootCanvasPathId,
            PlaneDistance = canvasInfo.PlaneDistance,
            CameraPathId = canvasInfo.CameraPathId,
            TargetDisplay = canvasInfo.TargetDisplay,
            DepthTestEnabled = depthTest,
            DepthWriteEnabled = false,
            StencilRef = stencilRef,
            TextureKey = target.RegisterBorrowedTexture(textureBmp, textureKey),
            TextureIsSdfAlpha8 = isSdfAlpha8,
            Constants = constants,
            WorldMatrix = worldMatrix,
            WorldAnchorPosition = worldAnchor,
            SubmissionOrder = target.Batches.Count
        });
    }

    private static void EmitRasterizedTextQuad(
        Scene3DGpuUiBatchSet target,
        UiPreviewComputedRect computed,
        NodeTransformContext xform,
        string text,
        float fontSize,
        string preferredFamily,
        SKColor color,
        int hAlign,
        int vAlign,
        bool bold,
        bool italic,
        Scene3DUiCanvasBucket bucket,
        UiPreviewCanvasSettings canvasInfo,
        long rootCanvasPathId,
        int sortingOrder,
        bool depthTest,
        in Matrix4x4 worldMatrix,
        in Matrix4x4 worldViewProj,
        Vector3 worldAnchor,
        int stencilRef,
        ActiveRectClip rectClip)
    {
        int w = Math.Max(1, (int)MathF.Ceiling(computed.LocalRect.Width));
        int h = Math.Max(1, (int)MathF.Ceiling(computed.LocalRect.Height));
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(SKColors.Transparent);
                var style = (bold, italic) switch
                {
                    (true, true) => SKFontStyle.BoldItalic,
                    (true, false) => SKFontStyle.Bold,
                    (false, true) => SKFontStyle.Italic,
                    _ => SKFontStyle.Normal
                };
                SKTypeface? ownedTypeface = !string.IsNullOrWhiteSpace(preferredFamily)
                    ? SKFontManager.Default.MatchFamily(preferredFamily, style)
                    : null;
                ownedTypeface ??= SKFontManager.Default.MatchFamily("Segoe UI", style);
                if (ReferenceEquals(ownedTypeface, SKTypeface.Default))
                {
                    ownedTypeface = null;
                }

                try
                {
                    using var skFont = new SKFont(ownedTypeface ?? SKTypeface.Default, MathF.Max(1f, fontSize)) { Edging = SKFontEdging.Antialias, Subpixel = true };
                    using var paint = new SKPaint { Color = color, IsAntialias = true };

                    var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
                    float lineH = skFont.Spacing > 0f ? skFont.Spacing : fontSize * 1.2f;
                    float totalH = lines.Length * lineH;
                    float y = vAlign switch
                    {
                        1 => (h - totalH) * 0.5f - skFont.Metrics.Ascent,
                        2 => h - totalH - skFont.Metrics.Ascent,
                        _ => -skFont.Metrics.Ascent
                    };
                    for (int li = 0; li < lines.Length; li++)
                    {
                        float tw = skFont.MeasureText(lines[li], paint);
                        float x = hAlign switch
                        {
                            1 => (w - tw) * 0.5f,
                            2 => w - tw,
                            _ => 0f
                        };
                        canvas.DrawText(lines[li], x, y, SKTextAlign.Left, skFont, paint);
                        y += lineH;
                    }
                    canvas.Flush();
                }
                finally
                {
                    ownedTypeface?.Dispose();
                }
            }
        }
        catch
        {
            bmp.Dispose();
            throw;
        }

        string texKey = $"__scene3d_ui_text_{computed.Node.GameObjectPathId}_{target.DynamicTextures.Count}";
        target.RegisterDynamicTexture(texKey, bmp);

        int startIdx = target.Indices.Count;
        AppendTransformedQuad(target, xform, computed.LocalRect, new SKRect(0f, 0f, 1f, 1f), Vector4.One, Vector4.Zero, rectClip);
        var constants = CreateStandardConstants(worldViewProj, rectClip, computed.LocalRect.Width, computed.LocalRect.Height, 1f);
        target.Batches.Add(new Scene3DGpuUiBatch
        {
            Bucket = bucket,
            StartIndex = startIdx,
            IndexCount = target.Indices.Count - startIdx,
            ShaderMode = Scene3DUiShaderMode.Standard,
            SortingLayerID = canvasInfo.SortingLayerId,
            SortingOrder = sortingOrder,
            CanvasPathId = rootCanvasPathId,
            PlaneDistance = canvasInfo.PlaneDistance,
            CameraPathId = canvasInfo.CameraPathId,
            TargetDisplay = canvasInfo.TargetDisplay,
            DepthTestEnabled = depthTest,
            DepthWriteEnabled = false,
            StencilRef = stencilRef,
            TextureKey = texKey,
            Constants = constants,
            WorldMatrix = worldMatrix,
            WorldAnchorPosition = worldAnchor,
            SubmissionOrder = target.Batches.Count
        });
    }

    private static bool TryResolveTmpGlyph(
        UiPreviewTmpFontCacheEntry primaryFont,
        uint codePoint,
        UiPreviewResourceBank resources,
        out UiPreviewTmpFontCacheEntry? resolvedFont,
        out UiPreviewTmpGlyphMetric glyph,
        HashSet<string>? visited = null,
        IReadOnlyList<UiPreviewTmpFontCacheEntry>? secondaryFonts = null)
    {
        if (primaryFont.GlyphsByUnicode.TryGetValue(codePoint, out glyph) &&
            (primaryFont.GetSdfAtlasPage(glyph.AtlasIndex) != null || primaryFont.GetAlphaAtlasPage(glyph.AtlasIndex) != null))
        {
            resolvedFont = primaryFont;
            return true;
        }

        if (primaryFont.FallbackFontResourceKeys.Count > 0)
        {
            visited ??= new HashSet<string>(StringComparer.Ordinal);
            visited.Add(primaryFont.ResourceKey);
            for (int i = 0; i < primaryFont.FallbackFontResourceKeys.Count; i++)
            {
                string fbKey = primaryFont.FallbackFontResourceKeys[i];
                if (!visited.Add(fbKey)) continue;
                if (resources.TryGetTmpFont(fbKey, out var fbFont) && fbFont != null &&
                    TryResolveTmpGlyph(fbFont, codePoint, resources, out resolvedFont, out glyph, visited))
                {
                    return true;
                }
            }
        }

        if (secondaryFonts != null && secondaryFonts.Count > 0)
        {
            visited ??= new HashSet<string>(StringComparer.Ordinal);
            visited.Add(primaryFont.ResourceKey);
            for (int i = 0; i < secondaryFonts.Count; i++)
            {
                var subFont = secondaryFonts[i];
                if (!visited.Add(subFont.ResourceKey)) continue;
                if (TryResolveTmpGlyph(subFont, codePoint, resources, out resolvedFont, out glyph, visited))
                {
                    return true;
                }
            }
        }

        resolvedFont = null;
        glyph = default;
        return false;
    }

    private static float MeasureTmpTextWidth(
        UiPreviewTmpFontCacheEntry tmpFont,
        string text,
        float fontSize,
        float charSpacingPx,
        UiPreviewResourceBank resources,
        bool enableKerning,
        IReadOnlyList<UiPreviewTmpFontCacheEntry>? secondaryFonts = null)
    {
        float w = 0f;
        UiPreviewTmpFontCacheEntry? prevFont = null;
        uint prevGlyphIdx = 0;
        uint prevUnicode = 0;
        for (int i = 0; i < text.Length; i++)
        {
            uint cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = (uint)char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            if (TryResolveTmpGlyph(tmpFont, cp, resources, out var gf, out var g, secondaryFonts: secondaryFonts) && gf != null)
            {
                float s = (fontSize / MathF.Max(1e-4f, gf.PointSize)) * (g.Scale > 0f ? g.Scale : 1f);
                if (enableKerning && ReferenceEquals(prevFont, gf) &&
                    gf.TryGetPairAdjustment(prevGlyphIdx, g.GlyphIndex, prevUnicode, cp, out var pair))
                {
                    w += (pair.FirstXAdvance + pair.SecondXAdvance) * s;
                }
                w += g.HorizontalAdvance * s + charSpacingPx;
                prevFont = gf;
                prevGlyphIdx = g.GlyphIndex;
                prevUnicode = cp;
            }
            else
            {
                w += fontSize * 0.30f + charSpacingPx;
                prevFont = null;
            }
        }
        return w;
    }

    private static float MeasureBitmapFontLineWidth(UiPreviewBitmapFontEntry bmpFont, string line, float scale, float fontSize)
    {
        float w = 0f;
        uint prev = 0;
        bool hasPrev = false;
        for (int i = 0; i < line.Length; i++)
        {
            uint cp = line[i];
            if (hasPrev) w += bmpFont.GetKerning(prev, cp) * scale;
            if (bmpFont.CharactersByUnicode.TryGetValue(cp, out var ch))
            {
                w += (ch.Advance > 0f ? ch.Advance : MathF.Abs(ch.VertWidth)) * scale;
            }
            else
            {
                w += fontSize * 0.35f;
            }
            prev = cp;
            hasPrev = true;
        }
        return w;
    }

    private static void AppendSlicedQuads(
        Scene3DGpuUiBatchSet target,
        NodeTransformContext xform,
        SKRect dst,
        int bmpW,
        int bmpH,
        AssetStudio.Vector4 border,
        float ppuScale,
        bool fillCenter,
        Vector4 color,
        ActiveRectClip rectClip)
    {
        float sL = Math.Clamp(border.X, 0f, bmpW);
        float sB = Math.Clamp(border.Y, 0f, bmpH);
        float sR = Math.Clamp(border.Z, 0f, bmpW - sL);
        float sT = Math.Clamp(border.W, 0f, bmpH - sB);

        if (sL <= 0.001f && sR <= 0.001f && sT <= 0.001f && sB <= 0.001f)
        {
            AppendTransformedQuad(target, xform, dst, new SKRect(0f, 0f, 1f, 1f), color, Vector4.Zero, rectClip);
            return;
        }

        float dL = sL * ppuScale;
        float dR = sR * ppuScale;
        float dT = sT * ppuScale;
        float dB = sB * ppuScale;

        if (dL + dR > dst.Width && (dL + dR) > 0.001f)
        {
            float k = dst.Width / (dL + dR);
            dL *= k;
            dR *= k;
        }
        if (dT + dB > dst.Height && (dT + dB) > 0.001f)
        {
            float k = dst.Height / (dT + dB);
            dT *= k;
            dB *= k;
        }

        ReadOnlySpan<float> u = stackalloc float[] { 0f, sL / bmpW, (bmpW - sR) / bmpW, 1f };
        ReadOnlySpan<float> v = stackalloc float[] { 0f, sT / bmpH, (bmpH - sB) / bmpH, 1f };
        ReadOnlySpan<float> x = stackalloc float[] { dst.Left, dst.Left + dL, dst.Right - dR, dst.Right };
        ReadOnlySpan<float> y = stackalloc float[] { dst.Top, dst.Top + dT, dst.Bottom - dB, dst.Bottom };

        for (int row = 0; row < 3; row++)
        {
            if (y[row + 1] - y[row] <= 0.001f) continue;
            for (int col = 0; col < 3; col++)
            {
                if (row == 1 && col == 1 && !fillCenter) continue;
                if (x[col + 1] - x[col] <= 0.001f) continue;
                AppendTransformedQuad(target, xform, new SKRect(x[col], y[row], x[col + 1], y[row + 1]), new SKRect(u[col], v[row], u[col + 1], v[row + 1]), color, Vector4.Zero, rectClip);
            }
        }
    }

    private static void AppendTiledQuads(
        Scene3DGpuUiBatchSet target,
        NodeTransformContext xform,
        SKRect dst,
        int bmpW,
        int bmpH,
        AssetStudio.Vector4 border,
        float ppuScale,
        bool fillCenter,
        Vector4 color,
        ActiveRectClip rectClip)
    {
        float safePpu = float.IsFinite(ppuScale) && ppuScale > 1e-4f ? ppuScale : 1f;
        float sL = Math.Clamp(border.X, 0f, bmpW);
        float sB = Math.Clamp(border.Y, 0f, bmpH);
        float sR = Math.Clamp(border.Z, 0f, bmpW - sL);
        float sT = Math.Clamp(border.W, 0f, bmpH - sB);

        float dL = sL * safePpu;
        float dR = sR * safePpu;
        float dT = sT * safePpu;
        float dB = sB * safePpu;
        if (dL + dR > dst.Width && (dL + dR) > 0.001f)
        {
            float k = dst.Width / (dL + dR);
            dL *= k;
            dR *= k;
        }
        if (dT + dB > dst.Height && (dT + dB) > 0.001f)
        {
            float k = dst.Height / (dT + dB);
            dT *= k;
            dB *= k;
        }

        ReadOnlySpan<float> srcX = stackalloc float[] { 0f, sL, bmpW - sR, bmpW };
        ReadOnlySpan<float> srcY = stackalloc float[] { 0f, sT, bmpH - sB, bmpH };
        ReadOnlySpan<float> dstX = stackalloc float[] { dst.Left, dst.Left + dL, dst.Right - dR, dst.Right };
        ReadOnlySpan<float> dstY = stackalloc float[] { dst.Top, dst.Top + dT, dst.Bottom - dB, dst.Bottom };

        for (int row = 0; row < 3; row++)
        {
            if (dstY[row + 1] - dstY[row] <= 0.001f || srcY[row + 1] - srcY[row] <= 0.001f) continue;
            for (int col = 0; col < 3; col++)
            {
                if (row == 1 && col == 1 && !fillCenter) continue;
                if (dstX[col + 1] - dstX[col] <= 0.001f || srcX[col + 1] - srcX[col] <= 0.001f) continue;

                float u0 = srcX[col] / bmpW;
                float u1 = srcX[col + 1] / bmpW;
                float v0 = srcY[row] / bmpH;
                float v1 = srcY[row + 1] / bmpH;
                bool tileX = col == 1;
                bool tileY = row == 1;
                float stepW = tileX ? MathF.Max(1f, (srcX[col + 1] - srcX[col]) * safePpu) : (dstX[col + 1] - dstX[col]);
                float stepH = tileY ? MathF.Max(1f, (srcY[row + 1] - srcY[row]) * safePpu) : (dstY[row + 1] - dstY[row]);

                for (float y = dstY[row]; y < dstY[row + 1] - 0.001f; y += stepH)
                {
                    float yEnd = MathF.Min(dstY[row + 1], y + stepH);
                    float ty = (yEnd - y) / stepH;
                    float tv1 = tileY ? v0 + (v1 - v0) * ty : v1;
                    for (float x = dstX[col]; x < dstX[col + 1] - 0.001f; x += stepW)
                    {
                        float xEnd = MathF.Min(dstX[col + 1], x + stepW);
                        float tx = (xEnd - x) / stepW;
                        float tu1 = tileX ? u0 + (u1 - u0) * tx : u1;
                        AppendTransformedQuad(target, xform, new SKRect(x, y, xEnd, yEnd), new SKRect(u0, v0, tu1, tv1), color, Vector4.Zero, rectClip);
                    }
                }
            }
        }
    }

    private static SKPoint IntersectRayWithRect(SKPoint origin, float angleRad, SKRect rect)
    {
        float dx = MathF.Cos(angleRad);
        float dy = MathF.Sin(angleRad);
        float bestT = float.PositiveInfinity;

        if (MathF.Abs(dx) > 1e-6f)
        {
            float tx = dx > 0f ? (rect.Right - origin.X) / dx : (rect.Left - origin.X) / dx;
            if (tx >= 0f && tx < bestT) bestT = tx;
        }
        if (MathF.Abs(dy) > 1e-6f)
        {
            float ty = dy > 0f ? (rect.Bottom - origin.Y) / dy : (rect.Top - origin.Y) / dy;
            if (ty >= 0f && ty < bestT) bestT = ty;
        }

        if (!float.IsFinite(bestT))
        {
            return origin;
        }

        return new SKPoint(
            Math.Clamp(origin.X + dx * bestT, rect.Left, rect.Right),
            Math.Clamp(origin.Y + dy * bestT, rect.Top, rect.Bottom));
    }

    private static void AppendFilledQuads(
        Scene3DGpuUiBatchSet target,
        NodeTransformContext xform,
        SKRect dst,
        UiPreviewImageData image,
        Vector4 color,
        ActiveRectClip rectClip)
    {
        float amount = Math.Clamp(image.FillAmount, 0f, 1f);
        if (image.FillMethod == 0)
        {
            float w = dst.Width * amount;
            var sub = image.FillOrigin == 1
                ? new SKRect(dst.Right - w, dst.Top, dst.Right, dst.Bottom)
                : new SKRect(dst.Left, dst.Top, dst.Left + w, dst.Bottom);
            float u0 = image.FillOrigin == 1 ? 1f - amount : 0f;
            float u1 = image.FillOrigin == 1 ? 1f : amount;
            AppendTransformedQuad(target, xform, sub, new SKRect(u0, 0f, u1, 1f), color, Vector4.Zero, rectClip);
            return;
        }
        if (image.FillMethod == 1)
        {
            float h = dst.Height * amount;
            var sub = image.FillOrigin == 1
                ? new SKRect(dst.Left, dst.Top, dst.Right, dst.Top + h)
                : new SKRect(dst.Left, dst.Bottom - h, dst.Right, dst.Bottom);
            float v0 = image.FillOrigin == 1 ? 0f : 1f - amount;
            float v1 = image.FillOrigin == 1 ? amount : 1f;
            AppendTransformedQuad(target, xform, sub, new SKRect(0f, v0, 1f, v1), color, Vector4.Zero, rectClip);
            return;
        }

        float cx = dst.MidX;
        float cy = dst.MidY;
        float startRad;
        float sweepRad;
        switch (image.FillMethod)
        {
            case 2:
                (cx, cy, startRad) = image.FillOrigin switch
                {
                    1 => (dst.Left, dst.Top, image.FillClockwise ? 0f : MathF.PI * 0.5f),
                    2 => (dst.Right, dst.Top, image.FillClockwise ? MathF.PI * 0.5f : MathF.PI),
                    3 => (dst.Right, dst.Bottom, image.FillClockwise ? MathF.PI : MathF.PI * 1.5f),
                    _ => (dst.Left, dst.Bottom, image.FillClockwise ? -MathF.PI * 0.5f : 0f)
                };
                sweepRad = (image.FillClockwise ? MathF.PI * 0.5f : -MathF.PI * 0.5f) * amount;
                break;
            case 3:
                (cx, cy, startRad) = image.FillOrigin switch
                {
                    1 => (dst.Left, dst.MidY, image.FillClockwise ? -MathF.PI * 0.5f : MathF.PI * 0.5f),
                    2 => (dst.MidX, dst.Top, image.FillClockwise ? 0f : MathF.PI),
                    3 => (dst.Right, dst.MidY, image.FillClockwise ? MathF.PI * 0.5f : MathF.PI * 1.5f),
                    _ => (dst.MidX, dst.Bottom, image.FillClockwise ? -MathF.PI : 0f)
                };
                sweepRad = (image.FillClockwise ? MathF.PI : -MathF.PI) * amount;
                break;
            default:
                startRad = image.FillOrigin switch
                {
                    1 => 0f,
                    2 => -MathF.PI * 0.5f,
                    3 => MathF.PI,
                    _ => MathF.PI * 0.5f
                };
                sweepRad = (image.FillClockwise ? MathF.PI * 2f : -MathF.PI * 2f) * amount;
                break;
        }

        var origin = new SKPoint(cx, cy);
        var sortedAngles = new List<float> { startRad, startRad + sweepRad };
        ReadOnlySpan<SKPoint> corners = stackalloc SKPoint[]
        {
            new(dst.Left, dst.Top),
            new(dst.Right, dst.Top),
            new(dst.Right, dst.Bottom),
            new(dst.Left, dst.Bottom)
        };
        float dirSign = sweepRad >= 0f ? 1f : -1f;
        float absSweep = MathF.Abs(sweepRad);
        for (int ci = 0; ci < 4; ci++)
        {
            float cdx = corners[ci].X - cx;
            float cdy = corners[ci].Y - cy;
            if (cdx * cdx + cdy * cdy <= 1e-6f) continue;
            float cAngle = MathF.Atan2(cdy, cdx);
            float delta = (cAngle - startRad) * dirSign;
            while (delta < 0f) delta += MathF.PI * 2f;
            while (delta >= MathF.PI * 2f) delta -= MathF.PI * 2f;
            if (delta > 1e-4f && delta < absSweep - 1e-4f)
            {
                sortedAngles.Add(startRad + delta * dirSign);
            }
        }
        sortedAngles.Sort((a, b) => ((a - startRad) * dirSign).CompareTo((b - startRad) * dirSign));

        for (int i = 0; i + 1 < sortedAngles.Count; i++)
        {
            var p1 = IntersectRayWithRect(origin, sortedAngles[i], dst);
            var p2 = IntersectRayWithRect(origin, sortedAngles[i + 1], dst);
            AppendTransformedTriangle(target, xform, dst, origin, p1, p2, color, rectClip);
        }
    }

    private static void AppendTransformedTriangle(
        Scene3DGpuUiBatchSet target,
        NodeTransformContext xform,
        SKRect bounds,
        SKPoint p0,
        SKPoint p1,
        SKPoint p2,
        Vector4 color,
        ActiveRectClip rectClip)
    {
        int baseIdx = target.Vertices.Count;
        float invW = 1f / MathF.Max(1e-4f, bounds.Width);
        float invH = 1f / MathF.Max(1e-4f, bounds.Height);
        foreach (var p in new[] { p0, p1, p2 })
        {
            var pos3d = xform.MapPoint(p.X, p.Y);
            var cp = xform.MapCanvasPointForClip(p.X, p.Y);
            var clipPos = rectClip.Enabled ? rectClip.InverseSpaceMatrix.MapPoint(cp) : cp;
            target.Vertices.Add(new Scene3DUiGpuVertex
            {
                Position = pos3d,
                Uv0 = new Vector2((p.X - bounds.Left) * invW, (p.Y - bounds.Top) * invH),
                ClipPos = new Vector2(clipPos.X, clipPos.Y),
                Color = color,
                Extra = Vector4.Zero
            });
        }
        target.Indices.Add(baseIdx);
        target.Indices.Add(baseIdx + 1);
        target.Indices.Add(baseIdx + 2);
    }

    private static void AppendTransformedQuad(
        Scene3DGpuUiBatchSet target,
        NodeTransformContext xform,
        SKRect dst,
        SKRect uv,
        Vector4 color,
        Vector4 extra,
        ActiveRectClip rectClip,
        bool flippedUv = false)
    {
        AppendTransformedQuadInto(target.Vertices, target.Indices, xform, dst, uv, color, extra, rectClip, flippedUv);
    }

    private static void AppendTransformedQuadInto(
        List<Scene3DUiGpuVertex> verts,
        List<int> idxs,
        NodeTransformContext xform,
        SKRect dst,
        SKRect uv,
        Vector4 color,
        Vector4 extra,
        ActiveRectClip rectClip,
        bool flippedUv,
        float topShearOffsetX = 0f,
        float botShearOffsetX = 0f)
    {
        Vector2 uv0 = flippedUv ? new Vector2(uv.Right, uv.Bottom) : new Vector2(uv.Left, uv.Top);
        Vector2 uv1 = flippedUv ? new Vector2(uv.Right, uv.Top) : new Vector2(uv.Right, uv.Top);
        Vector2 uv2 = flippedUv ? new Vector2(uv.Left, uv.Top) : new Vector2(uv.Right, uv.Bottom);
        Vector2 uv3 = flippedUv ? new Vector2(uv.Left, uv.Bottom) : new Vector2(uv.Left, uv.Bottom);

        AppendQuadCorners(verts, idxs, xform, dst, uv0, uv1, uv2, uv3, color, color, color, color, extra, rectClip, topShearOffsetX, botShearOffsetX);
    }

    private static void AppendTransformedQuadGradient(
        List<Scene3DUiGpuVertex> verts,
        List<int> idxs,
        NodeTransformContext xform,
        SKRect dst,
        SKRect uv,
        Vector4 c0,
        Vector4 c1,
        Vector4 c2,
        Vector4 c3,
        Vector4 extra,
        ActiveRectClip rectClip,
        float topShearOffsetX = 0f,
        float botShearOffsetX = 0f)
    {
        AppendQuadCorners(
            verts, idxs, xform, dst,
            new Vector2(uv.Left, uv.Top), new Vector2(uv.Right, uv.Top), new Vector2(uv.Right, uv.Bottom), new Vector2(uv.Left, uv.Bottom),
            c0, c1, c2, c3, extra, rectClip, topShearOffsetX, botShearOffsetX);
    }

    private static void AppendQuadCorners(
        List<Scene3DUiGpuVertex> verts,
        List<int> idxs,
        NodeTransformContext xform,
        SKRect dst,
        Vector2 uv0,
        Vector2 uv1,
        Vector2 uv2,
        Vector2 uv3,
        Vector4 c0,
        Vector4 c1,
        Vector4 c2,
        Vector4 c3,
        Vector4 extra,
        ActiveRectClip rectClip,
        float topShearOffsetX = 0f,
        float botShearOffsetX = 0f)
    {
        var p0 = xform.MapPoint(dst.Left + topShearOffsetX, dst.Top);
        var p1 = xform.MapPoint(dst.Right + topShearOffsetX, dst.Top);
        var p2 = xform.MapPoint(dst.Right + botShearOffsetX, dst.Bottom);
        var p3 = xform.MapPoint(dst.Left + botShearOffsetX, dst.Bottom);

        var cp0 = xform.MapCanvasPointForClip(dst.Left + topShearOffsetX, dst.Top);
        var cp1 = xform.MapCanvasPointForClip(dst.Right + topShearOffsetX, dst.Top);
        var cp2 = xform.MapCanvasPointForClip(dst.Right + botShearOffsetX, dst.Bottom);
        var cp3 = xform.MapCanvasPointForClip(dst.Left + botShearOffsetX, dst.Bottom);

        var cl0 = rectClip.Enabled ? rectClip.InverseSpaceMatrix.MapPoint(cp0) : cp0;
        var cl1 = rectClip.Enabled ? rectClip.InverseSpaceMatrix.MapPoint(cp1) : cp1;
        var cl2 = rectClip.Enabled ? rectClip.InverseSpaceMatrix.MapPoint(cp2) : cp2;
        var cl3 = rectClip.Enabled ? rectClip.InverseSpaceMatrix.MapPoint(cp3) : cp3;

        int baseIdx = verts.Count;
        verts.Add(new Scene3DUiGpuVertex { Position = p0, Uv0 = uv0, ClipPos = new Vector2(cl0.X, cl0.Y), Color = c0, Extra = extra });
        verts.Add(new Scene3DUiGpuVertex { Position = p1, Uv0 = uv1, ClipPos = new Vector2(cl1.X, cl1.Y), Color = c1, Extra = extra });
        verts.Add(new Scene3DUiGpuVertex { Position = p2, Uv0 = uv2, ClipPos = new Vector2(cl2.X, cl2.Y), Color = c2, Extra = extra });
        verts.Add(new Scene3DUiGpuVertex { Position = p3, Uv0 = uv3, ClipPos = new Vector2(cl3.X, cl3.Y), Color = c3, Extra = extra });

        idxs.Add(baseIdx);
        idxs.Add(baseIdx + 1);
        idxs.Add(baseIdx + 2);
        idxs.Add(baseIdx);
        idxs.Add(baseIdx + 2);
        idxs.Add(baseIdx + 3);
    }

    private static Scene3DUiConstants CreateStandardConstants(in Matrix4x4 worldViewProj, ActiveRectClip rectClip, float width, float height, float opacity)
    {
        return new Scene3DUiConstants
        {
            WorldViewProj = worldViewProj,
            ClipRect = rectClip.Enabled ? rectClip.Bounds : Vector4.Zero,
            MaskSoftness = new Vector4(rectClip.Softness.X, rectClip.Softness.Y, rectClip.Enabled ? 1f : 0f, 0f),
            UiColor = Vector4.One,
            ModeAndRounding = Vector4.Zero,
            ElementRect = new Vector4(width, height, 0f, opacity)
        };
    }

    private static float ComputePpuScale(float refPpu, UiPreviewImageData image)
    {
        float mult = image.PixelsPerUnitMultiplier > 0.0001f && float.IsFinite(image.PixelsPerUnitMultiplier) ? image.PixelsPerUnitMultiplier : 1f;
        float scale = (refPpu > 0f && image.SpritePixelsPerUnit > 0f)
            ? (refPpu / (image.SpritePixelsPerUnit * mult))
            : (1f / mult);
        return float.IsFinite(scale) && scale > 0.0001f ? scale : 1f;
    }

    private static SKRect FitPreserveAspect(SKRect bounds, float srcW, float srcH)
    {
        if (srcW <= 0f || srcH <= 0f || bounds.Width <= 0f || bounds.Height <= 0f) return bounds;
        float sa = srcW / srcH;
        float ra = bounds.Width / bounds.Height;
        if (ra > sa)
        {
            float w = bounds.Height * sa;
            float dx = (bounds.Width - w) * 0.5f;
            return new SKRect(bounds.Left + dx, bounds.Top, bounds.Left + dx + w, bounds.Bottom);
        }
        float h = bounds.Width / sa;
        float dy = (bounds.Height - h) * 0.5f;
        return new SKRect(bounds.Left, bounds.Top + dy, bounds.Right, bounds.Top + dy + h);
    }

    private static Vector4 ToVec4(AssetStudio.Color c, float alphaMult) => new(
        float.IsFinite(c.R) ? Math.Clamp(c.R, 0f, 1f) : 0f,
        float.IsFinite(c.G) ? Math.Clamp(c.G, 0f, 1f) : 0f,
        float.IsFinite(c.B) ? Math.Clamp(c.B, 0f, 1f) : 0f,
        float.IsFinite(c.A) ? Math.Clamp(c.A * alphaMult, 0f, 1f) : 0f);

    private static Vector4 MultiplyVec4(AssetStudio.Color a, AssetStudio.Color b, float alphaMult) => new(
        Math.Clamp(a.R * b.R, 0f, 1f),
        Math.Clamp(a.G * b.G, 0f, 1f),
        Math.Clamp(a.B * b.B, 0f, 1f),
        Math.Clamp(a.A * b.A * alphaMult, 0f, 1f));

    private static SKColor ToSkColor(AssetStudio.Color c, float alphaMult) => new(
        (byte)Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.A * alphaMult * 255f), 0, 255));
}
