#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Threading;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Optional lazy/cross-bundle delegates supplied by the host so UI preview only resolves
/// assets referenced inside the inspected UI subtree without forcing a full-project load.
/// </summary>
public sealed record UiAssetResolver(
    Func<SerializedFile, int, long, AssetStudio.Object?>? ResolvePPtrObject = null,
    Func<MonoBehaviour, OrderedDictionary?>? ReadMonoBehaviourFields = null,
    Func<AssetStudio.Object, OrderedDictionary?>? ReadObjectFields = null)
{
    public static UiAssetResolver Default { get; } = new();
}

/// <summary>
/// Builds a self-contained <see cref="UiPreviewDocument"/> from a Unity <see cref="GameObject"/>
/// or UI component (<see cref="RectTransform"/>, Canvas, CanvasGroup, CanvasRenderer, UI <see cref="MonoBehaviour"/>).
/// Supports both TypeTree-rich bundles and stripped standalone Unity builds (5.x through 6000.x).
/// </summary>
public static class UiCanvasPreviewBuilder
{
    private const float RadToDeg = 180f / MathF.PI;
    private const int MaxCanPreviewScanNodes = 256;
    private const int ChildReadBatchSize = 256;

    private static readonly HashSet<string> KnownUiMonoScriptNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CanvasScaler",
        "GraphicRaycaster",
        "Image",
        "RawImage",
        "Text",
        "TextMeshProUGUI",
        "TextMeshPro",
        "TMP_Text",
        "Mask",
        "RectMask2D",
        "HorizontalLayoutGroup",
        "VerticalLayoutGroup",
        "GridLayoutGroup",
        "LayoutElement",
        "ContentSizeFitter",
        "AspectRatioFitter",
        "Button",
        "Toggle",
        "Slider",
        "Scrollbar",
        "ScrollRect",
        "Dropdown",
        "TMP_Dropdown",
        "InputField",
        "TMP_InputField",
        "Selectable",
        "Shadow",
        "Outline"
    };

    public static bool CanPreviewObjectAsUi(AssetStudio.Object? obj)
    {
        if (obj == null)
        {
            return false;
        }

        using var ctx = new BuildContext(UiAssetResolver.Default, CancellationToken.None);
        if (obj is GameObject go)
        {
            return CanPreviewAsUiCore(go, searchSubtree: true, searchAncestors: true, ctx);
        }

        if (obj is RectTransform)
        {
            return true;
        }

        if (obj.type is ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer)
        {
            return true;
        }

        if (obj is MonoBehaviour mb)
        {
            var scriptName = TryGetMonoScriptClassNameFast(mb, ctx);
            if (!string.IsNullOrEmpty(scriptName) && IsKnownUiScriptName(scriptName))
            {
                return true;
            }

            var ownerGo = ResolveGameObjectPPtr(mb.assetsFile, mb.m_GameObject, ctx);
            if (ownerGo != null)
            {
                return CanPreviewAsUiCore(ownerGo, searchSubtree: false, searchAncestors: true, ctx);
            }
        }

        if (obj is Transform transform)
        {
            var tGo = ResolveGameObjectPPtr(transform.assetsFile, transform.m_GameObject, ctx);
            if (tGo != null)
            {
                return CanPreviewAsUiCore(tGo, searchSubtree: true, searchAncestors: true, ctx);
            }
        }

        return false;
    }

    public static bool CanPreviewAsUi(GameObject? go, bool searchSubtree = true, bool searchAncestors = true)
    {
        if (go == null)
        {
            return false;
        }

        using var ctx = new BuildContext(UiAssetResolver.Default, CancellationToken.None);
        return CanPreviewAsUiCore(go, searchSubtree, searchAncestors, ctx);
    }

    private static bool CanPreviewAsUiCore(GameObject go, bool searchSubtree, bool searchAncestors, BuildContext ctx)
    {
        if (HasUiMarkerOnGameObject(go, ctx))
        {
            return true;
        }

        if (searchAncestors)
        {
            var current = GetTransform(go, ctx);
            var visitedAncestors = new HashSet<(SerializedFile?, long)>();
            if (current != null)
            {
                visitedAncestors.Add((current.assetsFile, current.m_PathID));
            }

            while (current != null)
            {
                if (current is RectTransform)
                {
                    return true;
                }

                var parent = ResolveTransformPPtr(current.assetsFile, current.m_Father, ctx);
                if (parent == null || !visitedAncestors.Add((parent.assetsFile, parent.m_PathID)))
                {
                    break;
                }

                if (parent is RectTransform)
                {
                    return true;
                }

                var parentGo = ResolveGameObjectPPtr(parent.assetsFile, parent.m_GameObject, ctx);
                if (parentGo != null && HasUiMarkerOnGameObject(parentGo, ctx))
                {
                    return true;
                }

                current = parent;
            }
        }

        if (searchSubtree)
        {
            var rootTransform = GetTransform(go, ctx);
            if (rootTransform != null)
            {
                var queue = new Queue<Transform>();
                var visited = new HashSet<(SerializedFile?, long)>();
                queue.Enqueue(rootTransform);
                visited.Add((rootTransform.assetsFile, rootTransform.m_PathID));
                int scanned = 0;

                while (queue.Count > 0 && scanned < MaxCanPreviewScanNodes)
                {
                    var cur = queue.Dequeue();
                    scanned++;

                    if (cur is RectTransform)
                    {
                        return true;
                    }

                    var childGo = ResolveGameObjectPPtr(cur.assetsFile, cur.m_GameObject, ctx);
                    if (childGo != null && !ReferenceEquals(childGo, go) && HasUiMarkerOnGameObject(childGo, ctx))
                    {
                        return true;
                    }

                    if (cur.m_Children != null)
                    {
                        for (int i = 0; i < cur.m_Children.Length; i++)
                        {
                            var child = ResolveTransformPPtr(cur.assetsFile, cur.m_Children[i], ctx);
                            if (child != null && visited.Add((child.assetsFile, child.m_PathID)))
                            {
                                queue.Enqueue(child);
                            }
                        }
                    }
                }
            }
        }

        return false;
    }

    public static GameObject? FindUiRootGameObject(GameObject targetGo)
    {
        return FindUiRootGameObject(targetGo, UiAssetResolver.Default);
    }

    public static GameObject? FindUiRootGameObject(GameObject targetGo, UiAssetResolver? resolver)
    {
        if (targetGo == null)
        {
            return null;
        }

        using var ctx = new BuildContext(resolver ?? UiAssetResolver.Default, CancellationToken.None);
        return FindUiRootGameObjectCore(targetGo, ctx);
    }

    private static GameObject FindUiRootGameObjectCore(GameObject targetGo, BuildContext ctx)
    {
        // Walk upward from targetGo to find the nearest enclosing Canvas,
        // while tracking the highest RectTransform ancestor for canvas-less UI prefabs.
        GameObject? topRectTransformGo = HasRectTransform(targetGo, ctx) ? targetGo : null;
        if (HasComponentOfType(targetGo, ClassIDType.Canvas, ctx))
        {
            return targetGo;
        }

        var currentTransform = GetTransform(targetGo, ctx);
        var visited = new HashSet<(SerializedFile?, long)> { (targetGo.assetsFile, targetGo.m_PathID) };

        while (currentTransform != null)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var father = ResolveTransformPPtr(currentTransform.assetsFile, currentTransform.m_Father, ctx);
            if (father == null)
            {
                break;
            }

            var parentGo = ResolveGameObjectPPtr(father.assetsFile, father.m_GameObject, ctx);
            if (parentGo == null || !visited.Add((parentGo.assetsFile, parentGo.m_PathID)))
            {
                break;
            }

            parentGo.m_Transform ??= father;

            if (HasComponentOfType(parentGo, ClassIDType.Canvas, ctx))
            {
                return parentGo;
            }

            if (father is RectTransform || HasRectTransform(parentGo, ctx))
            {
                topRectTransformGo = parentGo;
            }

            currentTransform = father;
        }

        if (topRectTransformGo != null)
        {
            return topRectTransformGo;
        }

        // If targetGo is a prefab wrapper above a Canvas, locate the first descendant Canvas via BFS.
        var rootTransform = GetTransform(targetGo, ctx);
        if (rootTransform != null)
        {
            var queue = new Queue<Transform>();
            var bfsVisited = new HashSet<(SerializedFile?, long)> { (rootTransform.assetsFile, rootTransform.m_PathID) };
            queue.Enqueue(rootTransform);
            int scanned = 0;

            while (queue.Count > 0 && scanned++ < MaxCanPreviewScanNodes)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var cur = queue.Dequeue();
                var curGo = ResolveGameObjectPPtr(cur.assetsFile, cur.m_GameObject, ctx);
                if (curGo != null)
                {
                    curGo.m_Transform ??= cur;
                    if (HasComponentOfType(curGo, ClassIDType.Canvas, ctx))
                    {
                        return curGo;
                    }
                }

                if (cur.m_Children != null)
                {
                    for (int i = 0; i < cur.m_Children.Length; i++)
                    {
                        var child = ResolveTransformPPtr(cur.assetsFile, cur.m_Children[i], ctx);
                        if (child != null && bfsVisited.Add((child.assetsFile, child.m_PathID)))
                        {
                            queue.Enqueue(child);
                        }
                    }
                }
            }
        }

        return targetGo;
    }

    public static UiPreviewDocument BuildFromObject(
        AssetStudio.Object obj,
        UiAssetResolver? resolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obj);
        cancellationToken.ThrowIfCancellationRequested();

        var activeResolver = resolver ?? UiAssetResolver.Default;

        if (obj is GameObject go)
        {
            return BuildFromGameObject(go, activeResolver, cancellationToken);
        }

        using var ctx = new BuildContext(activeResolver, cancellationToken);
        GameObject? ownerGo = null;
        if (obj is Component comp)
        {
            ownerGo = ResolveGameObjectPPtr(comp.assetsFile, comp.m_GameObject, ctx);
        }
        else if (obj.type is ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer)
        {
            ownerGo = TryResolveComponentOwnerGameObject(obj, ctx);
        }

        if (ownerGo != null)
        {
            return BuildFromGameObjectCore(ownerGo, ctx);
        }

        return new UiPreviewDocument
        {
            Title = $"{obj.type} ({obj.m_PathID})",
            SourceFileName = obj.assetsFile?.fileName ?? string.Empty,
            DiagnosticNotice = $"Could not resolve owning GameObject for {obj.type} (PathID {obj.m_PathID})."
        };
    }

    public static UiPreviewDocument BuildFromGameObject(
        GameObject targetGo,
        UiAssetResolver? resolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetGo);
        cancellationToken.ThrowIfCancellationRequested();

        var activeResolver = resolver ?? UiAssetResolver.Default;
        using var ctx = new BuildContext(activeResolver, cancellationToken);
        return BuildFromGameObjectCore(targetGo, ctx);
    }

    private static UiPreviewDocument BuildFromGameObjectCore(GameObject targetGo, BuildContext ctx)
    {
        var rootGo = FindUiRootGameObjectCore(targetGo, ctx);
        var rootNode = BuildTreeIterative(rootGo, ctx);

        var title = !string.IsNullOrWhiteSpace(rootGo.m_Name)
            ? rootGo.m_Name
            : (!string.IsNullOrWhiteSpace(targetGo.m_Name) ? targetGo.m_Name : $"Canvas ({rootGo.m_PathID})");

        long initialSelected = ctx.NodesByPathId.ContainsKey(targetGo.m_PathID)
            ? targetGo.m_PathID
            : rootNode.GameObjectPathId;

        string diagnosticNotice = ctx.BuildDiagnosticNotice();

        return new UiPreviewDocument
        {
            Title = title,
            SourceFileName = rootGo.assetsFile?.fileName ?? string.Empty,
            DiagnosticNotice = diagnosticNotice,
            Canvas = ctx.RootCanvasSettings ?? new UiPreviewCanvasSettings { HasCanvasComponent = false },
            Scaler = ctx.RootScalerSettings ?? new UiPreviewScalerSettings { HasCanvasScalerComponent = false },
            Roots = new[] { rootNode },
            NodesByPathId = ctx.NodesByPathId,
            InitialSelectedPathId = initialSelected,
            Resources = ctx.Resources,
            TotalNodeCount = ctx.TotalNodeCount,
            ImageCount = ctx.ImageCount,
            TextCount = ctx.TextCount,
            TmpTextCount = ctx.TmpTextCount,
            ResolvedSpriteCount = ctx.Resources.BitmapCount,
            ResolvedFontCount = ctx.Resources.TotalFontCount
        };
    }

    /// <summary>
    /// Converts a decoded TMP font atlas bitmap (SDF or raster/bitmap, Alpha8 or R8 channel layout)
    /// into a premultiplied white RGBA bitmap whose alpha channel encodes crisp anti-aliased glyph coverage.
    /// </summary>
    public static SKBitmap ConvertTmpAtlasToAlphaBitmap(SKBitmap rawAtlas, bool isSdf)
    {
        ArgumentNullException.ThrowIfNull(rawAtlas);
        int width = rawAtlas.Width;
        int height = rawAtlas.Height;
        if (width <= 0 || height <= 0)
        {
            return new SKBitmap(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
        }

        SKBitmap source = rawAtlas;
        SKBitmap? converted = null;
        try
        {
            if (rawAtlas.ColorType != SKColorType.Bgra8888)
            {
                converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                if (rawAtlas.CopyTo(converted, SKColorType.Bgra8888))
                {
                    source = converted;
                }
            }

            var srcPixels = source.GetPixelSpan();
            int srcRowBytes = source.RowBytes;

            // Detect whether coverage/distance lives in Alpha (Alpha8/RGBA) or Red (R8/BC4/Red-only).
            byte minA = 255;
            byte maxA = 0;
            int stepY = Math.Max(1, height / 64);
            int stepX = Math.Max(1, width / 64);
            for (int y = 0; y < height; y += stepY)
            {
                var row = srcPixels.Slice(y * srcRowBytes, width * 4);
                for (int x = 0; x < width; x += stepX)
                {
                    byte a = row[x * 4 + 3];
                    if (a < minA) minA = a;
                    if (a > maxA) maxA = a;
                }
            }

            bool useAlphaChannel = minA < maxA;
            int channelOffset = useAlphaChannel ? 3 : 2; // Bgra8888: B=0, G=1, R=2, A=3

            var dstInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var dst = new SKBitmap(dstInfo);
            try
            {
                var dstPixels = dst.GetWritablePixelSpan();
                int dstRowBytes = dst.RowBytes;

                // Precompute 256-entry LUT for fast, zero-branch conversion.
                Span<byte> lut = stackalloc byte[256];
                if (isSdf)
                {
                    for (int i = 0; i < 256; i++)
                    {
                        float sdf = i / 255f;
                        float alphaF = Math.Clamp((sdf - 0.48f) / 0.06f, 0f, 1f);
                        lut[i] = (byte)MathF.Round(alphaF * 255f);
                    }
                }
                else
                {
                    for (int i = 0; i < 256; i++)
                    {
                        lut[i] = (byte)i;
                    }
                }

                for (int y = 0; y < height; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcRowBytes, width * 4);
                    var dstRow = dstPixels.Slice(y * dstRowBytes, width * 4);
                    for (int x = 0; x < width; x++)
                    {
                        int off = x * 4;
                        byte a = lut[srcRow[off + channelOffset]];
                        // Premultiplied white: B=a, G=a, R=a, A=a
                        dstRow[off + 0] = a;
                        dstRow[off + 1] = a;
                        dstRow[off + 2] = a;
                        dstRow[off + 3] = a;
                    }
                }

                GC.KeepAlive(source);
                GC.KeepAlive(dst);
                return dst;
            }
            catch
            {
                dst.Dispose();
                throw;
            }
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private sealed class BuildContext : IDisposable
    {
        private readonly Dictionary<SerializedFile, FileReader> _sharedReaders = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(SerializedFile Source, int FileId), SerializedFile> _externalFileCache = new();
        private readonly Dictionary<(SerializedFile File, long PathId), AssetStudio.Object> _sharedAssetCache = new();
        private readonly Dictionary<(SerializedFile Source, int FileId, long PathId), AssetStudio.Object?> _fallbackPPtrCache = new();
        private readonly Dictionary<(SerializedFile? Source, int FileId, long PathId), string> _monoScriptClassNameCache = new();

        public BuildContext(UiAssetResolver resolver, CancellationToken cancellationToken)
        {
            Resolver = resolver;
            CancellationToken = cancellationToken;
        }

        public UiAssetResolver Resolver { get; }
        public CancellationToken CancellationToken { get; }
        public UiPreviewResourceBank Resources { get; } = new();
        public Dictionary<long, UiPreviewNode> NodesByPathId { get; } = new();
        public HashSet<(SerializedFile?, long)> VisitedGameObjects { get; } = new();
        public HashSet<string> FailedResourceKeys { get; } = new(StringComparer.Ordinal);
        public UiPreviewCanvasSettings? RootCanvasSettings { get; set; }
        public UiPreviewScalerSettings? RootScalerSettings { get; set; }

        public int TotalNodeCount { get; set; }
        public int ImageCount { get; set; }
        public int TextCount { get; set; }
        public int TmpTextCount { get; set; }
        public int UnreadableMonoBehaviourCount { get; set; }
        public int UnresolvedSpriteCount { get; set; }
        public int UnresolvedFontCount { get; set; }

        public Dictionary<(SerializedFile File, long PathId), AssetStudio.Object> SharedAssetCache => _sharedAssetCache;
        public Dictionary<(SerializedFile Source, int FileId, long PathId), AssetStudio.Object?> FallbackPPtrCache => _fallbackPPtrCache;
        public Dictionary<(SerializedFile? Source, int FileId, long PathId), string> MonoScriptClassNameCache => _monoScriptClassNameCache;

        public FileReader? GetSharedReader(SerializedFile? sf)
        {
            if (sf?.reader == null)
            {
                return null;
            }

            if (_sharedReaders.TryGetValue(sf, out var existing))
            {
                return existing;
            }

            var cloned = sf.reader.Clone();
            _sharedReaders[sf] = cloned;
            return cloned;
        }

        public SerializedFile? ResolveTargetSerializedFile(SerializedFile? sourceFile, int fileId)
        {
            if (sourceFile == null || fileId < 0)
            {
                return null;
            }

            if (fileId == 0)
            {
                return sourceFile;
            }

            if (_externalFileCache.TryGetValue((sourceFile, fileId), out var cached))
            {
                return cached;
            }

            var probe = new PPtr<AssetStudio.Object>(fileId, 1, sourceFile);
            if (probe.TryGetAssetsFile(out var resolved) && resolved != null)
            {
                _externalFileCache[(sourceFile, fileId)] = resolved;
                return resolved;
            }

            return null;
        }

        public void CacheExternalFile(SerializedFile sourceFile, int fileId, SerializedFile resolvedFile)
        {
            if (fileId > 0)
            {
                _externalFileCache[(sourceFile, fileId)] = resolvedFile;
            }
        }

        public string BuildDiagnosticNotice()
        {
            var parts = new List<string>();
            if (UnreadableMonoBehaviourCount > 0)
            {
                parts.Add($"{UnreadableMonoBehaviourCount} UI script(s) could not be deserialized (stripped TypeTree / missing assembly).");
            }
            if (UnresolvedSpriteCount > 0)
            {
                parts.Add($"{UnresolvedSpriteCount} sprite/texture reference(s) unavailable in loaded files.");
            }
            if (UnresolvedFontCount > 0)
            {
                parts.Add($"{UnresolvedFontCount} font asset(s) using system fallback.");
            }
            return parts.Count > 0 ? string.Join(" ", parts) : string.Empty;
        }

        public void Dispose()
        {
            foreach (var reader in _sharedReaders.Values)
            {
                try
                {
                    reader.Dispose();
                }
                catch
                {
                }
            }
            _sharedReaders.Clear();
            _externalFileCache.Clear();
            _sharedAssetCache.Clear();
            _fallbackPPtrCache.Clear();
            _monoScriptClassNameCache.Clear();
        }
    }

    private sealed class TraversalFrame
    {
        public readonly UiPreviewNode Node;
        public readonly SerializedFile? ChildrenFile;
        public readonly PPtr<Transform>[] Children;
        public readonly string HierarchyPath;
        public readonly bool IsActiveInHierarchy;
        public readonly int ChildDepth;
        public int NextChildIndex;
        public Transform?[]? BatchTransforms;
        public GameObject?[]? BatchGos;
        public int BatchStartIndex;
        public int BatchCount;

        public TraversalFrame(
            UiPreviewNode node,
            SerializedFile? childrenFile,
            PPtr<Transform>[] children,
            string hierarchyPath,
            bool isActiveInHierarchy,
            int childDepth)
        {
            Node = node;
            ChildrenFile = childrenFile;
            Children = children;
            HierarchyPath = hierarchyPath;
            IsActiveInHierarchy = isActiveInHierarchy;
            ChildDepth = childDepth;
        }
    }

    private readonly struct OffsetReadItem : IComparable<OffsetReadItem>
    {
        public readonly int OriginalIndex;
        public readonly long ByteStart;
        public readonly long PathId;

        public OffsetReadItem(int originalIndex, long byteStart, long pathId)
        {
            OriginalIndex = originalIndex;
            ByteStart = byteStart;
            PathId = pathId;
        }

        public int CompareTo(OffsetReadItem other) => ByteStart.CompareTo(other.ByteStart);
    }

    private static UiPreviewNode BuildTreeIterative(GameObject rootGo, BuildContext ctx)
    {
        var rootNode = BuildSingleNode(
            rootGo,
            knownTransform: rootGo.m_Transform,
            parentPath: string.Empty,
            parentActiveInHierarchy: true,
            depth: 0,
            isRoot: true,
            ctx,
            out var rootTransform);

        if (rootTransform?.m_Children == null || rootTransform.m_Children.Length == 0)
        {
            return rootNode;
        }

        var stack = new Stack<TraversalFrame>();
        stack.Push(new TraversalFrame(
            rootNode,
            rootTransform.assetsFile,
            rootTransform.m_Children,
            rootNode.HierarchyPath,
            rootNode.IsActiveInHierarchy,
            childDepth: 1));

        while (stack.Count > 0)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var frame = stack.Peek();
            if (frame.NextChildIndex >= frame.Children.Length)
            {
                frame.BatchTransforms = null;
                frame.BatchGos = null;
                stack.Pop();
                continue;
            }

            if (frame.BatchGos == null || frame.NextChildIndex >= frame.BatchStartIndex + frame.BatchCount)
            {
                LoadChildBatch(frame, ctx);
            }

            int localIdx = frame.NextChildIndex - frame.BatchStartIndex;
            var childTransform = frame.BatchTransforms![localIdx];
            var childGo = frame.BatchGos![localIdx];
            frame.BatchTransforms[localIdx] = null;
            frame.BatchGos[localIdx] = null;
            frame.NextChildIndex++;

            if (childGo == null)
            {
                continue;
            }

            if (ctx.VisitedGameObjects.Contains((childGo.assetsFile, childGo.m_PathID)))
            {
                continue;
            }

            var childNode = BuildSingleNode(
                childGo,
                knownTransform: childTransform,
                parentPath: frame.HierarchyPath,
                parentActiveInHierarchy: frame.IsActiveInHierarchy,
                depth: frame.ChildDepth,
                isRoot: false,
                ctx,
                out var resolvedChildTransform);

            frame.Node.Children.Add(childNode);

            if (resolvedChildTransform?.m_Children is { Length: > 0 } grandChildren)
            {
                stack.Push(new TraversalFrame(
                    childNode,
                    resolvedChildTransform.assetsFile,
                    grandChildren,
                    childNode.HierarchyPath,
                    childNode.IsActiveInHierarchy,
                    childDepth: frame.ChildDepth + 1));
            }
        }

        return rootNode;
    }

    private static void LoadChildBatch(TraversalFrame frame, BuildContext ctx)
    {
        int start = frame.NextChildIndex;
        int count = Math.Min(ChildReadBatchSize, frame.Children.Length - start);
        var transforms = frame.BatchTransforms != null && frame.BatchTransforms.Length >= count
            ? frame.BatchTransforms
            : new Transform?[count];
        var gos = frame.BatchGos != null && frame.BatchGos.Length >= count
            ? frame.BatchGos
            : new GameObject?[count];

        Array.Clear(transforms, 0, count);
        Array.Clear(gos, 0, count);

        var sourceFile = frame.ChildrenFile;
        bool canBatchLocal = count >= 2 && sourceFile?.ObjectInfoDic != null && sourceFile.reader != null;

        if (canBatchLocal)
        {
            var localTransformReads = new List<OffsetReadItem>(count);
            bool transformNeedsSort = false;
            long prevOffset = -1;

            for (int i = 0; i < count; i++)
            {
                var ptr = frame.Children[start + i];
                if (ptr == null || ptr.IsNull)
                {
                    continue;
                }

                if (ptr.m_FileID == 0
                    && sourceFile!.TryGetObjectMetadata(ptr.m_PathID, out long byteStart, out _, out _, out _))
                {
                    if (byteStart < prevOffset)
                    {
                        transformNeedsSort = true;
                    }
                    prevOffset = byteStart;
                    localTransformReads.Add(new OffsetReadItem(i, byteStart, ptr.m_PathID));
                }
                else
                {
                    transforms[i] = ResolveTransformPPtr(sourceFile, ptr, ctx);
                }
            }

            if (transformNeedsSort && localTransformReads.Count > 1)
            {
                localTransformReads.Sort();
            }

            for (int k = 0; k < localTransformReads.Count; k++)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var item = localTransformReads[k];
                transforms[item.OriginalIndex] = ResolveObjectByPPtr(sourceFile, 0, item.PathId, ctx) as Transform;
            }

            var localGoReads = new List<OffsetReadItem>(count);
            bool goNeedsSort = false;
            prevOffset = -1;

            for (int i = 0; i < count; i++)
            {
                var childTr = transforms[i];
                if (childTr?.m_GameObject == null || childTr.m_GameObject.IsNull)
                {
                    continue;
                }

                var goPtr = childTr.m_GameObject;
                if (goPtr.m_FileID == 0
                    && ReferenceEquals(childTr.assetsFile, sourceFile)
                    && sourceFile!.TryGetObjectMetadata(goPtr.m_PathID, out long byteStart, out _, out _, out _))
                {
                    if (byteStart < prevOffset)
                    {
                        goNeedsSort = true;
                    }
                    prevOffset = byteStart;
                    localGoReads.Add(new OffsetReadItem(i, byteStart, goPtr.m_PathID));
                }
                else
                {
                    gos[i] = ResolveGameObjectPPtr(childTr.assetsFile, goPtr, ctx);
                }
            }

            if (goNeedsSort && localGoReads.Count > 1)
            {
                localGoReads.Sort();
            }

            for (int k = 0; k < localGoReads.Count; k++)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var item = localGoReads[k];
                gos[item.OriginalIndex] = ResolveObjectByPPtr(sourceFile, 0, item.PathId, ctx) as GameObject;
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var childTr = ResolveTransformPPtr(sourceFile, frame.Children[start + i], ctx);
                transforms[i] = childTr;
                if (childTr != null)
                {
                    gos[i] = ResolveGameObjectPPtr(childTr.assetsFile, childTr.m_GameObject, ctx);
                }
            }
        }

        frame.BatchTransforms = transforms;
        frame.BatchGos = gos;
        frame.BatchStartIndex = start;
        frame.BatchCount = count;
    }

    private static UiPreviewNode BuildSingleNode(
        GameObject go,
        Transform? knownTransform,
        string parentPath,
        bool parentActiveInHierarchy,
        int depth,
        bool isRoot,
        BuildContext ctx,
        out Transform? resolvedTransform)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        ctx.VisitedGameObjects.Add((go.assetsFile, go.m_PathID));

        string name = string.IsNullOrWhiteSpace(go.m_Name) ? $"UIObject_{go.m_PathID}" : go.m_Name;
        string hierarchyPath = string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}/{name}";
        bool isActiveSelf = go.m_IsActive;
        bool isActiveInHierarchy = parentActiveInHierarchy && isActiveSelf;

        Transform? transform = knownTransform ?? go.m_Transform;
        UiPreviewRectData? rectData = null;
        long rectTransformPathId = 0;

        if (transform is RectTransform knownRt)
        {
            rectTransformPathId = knownRt.m_PathID;
            rectData = ExtractRectTransformData(knownRt);
        }
        else if (transform != null)
        {
            rectTransformPathId = transform.m_PathID;
        }

        UiPreviewCanvasSettings? nodeCanvasSettings = null;
        UiPreviewCanvasOverrideData? nestedCanvasOverride = null;
        UiPreviewScalerSettings? nodeScalerSettings = null;
        UiPreviewCanvasGroupData? canvasGroup = null;
        UiPreviewMaskData? maskData = null;
        UiPreviewLayoutGroupData? layoutGroup = null;
        UiPreviewLayoutElementData? layoutElement = null;
        UiPreviewImageData? imageData = null;
        UiPreviewRawImageData? rawImageData = null;
        UiPreviewTextData? legacyTextData = null;
        UiPreviewTmpTextData? tmpTextData = null;
        UiPreviewGraphicEffectData? outlineEffect = null;
        UiPreviewGraphicEffectData? shadowEffect = null;

        if (go.m_Components != null)
        {
            var goFile = go.assetsFile;
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                // Skip re-reading the Transform/RectTransform already provided by parent traversal.
                if (transform != null
                    && compPtr.m_FileID == 0
                    && ReferenceEquals(goFile, transform.assetsFile)
                    && compPtr.m_PathID == transform.m_PathID)
                {
                    continue;
                }

                // Zero-allocation ClassID pre-filter: skip CanvasRenderer and other non-UI components
                // before reading a single byte from disk.
                var compTargetFile = ctx.ResolveTargetSerializedFile(goFile, compPtr.m_FileID);
                if (compTargetFile != null && compTargetFile.TryGetObjectClassId(compPtr.m_PathID, out int rawClassId))
                {
                    var cid = ClassIDTypeHelper.FromClassId(rawClassId);
                    if (cid is not (ClassIDType.RectTransform or ClassIDType.Transform or ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.MonoBehaviour))
                    {
                        continue;
                    }
                }

                var comp = ResolveObjectByPPtr(goFile, compPtr.m_FileID, compPtr.m_PathID, ctx);
                if (comp == null)
                {
                    continue;
                }

                if (comp is RectTransform rt)
                {
                    transform = rt;
                    rectTransformPathId = rt.m_PathID;
                    rectData = ExtractRectTransformData(rt);
                }
                else if (comp is Transform plainTransform && transform == null)
                {
                    transform = plainTransform;
                    rectTransformPathId = plainTransform.m_PathID;
                }
                else if (comp.type == ClassIDType.Canvas)
                {
                    var fields = ReadCanvasOrGroupFields(comp, isCanvas: true, ctx);
                    bool enabled = ReadBool(fields, "m_Enabled", true);
                    if (enabled)
                    {
                        var cs = ExtractCanvasSettings(fields, out var overrideData);
                        nodeCanvasSettings = cs;
                        if (!isRoot)
                        {
                            nestedCanvasOverride = overrideData;
                        }
                    }
                }
                else if (comp.type == ClassIDType.CanvasGroup)
                {
                    var fields = ReadCanvasOrGroupFields(comp, isCanvas: false, ctx);
                    if (ReadBool(fields, "m_Enabled", true))
                    {
                        canvasGroup = ExtractCanvasGroupData(fields);
                    }
                }
                else if (comp is MonoBehaviour mb)
                {
                    if (mb.m_Enabled == 0)
                    {
                        continue;
                    }

                    ProcessMonoBehaviourComponent(
                        mb,
                        ctx,
                        ref nodeScalerSettings,
                        ref maskData,
                        ref layoutGroup,
                        ref layoutElement,
                        ref imageData,
                        ref rawImageData,
                        ref legacyTextData,
                        ref tmpTextData,
                        ref outlineEffect,
                        ref shadowEffect);
                }
            }
        }

        if (rectData == null)
        {
            if (transform is RectTransform rtFallback)
            {
                rectTransformPathId = rtFallback.m_PathID;
                rectData = ExtractRectTransformData(rtFallback);
            }
            else if (transform != null)
            {
                rectTransformPathId = transform.m_PathID;
                rectData = new UiPreviewRectData
                {
                    AnchorMin = new Vector2(0.5f, 0.5f),
                    AnchorMax = new Vector2(0.5f, 0.5f),
                    AnchoredPosition = new Vector2(transform.m_LocalPosition.X, transform.m_LocalPosition.Y),
                    SizeDelta = Vector2.Zero,
                    Pivot = new Vector2(0.5f, 0.5f),
                    LocalPosition = transform.m_LocalPosition,
                    LocalRotationZDegrees = ExtractRotationZDegrees(transform.m_LocalRotation),
                    LocalScale = transform.m_LocalScale,
                    IsRectTransform = false
                };
            }
            else
            {
                rectData = new UiPreviewRectData { IsRectTransform = false };
            }
        }

        if (isRoot)
        {
            if (nodeCanvasSettings != null)
            {
                ctx.RootCanvasSettings = nodeCanvasSettings;
            }
            if (nodeScalerSettings != null)
            {
                ctx.RootScalerSettings = nodeScalerSettings;
            }
        }

        var node = new UiPreviewNode
        {
            GameObjectPathId = go.m_PathID,
            RectTransformPathId = rectTransformPathId,
            Name = name,
            HierarchyPath = hierarchyPath,
            IsActiveSelf = isActiveSelf,
            IsActiveInHierarchy = isActiveInHierarchy,
            Depth = depth,
            Rect = rectData,
            CanvasGroup = canvasGroup,
            NestedCanvas = nestedCanvasOverride,
            Mask = maskData,
            LayoutGroup = layoutGroup,
            LayoutElement = layoutElement,
            Image = imageData,
            RawImage = rawImageData,
            LegacyText = legacyTextData,
            TmpText = tmpTextData,
            OutlineEffect = outlineEffect,
            ShadowEffect = shadowEffect
        };

        ctx.TotalNodeCount++;
        if (imageData != null || rawImageData != null) ctx.ImageCount++;
        if (legacyTextData != null) ctx.TextCount++;
        if (tmpTextData != null) ctx.TmpTextCount++;

        if (!ctx.NodesByPathId.ContainsKey(go.m_PathID))
        {
            ctx.NodesByPathId[go.m_PathID] = node;
        }

        resolvedTransform = transform;
        return node;
    }

    private static void ProcessMonoBehaviourComponent(
        MonoBehaviour mb,
        BuildContext ctx,
        ref UiPreviewScalerSettings? scalerSettings,
        ref UiPreviewMaskData? maskData,
        ref UiPreviewLayoutGroupData? layoutGroup,
        ref UiPreviewLayoutElementData? layoutElement,
        ref UiPreviewImageData? imageData,
        ref UiPreviewRawImageData? rawImageData,
        ref UiPreviewTextData? legacyTextData,
        ref UiPreviewTmpTextData? tmpTextData,
        ref UiPreviewGraphicEffectData? outlineEffect,
        ref UiPreviewGraphicEffectData? shadowEffect)
    {
        string className = TryGetMonoScriptClassNameFast(mb, ctx);

        // Quick skip for known non-visual Unity scripts that don't affect preview rendering.
        if (IsIgnorableUiScript(className))
        {
            return;
        }

        OrderedDictionary? fields = ReadMonoBehaviourFieldsSafe(mb, ctx);
        if (fields == null)
        {
            if (IsRenderCriticalUiScript(className))
            {
                ctx.UnreadableMonoBehaviourCount++;
            }
            return;
        }

        // 1. CanvasScaler
        if (IsCanvasScaler(className, fields))
        {
            scalerSettings = ExtractCanvasScalerSettings(fields);
            return;
        }

        // 2. Mask / RectMask2D
        if (IsRectMask2D(className, fields))
        {
            maskData = new UiPreviewMaskData
            {
                IsRectMask2D = true,
                ShowMaskGraphic = true,
                Padding = ReadVector4(fields, "m_Padding", Vector4.Zero),
                Softness = ReadVector2(fields, "m_Softness", Vector2.Zero)
            };
            return;
        }

        if (IsMask(className, fields))
        {
            maskData = new UiPreviewMaskData
            {
                IsRectMask2D = false,
                ShowMaskGraphic = ReadBool(fields, "m_ShowMaskGraphic", true),
                Padding = Vector4.Zero
            };
            return;
        }

        // 3. LayoutGroups
        var lgKind = DetectLayoutGroupKind(className, fields);
        if (lgKind != UiPreviewLayoutGroupKind.None)
        {
            layoutGroup = ExtractLayoutGroupData(lgKind, fields);
            return;
        }

        // 4. LayoutElement
        if (IsLayoutElement(className, fields))
        {
            layoutElement = ExtractLayoutElementData(fields);
            return;
        }

        // 4b. uGUI Outline & Shadow (check Outline before Shadow since Outline subclasses Shadow)
        if (IsOutlineEffect(className))
        {
            outlineEffect = ExtractGraphicEffectData(fields, isOutline: true);
            return;
        }

        if (IsShadowEffect(className, fields))
        {
            shadowEffect = ExtractGraphicEffectData(fields, isOutline: false);
            return;
        }

        // 5. TextMeshProUGUI / TextMeshPro / TMP_Text (check BEFORE LegacyText and Image!)
        if (IsTmpText(className, fields))
        {
            tmpTextData = ExtractTmpTextData(mb, fields, ctx);
            return;
        }

        // 6. Legacy uGUI Text
        if (IsLegacyText(className, fields))
        {
            legacyTextData = ExtractLegacyTextData(mb, fields, ctx);
            return;
        }

        // 7. RawImage
        if (IsRawImage(className, fields))
        {
            rawImageData = ExtractRawImageData(mb, fields, ctx);
            return;
        }

        // 8. Image (including custom subclasses whose fields expose m_Sprite + m_Color)
        if (IsImage(className, fields))
        {
            imageData = ExtractImageData(mb, fields, ctx);
        }
    }

    private static UiPreviewRectData ExtractRectTransformData(RectTransform rt)
    {
        return new UiPreviewRectData
        {
            AnchorMin = SanitizeVector2(rt.m_AnchorMin, new Vector2(0.5f, 0.5f)),
            AnchorMax = SanitizeVector2(rt.m_AnchorMax, new Vector2(0.5f, 0.5f)),
            AnchoredPosition = SanitizeVector2(rt.m_AnchoredPosition, Vector2.Zero),
            SizeDelta = SanitizeVector2(rt.m_SizeDelta, Vector2.Zero),
            Pivot = SanitizeVector2(rt.m_Pivot, new Vector2(0.5f, 0.5f)),
            LocalPosition = SanitizeVector3(rt.m_LocalPosition, Vector3.Zero),
            LocalRotationZDegrees = ExtractRotationZDegrees(rt.m_LocalRotation),
            LocalScale = SanitizeVector3(rt.m_LocalScale, Vector3.One),
            IsRectTransform = true
        };
    }

    private static UiPreviewCanvasSettings ExtractCanvasSettings(IDictionary? fields, out UiPreviewCanvasOverrideData overrideData)
    {
        int renderMode = ReadInt(fields, "m_RenderMode", 0);
        int sortingOrder = ReadInt(fields, "m_SortingOrder", 0);
        bool pixelPerfect = ReadBool(fields, "m_PixelPerfect", false);
        bool overrideSorting = ReadBool(fields, "m_OverrideSorting", false);

        overrideData = new UiPreviewCanvasOverrideData
        {
            OverrideSorting = overrideSorting,
            SortingOrder = sortingOrder
        };

        return new UiPreviewCanvasSettings
        {
            RenderMode = renderMode is >= 0 and <= 2 ? renderMode : 0,
            SortingOrder = sortingOrder,
            PixelPerfect = pixelPerfect,
            HasCanvasComponent = true
        };
    }

    private static UiPreviewCanvasGroupData ExtractCanvasGroupData(IDictionary? fields)
    {
        float alpha = Math.Clamp(ReadFloat(fields, "m_Alpha", 1f), 0f, 1f);
        return new UiPreviewCanvasGroupData
        {
            Alpha = alpha,
            Interactable = ReadBool(fields, "m_Interactable", true),
            BlocksRaycasts = ReadBool(fields, "m_BlocksRaycasts", true),
            IgnoreParentGroups = ReadBool(fields, "m_IgnoreParentGroups", false)
        };
    }

    private static UiPreviewScalerSettings ExtractCanvasScalerSettings(IDictionary fields)
    {
        int scaleMode = ReadInt(fields, "m_UiScaleMode", 0);
        var refRes = ReadVector2(fields, "m_ReferenceResolution", new Vector2(1920f, 1080f));
        if (refRes.X <= 0f || refRes.Y <= 0f)
        {
            refRes = new Vector2(1920f, 1080f);
        }

        float scaleFactor = ReadFloat(fields, "m_ScaleFactor", 1f);
        if (scaleFactor <= 0f) scaleFactor = 1f;

        int screenMatchMode = ReadInt(fields, "m_ScreenMatchMode", 0);
        float match = Math.Clamp(ReadFloat(fields, "m_MatchWidthOrHeight", 0f), 0f, 1f);
        float refPpu = ReadFloat(fields, "m_ReferencePixelsPerUnit", 100f);
        if (refPpu <= 0f) refPpu = 100f;

        return new UiPreviewScalerSettings
        {
            ScaleMode = scaleMode is >= 0 and <= 2 ? scaleMode : 0,
            ReferenceResolution = refRes,
            ScaleFactor = scaleFactor,
            ScreenMatchMode = screenMatchMode is >= 0 and <= 2 ? screenMatchMode : 0,
            MatchWidthOrHeight = match,
            ReferencePixelsPerUnit = refPpu,
            HasCanvasScalerComponent = true
        };
    }

    private static UiPreviewLayoutGroupData ExtractLayoutGroupData(UiPreviewLayoutGroupKind kind, IDictionary fields)
    {
        var pad = GetNestedDictionary(fields, "m_Padding");
        float padLeft = ReadFloat(pad, "m_Left", 0f);
        float padRight = ReadFloat(pad, "m_Right", 0f);
        float padTop = ReadFloat(pad, "m_Top", 0f);
        float padBottom = ReadFloat(pad, "m_Bottom", 0f);

        float spacingX = 0f;
        float spacingY = 0f;
        if (kind == UiPreviewLayoutGroupKind.Grid)
        {
            var gridSpacing = ReadVector2(fields, "m_Spacing", Vector2.Zero);
            spacingX = gridSpacing.X;
            spacingY = gridSpacing.Y;
        }
        else
        {
            float spacing = ReadFloat(fields, "m_Spacing", 0f);
            spacingX = spacing;
            spacingY = spacing;
        }

        var cellSize = ReadVector2(fields, "m_CellSize", new Vector2(100f, 100f));
        if (cellSize.X <= 0f) cellSize.X = 100f;
        if (cellSize.Y <= 0f) cellSize.Y = 100f;

        return new UiPreviewLayoutGroupData
        {
            Kind = kind,
            PaddingLeft = padLeft,
            PaddingRight = padRight,
            PaddingTop = padTop,
            PaddingBottom = padBottom,
            SpacingX = spacingX,
            SpacingY = spacingY,
            ChildAlignment = Math.Clamp(ReadInt(fields, "m_ChildAlignment", 0), 0, 8),
            ChildControlWidth = ReadBool(fields, "m_ChildControlWidth", false),
            ChildControlHeight = ReadBool(fields, "m_ChildControlHeight", false),
            ChildForceExpandWidth = ReadBool(fields, "m_ChildForceExpandWidth", true),
            ChildForceExpandHeight = ReadBool(fields, "m_ChildForceExpandHeight", true),
            ReverseArrangement = ReadBool(fields, "m_ReverseArrangement", false),
            GridCellSize = cellSize,
            GridStartCorner = Math.Clamp(ReadInt(fields, "m_StartCorner", 0), 0, 3),
            GridStartAxis = Math.Clamp(ReadInt(fields, "m_StartAxis", 0), 0, 1),
            GridConstraint = Math.Clamp(ReadInt(fields, "m_Constraint", 0), 0, 2),
            GridConstraintCount = Math.Max(1, ReadInt(fields, "m_ConstraintCount", 2))
        };
    }

    private static UiPreviewLayoutElementData ExtractLayoutElementData(IDictionary fields)
    {
        return new UiPreviewLayoutElementData
        {
            IgnoreLayout = ReadBool(fields, "m_IgnoreLayout", false),
            MinWidth = ReadFloat(fields, "m_MinWidth", -1f),
            MinHeight = ReadFloat(fields, "m_MinHeight", -1f),
            PreferredWidth = ReadFloat(fields, "m_PreferredWidth", -1f),
            PreferredHeight = ReadFloat(fields, "m_PreferredHeight", -1f),
            FlexibleWidth = ReadFloat(fields, "m_FlexibleWidth", -1f),
            FlexibleHeight = ReadFloat(fields, "m_FlexibleHeight", -1f)
        };
    }

    private static UiPreviewGraphicEffectData ExtractGraphicEffectData(IDictionary fields, bool isOutline)
    {
        return new UiPreviewGraphicEffectData
        {
            IsOutline = isOutline,
            EffectColor = ReadColor(fields, "m_EffectColor", new Color(0f, 0f, 0f, 0.5f)),
            EffectDistance = ReadVector2(fields, "m_EffectDistance", new Vector2(1f, -1f)),
            UseGraphicAlpha = ReadBool(fields, "m_UseGraphicAlpha", true)
        };
    }

    private static UiPreviewImageData ExtractImageData(MonoBehaviour mb, IDictionary fields, BuildContext ctx)
    {
        var color = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f));
        int imageType = Math.Clamp(ReadInt(fields, "m_Type", 0), 0, 3);
        bool fillCenter = ReadBool(fields, "m_FillCenter", true);
        bool preserveAspect = ReadBool(fields, "m_PreserveAspect", false);
        int fillMethod = Math.Clamp(ReadInt(fields, "m_FillMethod", 4), 0, 4);
        float fillAmount = Math.Clamp(ReadFloat(fields, "m_FillAmount", 1f), 0f, 1f);
        int fillOrigin = ReadInt(fields, "m_FillOrigin", 0);
        bool fillClockwise = ReadBool(fields, "m_FillClockwise", true);
        float pixelsPerUnitMultiplier = ReadFloat(fields, "m_PixelsPerUnitMultiplier", 1f);
        if (!float.IsFinite(pixelsPerUnitMultiplier) || pixelsPerUnitMultiplier <= 0.0001f)
        {
            pixelsPerUnitMultiplier = 1f;
        }

        string? resourceKey = null;
        string spriteName = string.Empty;
        Vector4 spriteBorder = Vector4.Zero;
        float spritePpu = 100f;

        if (TryReadPPtr(fields, "m_Sprite", out int fileId, out long pathId) && pathId != 0)
        {
            var resolved = ResolveObjectByPPtr(mb.assetsFile, fileId, pathId, ctx, cacheInBuildScope: true);
            if (resolved is Sprite sprite)
            {
                spriteName = sprite.m_Name ?? string.Empty;
                spriteBorder = SanitizeVector4(sprite.m_Border, Vector4.Zero);
                spritePpu = sprite.m_PixelsToUnits > 0f && float.IsFinite(sprite.m_PixelsToUnits) ? sprite.m_PixelsToUnits : 100f;
                resourceKey = EnsureSpriteBitmapLoaded(sprite, ctx);
            }
            else if (resolved is Texture2D tex)
            {
                spriteName = tex.m_Name ?? string.Empty;
                resourceKey = EnsureTextureBitmapLoaded(tex, ctx);
            }
            else
            {
                ctx.UnresolvedSpriteCount++;
            }
        }

        return new UiPreviewImageData
        {
            Color = color,
            ResourceKey = resourceKey,
            SpriteName = spriteName,
            SpriteBorder = spriteBorder,
            SpritePixelsPerUnit = spritePpu,
            PixelsPerUnitMultiplier = pixelsPerUnitMultiplier,
            ImageType = imageType,
            FillCenter = fillCenter,
            PreserveAspect = preserveAspect,
            FillMethod = fillMethod,
            FillAmount = fillAmount,
            FillOrigin = fillOrigin,
            FillClockwise = fillClockwise
        };
    }

    private static UiPreviewRawImageData ExtractRawImageData(MonoBehaviour mb, IDictionary fields, BuildContext ctx)
    {
        var color = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f));
        var uvRect = ReadRectAsVector4(fields, "m_UVRect", new Vector4(0f, 0f, 1f, 1f));

        string? resourceKey = null;
        string textureName = string.Empty;

        if (TryReadPPtr(fields, "m_Texture", out int fileId, out long pathId) && pathId != 0)
        {
            var resolved = ResolveObjectByPPtr(mb.assetsFile, fileId, pathId, ctx, cacheInBuildScope: true);
            if (resolved is Texture2D tex)
            {
                textureName = tex.m_Name ?? string.Empty;
                resourceKey = EnsureTextureBitmapLoaded(tex, ctx);
            }
            else
            {
                ctx.UnresolvedSpriteCount++;
            }
        }

        return new UiPreviewRawImageData
        {
            Color = color,
            ResourceKey = resourceKey,
            TextureName = textureName,
            UvRect = uvRect
        };
    }

    private static UiPreviewTextData ExtractLegacyTextData(MonoBehaviour mb, IDictionary fields, BuildContext ctx)
    {
        var fontData = GetNestedDictionary(fields, "m_FontData");
        string text = ReadString(fields, "m_Text", string.Empty);
        var color = ReadColor(fields, "m_Color", new Color(0.19607843f, 0.19607843f, 0.19607843f, 1f));
        int fontSize = Math.Max(1, ReadInt(fontData, "m_FontSize", 14));
        int fontStyle = Math.Clamp(ReadInt(fontData, "m_FontStyle", 0), 0, 3);
        int alignment = Math.Clamp(ReadInt(fontData, "m_Alignment", 0), 0, 8);
        bool richText = ReadBool(fontData, "m_RichText", true);
        float lineSpacing = ReadFloat(fontData, "m_LineSpacing", 1f);
        if (lineSpacing <= 0f) lineSpacing = 1f;
        bool bestFit = ReadBool(fontData, "m_BestFit", false);
        int minSize = Math.Max(1, ReadInt(fontData, "m_MinSize", 10));
        int maxSize = Math.Max(minSize, ReadInt(fontData, "m_MaxSize", 40));
        int horizontalOverflow = ReadInt(fontData, "m_HorizontalOverflow", 0);
        int verticalOverflow = ReadInt(fontData, "m_VerticalOverflow", 0);

        string? fontKey = null;
        string fontName = string.Empty;

        if (TryReadPPtr(fontData ?? fields, "m_Font", out int fileId, out long pathId) && pathId != 0)
        {
            var resolved = ResolveObjectByPPtr(mb.assetsFile, fileId, pathId, ctx, cacheInBuildScope: true);
            if (resolved is Font unityFont)
            {
                fontName = !string.IsNullOrWhiteSpace(unityFont.m_Name)
                    ? unityFont.m_Name
                    : (unityFont.m_FontNames is { Length: > 0 } ? unityFont.m_FontNames[0] : string.Empty);
                fontKey = EnsureUnityFontLoaded(unityFont, ctx);
            }
            else
            {
                ctx.UnresolvedFontCount++;
            }
        }

        return new UiPreviewTextData
        {
            Text = text,
            Color = color,
            FontSize = fontSize,
            FontStyle = fontStyle,
            Alignment = alignment,
            RichText = richText,
            LineSpacing = lineSpacing,
            BestFit = bestFit,
            MinSize = minSize,
            MaxSize = maxSize,
            HorizontalOverflow = horizontalOverflow,
            VerticalOverflow = verticalOverflow,
            FontResourceKey = fontKey,
            FontName = fontName
        };
    }

    private static UiPreviewTmpTextData ExtractTmpTextData(MonoBehaviour mb, IDictionary fields, BuildContext ctx)
    {
        string text = ReadString(fields, "m_text", ReadString(fields, "m_Text", string.Empty));
        var fallbackColor = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f));
        Color color;
        if (HasKeyExactOrInsensitive(fields, "m_fontColor"))
        {
            color = ReadColor(fields, "m_fontColor", fallbackColor);
        }
        else if (HasKeyExactOrInsensitive(fields, "m_fontColor32"))
        {
            color = ReadColor32(fields, "m_fontColor32", fallbackColor);
        }
        else
        {
            color = fallbackColor;
        }

        bool enableGradient = ReadBool(fields, "m_enableVertexGradient", false);
        var gradDict = GetNestedDictionary(fields, "m_fontColorGradient");
        var topLeft = ReadColor(gradDict, "topLeft", new Color(1f, 1f, 1f, 1f));
        var topRight = ReadColor(gradDict, "topRight", new Color(1f, 1f, 1f, 1f));
        var bottomLeft = ReadColor(gradDict, "bottomLeft", new Color(1f, 1f, 1f, 1f));
        var bottomRight = ReadColor(gradDict, "bottomRight", new Color(1f, 1f, 1f, 1f));

        float fontSize = ReadFloat(fields, "m_fontSize", 36f);
        if (fontSize <= 0f) fontSize = 36f;

        bool enableAutoSizing = ReadBool(fields, "m_enableAutoSizing", false);
        float fontSizeMin = MathF.Max(1f, ReadFloat(fields, "m_fontSizeMin", 18f));
        float fontSizeMax = MathF.Max(fontSizeMin, ReadFloat(fields, "m_fontSizeMax", 72f));
        int fontStyle = ReadInt(fields, "m_fontStyle", 0);

        int textAlignment = ReadInt(fields, "m_textAlignment", 257);
        int horizAlign = HasKeyExactOrInsensitive(fields, "m_HorizontalAlignment")
            ? ReadInt(fields, "m_HorizontalAlignment", textAlignment & 0xFF)
            : (textAlignment & 0xFF);
        int vertAlign = HasKeyExactOrInsensitive(fields, "m_VerticalAlignment")
            ? ReadInt(fields, "m_VerticalAlignment", textAlignment & 0xFF00)
            : (textAlignment & 0xFF00);
        if (horizAlign == 0) horizAlign = 1;
        if (vertAlign == 0) vertAlign = 256;

        bool wordWrap = true;
        if (HasKeyExactOrInsensitive(fields, "m_enableWordWrapping"))
        {
            wordWrap = ReadBool(fields, "m_enableWordWrapping", true);
        }
        else if (HasKeyExactOrInsensitive(fields, "m_textWrappingMode"))
        {
            int mode = ReadInt(fields, "m_textWrappingMode", 1);
            wordWrap = mode is 1 or 2;
        }

        bool richText = ReadBool(fields, "m_isRichText", ReadBool(fields, "m_RichText", true));
        float lineSpacing = ReadFloat(fields, "m_lineSpacing", 0f);
        float charSpacing = ReadFloat(fields, "m_characterSpacing", 0f);
        var margin = ReadVector4(fields, "m_margin", Vector4.Zero);
        int overflowMode = Math.Clamp(ReadInt(fields, "m_overflowMode", 0), 0, 6);

        string? tmpFontKey = null;
        string fontName = string.Empty;

        if (TryReadPPtr(fields, "m_fontAsset", out int fileId, out long pathId) && pathId != 0)
        {
            var resolved = ResolveObjectByPPtr(mb.assetsFile, fileId, pathId, ctx, cacheInBuildScope: true);
            if (resolved is MonoBehaviour fontAssetMb)
            {
                tmpFontKey = EnsureTmpFontAssetLoaded(fontAssetMb, ctx, out fontName);
            }
            else
            {
                ctx.UnresolvedFontCount++;
            }
        }

        Color outlineColor = new(0f, 0f, 0f, 0f);
        float outlineWidth = 0f;
        Color shadowColor = new(0f, 0f, 0f, 0f);
        Vector2 shadowOffset = Vector2.Zero;
        ExtractTmpMaterialEffects(mb.assetsFile, fields, fontSize, ctx, ref outlineColor, ref outlineWidth, ref shadowColor, ref shadowOffset);

        return new UiPreviewTmpTextData
        {
            Text = text,
            Color = color,
            EnableVertexGradient = enableGradient,
            TopLeft = topLeft,
            TopRight = topRight,
            BottomLeft = bottomLeft,
            BottomRight = bottomRight,
            FontSize = fontSize,
            EnableAutoSizing = enableAutoSizing,
            FontSizeMin = fontSizeMin,
            FontSizeMax = fontSizeMax,
            FontStyle = fontStyle,
            HorizontalAlignment = horizAlign,
            VerticalAlignment = vertAlign,
            TextAlignment = textAlignment,
            WordWrapping = wordWrap,
            RichText = richText,
            LineSpacing = lineSpacing,
            CharacterSpacing = charSpacing,
            Margin = margin,
            OverflowMode = overflowMode,
            OutlineColor = outlineColor,
            OutlineWidth = outlineWidth,
            ShadowColor = shadowColor,
            ShadowOffset = shadowOffset,
            TmpFontResourceKey = tmpFontKey,
            FontName = fontName
        };
    }

    private static void ExtractTmpMaterialEffects(
        SerializedFile? sourceFile,
        IDictionary fields,
        float fontSize,
        BuildContext ctx,
        ref Color outlineColor,
        ref float outlineWidth,
        ref Color shadowColor,
        ref Vector2 shadowOffset)
    {
        Material? mat = null;
        if (TryReadPPtr(fields, "m_sharedMaterial", out int f1, out long p1) && p1 != 0)
        {
            mat = ResolveObjectByPPtr(sourceFile, f1, p1, ctx, cacheInBuildScope: true) as Material;
        }
        if (mat == null && TryReadPPtr(fields, "m_Material", out int f2, out long p2) && p2 != 0)
        {
            mat = ResolveObjectByPPtr(sourceFile, f2, p2, ctx, cacheInBuildScope: true) as Material;
        }
        if (mat == null && TryReadPPtr(fields, "m_fontMaterial", out int f3, out long p3) && p3 != 0)
        {
            mat = ResolveObjectByPPtr(sourceFile, f3, p3, ctx, cacheInBuildScope: true) as Material;
        }

        if (mat?.m_SavedProperties == null)
        {
            return;
        }

        bool outlineEnabled = HasMaterialKeyword(mat, "OUTLINE_ON");
        bool underlayEnabled = HasMaterialKeyword(mat, "UNDERLAY_ON") || HasMaterialKeyword(mat, "UNDERLAY_INNER");

        float rawOutlineWidth = TryGetMaterialFloat(mat, "_OutlineWidth", 0f);
        if ((outlineEnabled || rawOutlineWidth > 0.001f) && rawOutlineWidth > 0.001f)
        {
            var col = TryGetMaterialColor(mat, "_OutlineColor", new Color(0f, 0f, 0f, 1f));
            if (col.A > 0.001f)
            {
                outlineColor = col;
                outlineWidth = Math.Clamp(rawOutlineWidth * MathF.Max(8f, fontSize) * 0.12f, 0.5f, 12f);
            }
        }

        if (underlayEnabled)
        {
            var uCol = TryGetMaterialColor(mat, "_UnderlayColor", new Color(0f, 0f, 0f, 0.5f));
            if (uCol.A > 0.001f)
            {
                float offX = TryGetMaterialFloat(mat, "_UnderlayOffsetX", 0f);
                float offY = TryGetMaterialFloat(mat, "_UnderlayOffsetY", -0.5f);
                float pxScale = MathF.Max(8f, fontSize) * 0.10f;
                shadowColor = uCol;
                shadowOffset = new Vector2(
                    Math.Clamp(offX * pxScale, -16f, 16f),
                    Math.Clamp(-offY * pxScale, -16f, 16f));
            }
        }
    }

    private static bool HasMaterialKeyword(Material mat, string keyword)
    {
        if (mat.m_ValidKeywords == null)
        {
            return false;
        }
        for (int i = 0; i < mat.m_ValidKeywords.Length; i++)
        {
            if (string.Equals(mat.m_ValidKeywords[i], keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static float TryGetMaterialFloat(Material mat, string propName, float fallback)
    {
        var floats = mat.m_SavedProperties?.m_Floats;
        if (floats == null) return fallback;
        for (int i = 0; i < floats.Length; i++)
        {
            if (string.Equals(floats[i].Key, propName, StringComparison.OrdinalIgnoreCase))
            {
                float v = floats[i].Value;
                return float.IsFinite(v) ? v : fallback;
            }
        }
        return fallback;
    }

    private static Color TryGetMaterialColor(Material mat, string propName, Color fallback)
    {
        var colors = mat.m_SavedProperties?.m_Colors;
        if (colors == null) return fallback;
        for (int i = 0; i < colors.Length; i++)
        {
            if (string.Equals(colors[i].Key, propName, StringComparison.OrdinalIgnoreCase))
            {
                var c = colors[i].Value;
                return new Color(
                    float.IsFinite(c.R) ? Math.Clamp(c.R, 0f, 1f) : fallback.R,
                    float.IsFinite(c.G) ? Math.Clamp(c.G, 0f, 1f) : fallback.G,
                    float.IsFinite(c.B) ? Math.Clamp(c.B, 0f, 1f) : fallback.B,
                    float.IsFinite(c.A) ? Math.Clamp(c.A, 0f, 1f) : fallback.A);
            }
        }
        return fallback;
    }

    private static string? EnsureSpriteBitmapLoaded(Sprite sprite, BuildContext ctx)
    {
        string key = BuildResourceKey("sprite", sprite.assetsFile, sprite.m_PathID);
        if (ctx.Resources.ContainsBitmap(key))
        {
            return key;
        }
        if (ctx.FailedResourceKeys.Contains(key))
        {
            return null;
        }

        try
        {
            var bmp = SpriteHelper.GetImage(sprite, new SpriteExtractionOptions
            {
                PreserveOriginalRect = true,
                ApplyAlphaMask = true
            });
            if (bmp != null && bmp.Width > 0 && bmp.Height > 0)
            {
                ctx.Resources.AddBitmap(key, bmp);
                return key;
            }
            bmp?.Dispose();
        }
        catch
        {
            // Fall through to mark unresolved.
        }

        ctx.FailedResourceKeys.Add(key);
        ctx.UnresolvedSpriteCount++;
        return null;
    }

    private static string? EnsureTextureBitmapLoaded(Texture2D texture, BuildContext ctx)
    {
        string key = BuildResourceKey("tex", texture.assetsFile, texture.m_PathID);
        if (ctx.Resources.ContainsBitmap(key))
        {
            return key;
        }
        if (ctx.FailedResourceKeys.Contains(key))
        {
            return null;
        }

        try
        {
            var bmp = texture.ConvertToImage(flip: true);
            if (bmp != null && bmp.Width > 0 && bmp.Height > 0)
            {
                ctx.Resources.AddBitmap(key, bmp);
                return key;
            }
            bmp?.Dispose();
        }
        catch
        {
            // Fall through to mark unresolved.
        }

        ctx.FailedResourceKeys.Add(key);
        ctx.UnresolvedSpriteCount++;
        return null;
    }

    private static string? EnsureUnityFontLoaded(Font unityFont, BuildContext ctx)
    {
        string key = BuildResourceKey("font", unityFont.assetsFile, unityFont.m_PathID);
        if (ctx.Resources.ContainsTypeface(key))
        {
            return key;
        }
        if (ctx.FailedResourceKeys.Contains(key))
        {
            return null;
        }

        try
        {
            var data = unityFont.m_FontData;
            if (data != null && data.Length > 12)
            {
                using var skData = SKData.CreateCopy(data);
                var typeface = SKTypeface.FromData(skData) ?? SKTypeface.FromData(skData, index: 0);
                if (typeface != null)
                {
                    ctx.Resources.AddTypeface(key, typeface);
                    return key;
                }
            }
        }
        catch
        {
            // Fall through to fallback.
        }

        ctx.FailedResourceKeys.Add(key);
        ctx.UnresolvedFontCount++;
        return null;
    }

    private static string? EnsureTmpFontAssetLoaded(MonoBehaviour fontAssetMb, BuildContext ctx, out string resolvedName)
    {
        string key = BuildResourceKey("tmpfont", fontAssetMb.assetsFile, fontAssetMb.m_PathID);
        if (ctx.Resources.TryGetTmpFont(key, out var cached) && cached != null)
        {
            resolvedName = !string.IsNullOrWhiteSpace(cached.FamilyName) ? cached.FamilyName : cached.AssetName;
            return key;
        }

        if (ctx.FailedResourceKeys.Contains(key))
        {
            resolvedName = fontAssetMb.m_Name ?? string.Empty;
            return null;
        }

        OrderedDictionary? fields = ReadMonoBehaviourFieldsSafe(fontAssetMb, ctx);
        if (fields == null)
        {
            ctx.FailedResourceKeys.Add(key);
            ctx.UnresolvedFontCount++;
            resolvedName = fontAssetMb.m_Name ?? string.Empty;
            return null;
        }

        string assetName = ReadString(fields, "m_Name", fontAssetMb.m_Name ?? string.Empty);
        string familyName = string.Empty;
        string styleName = string.Empty;
        float pointSize = 36f;
        float lineHeight = 0f;
        float ascentLine = 0f;
        float descentLine = 0f;
        int atlasWidth = ReadInt(fields, "m_AtlasWidth", 0);
        int atlasHeight = ReadInt(fields, "m_AtlasHeight", 0);
        int atlasPadding = ReadInt(fields, "m_AtlasPadding", 5);

        var faceInfo = GetNestedDictionary(fields, "m_FaceInfo");
        if (faceInfo != null)
        {
            familyName = ReadString(faceInfo, "m_FamilyName", string.Empty);
            styleName = ReadString(faceInfo, "m_StyleName", string.Empty);
            float ps = ReadFloat(faceInfo, "m_PointSize", 0f);
            if (ps > 0f) pointSize = ps;
            lineHeight = ReadFloat(faceInfo, "m_LineHeight", 0f);
            ascentLine = ReadFloat(faceInfo, "m_AscentLine", 0f);
            descentLine = ReadFloat(faceInfo, "m_DescentLine", 0f);
        }
        else
        {
            var legacyInfo = GetNestedDictionary(fields, "m_fontInfo");
            if (legacyInfo != null)
            {
                familyName = ReadString(legacyInfo, "Name", string.Empty);
                float ps = ReadFloat(legacyInfo, "PointSize", 0f);
                if (ps > 0f) pointSize = ps;
                lineHeight = ReadFloat(legacyInfo, "LineHeight", 0f);
                ascentLine = ReadFloat(legacyInfo, "Ascender", 0f);
                descentLine = ReadFloat(legacyInfo, "Descender", 0f);
                if (atlasWidth <= 0) atlasWidth = (int)MathF.Round(ReadFloat(legacyInfo, "AtlasWidth", 0f));
                if (atlasHeight <= 0) atlasHeight = (int)MathF.Round(ReadFloat(legacyInfo, "AtlasHeight", 0f));
                if (atlasPadding <= 0) atlasPadding = (int)MathF.Round(ReadFloat(legacyInfo, "Padding", 5f));
            }
        }

        int renderMode = ReadInt(fields, "m_AtlasRenderMode", 0);
        bool isSdf = renderMode switch
        {
            4116 or 4117 or 4122 or 4125 or 4170 or 4172 => false, // RASTER / SMOOTH / COLOR
            _ => true
        };

        var glyphsByUnicode = ParseTmpGlyphTable(fields);

        // Load primary atlas Texture2D (m_AtlasTextures[0], m_AtlasTexture, or legacy atlas)
        SKBitmap? alphaAtlas = null;
        Texture2D? atlasTex = ResolvePrimaryTmpAtlasTexture(fontAssetMb.assetsFile, fields, ctx);
        if (atlasTex != null)
        {
            try
            {
                using var rawAtlas = atlasTex.ConvertToImage(flip: true);
                if (rawAtlas != null && rawAtlas.Width > 0 && rawAtlas.Height > 0)
                {
                    if (atlasWidth <= 0) atlasWidth = rawAtlas.Width;
                    if (atlasHeight <= 0) atlasHeight = rawAtlas.Height;
                    alphaAtlas = ConvertTmpAtlasToAlphaBitmap(rawAtlas, isSdf);
                }
            }
            catch
            {
                alphaAtlas?.Dispose();
                alphaAtlas = null;
            }
        }

        // Optional embedded source Font fallback (m_SourceFontFile) for dynamic/missing glyphs
        SKTypeface? fallbackTypeface = null;
        if (TryReadPPtr(fields, "m_SourceFontFile", out int srcFontFileId, out long srcFontPathId) && srcFontPathId != 0)
        {
            var srcFontObj = ResolveObjectByPPtr(fontAssetMb.assetsFile, srcFontFileId, srcFontPathId, ctx, cacheInBuildScope: true);
            if (srcFontObj is Font srcFont && srcFont.m_FontData is { Length: > 12 })
            {
                try
                {
                    using var skData = SKData.CreateCopy(srcFont.m_FontData);
                    fallbackTypeface = SKTypeface.FromData(skData) ?? SKTypeface.FromData(skData, index: 0);
                }
                catch
                {
                    fallbackTypeface = null;
                }
            }
        }

        var entry = new UiPreviewTmpFontCacheEntry
        {
            ResourceKey = key,
            AssetName = assetName,
            FamilyName = familyName,
            StyleName = styleName,
            PointSize = pointSize,
            LineHeight = lineHeight > 0f ? lineHeight : pointSize * 1.2f,
            AscentLine = ascentLine > 0f ? ascentLine : pointSize * 0.85f,
            DescentLine = descentLine,
            AtlasWidth = atlasWidth,
            AtlasHeight = atlasHeight,
            AtlasPadding = Math.Max(0, atlasPadding),
            IsSdf = isSdf,
            AlphaAtlasBitmap = alphaAtlas,
            GlyphsByUnicode = glyphsByUnicode,
            FallbackTypeface = fallbackTypeface
        };

        ctx.Resources.AddTmpFont(key, entry);
        resolvedName = !string.IsNullOrWhiteSpace(familyName) ? familyName : assetName;
        return key;
    }

    private static Texture2D? ResolvePrimaryTmpAtlasTexture(SerializedFile? sourceFile, IDictionary fields, BuildContext ctx)
    {
        foreach (var item in EnumerateCollection(fields, "m_AtlasTextures"))
        {
            if (item is IDictionary ptrDict && TryParsePPtrDictionary(ptrDict, out int fId, out long pId) && pId != 0)
            {
                if (ResolveObjectByPPtr(sourceFile, fId, pId, ctx, cacheInBuildScope: true) is Texture2D tex)
                {
                    return tex;
                }
            }
        }

        if (TryReadPPtr(fields, "m_AtlasTexture", out int singleF, out long singleP) && singleP != 0 &&
            ResolveObjectByPPtr(sourceFile, singleF, singleP, ctx, cacheInBuildScope: true) is Texture2D singleTex)
        {
            return singleTex;
        }

        if (TryReadPPtr(fields, "atlas", out int legF, out long legP) && legP != 0 &&
            ResolveObjectByPPtr(sourceFile, legF, legP, ctx, cacheInBuildScope: true) is Texture2D legTex)
        {
            return legTex;
        }

        return null;
    }

    private static Dictionary<uint, UiPreviewTmpGlyphMetric> ParseTmpGlyphTable(IDictionary fields)
    {
        var result = new Dictionary<uint, UiPreviewTmpGlyphMetric>();

        // Modern TMP: m_GlyphTable + m_CharacterTable
        var glyphsByIndex = new Dictionary<uint, (float ax, float ay, float aw, float ah, float w, float h, float bx, float by, float adv, float scale, int atlasIdx)>();
        foreach (var item in EnumerateCollection(fields, "m_GlyphTable"))
        {
            if (item is not IDictionary gd) continue;
            uint index = ReadUInt(gd, "m_Index", 0);
            var metrics = GetNestedDictionary(gd, "m_Metrics");
            var rect = GetNestedDictionary(gd, "m_GlyphRect");
            float scale = ReadFloat(gd, "m_Scale", 1f);
            if (scale <= 0f) scale = 1f;
            int atlasIdx = ReadInt(gd, "m_AtlasIndex", 0);

            float ax = ReadFloat(rect, "m_X", 0f);
            float ay = ReadFloat(rect, "m_Y", 0f);
            float aw = ReadFloat(rect, "m_Width", 0f);
            float ah = ReadFloat(rect, "m_Height", 0f);

            float w = ReadFloat(metrics, "m_Width", aw);
            float h = ReadFloat(metrics, "m_Height", ah);
            float bx = ReadFloat(metrics, "m_HorizontalBearingX", 0f);
            float by = ReadFloat(metrics, "m_HorizontalBearingY", h);
            float adv = ReadFloat(metrics, "m_HorizontalAdvance", w);

            glyphsByIndex[index] = (ax, ay, aw, ah, w, h, bx, by, adv, scale, atlasIdx);
        }

        if (glyphsByIndex.Count > 0)
        {
            foreach (var item in EnumerateCollection(fields, "m_CharacterTable"))
            {
                if (item is not IDictionary cd) continue;
                uint unicode = ReadUInt(cd, "m_Unicode", 0);
                uint glyphIndex = ReadUInt(cd, "m_GlyphIndex", 0);
                float charScale = ReadFloat(cd, "m_Scale", 1f);
                if (charScale <= 0f) charScale = 1f;

                if (glyphsByIndex.TryGetValue(glyphIndex, out var g))
                {
                    result[unicode] = new UiPreviewTmpGlyphMetric(
                        Unicode: unicode,
                        GlyphIndex: glyphIndex,
                        AtlasX: g.ax,
                        AtlasY: g.ay,
                        AtlasWidth: g.aw,
                        AtlasHeight: g.ah,
                        Width: g.w,
                        Height: g.h,
                        HorizontalBearingX: g.bx,
                        HorizontalBearingY: g.by,
                        HorizontalAdvance: g.adv,
                        Scale: g.scale * charScale,
                        AtlasIndex: g.atlasIdx);
                }
            }
        }

        // Legacy TMP: m_glyphInfoList
        if (result.Count == 0)
        {
            foreach (var item in EnumerateCollection(fields, "m_glyphInfoList"))
            {
                if (item is not IDictionary lg) continue;
                uint unicode = ReadUInt(lg, "id", 0);
                float x = ReadFloat(lg, "x", 0f);
                float y = ReadFloat(lg, "y", 0f);
                float w = ReadFloat(lg, "width", 0f);
                float h = ReadFloat(lg, "height", 0f);
                float xOff = ReadFloat(lg, "xOffset", 0f);
                float yOff = ReadFloat(lg, "yOffset", h);
                float xAdv = ReadFloat(lg, "xAdvance", w);
                float scale = ReadFloat(lg, "scale", 1f);
                if (scale <= 0f) scale = 1f;

                result[unicode] = new UiPreviewTmpGlyphMetric(
                    Unicode: unicode,
                    GlyphIndex: unicode,
                    AtlasX: x,
                    AtlasY: y,
                    AtlasWidth: w,
                    AtlasHeight: h,
                    Width: w,
                    Height: h,
                    HorizontalBearingX: xOff,
                    HorizontalBearingY: yOff,
                    HorizontalAdvance: xAdv,
                    Scale: scale,
                    AtlasIndex: 0);
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Stripped-binary fallback readers for Canvas (223) and CanvasGroup (225)
    // -------------------------------------------------------------------------

    private static OrderedDictionary? ReadCanvasOrGroupFields(AssetStudio.Object obj, bool isCanvas, BuildContext ctx)
    {
        if (obj.serializedType?.m_Type?.m_Nodes is { Count: > 0 } && obj.assetsFile?.reader != null && obj.byteSize > 0)
        {
            var direct = TryReadTypeTreeWithSharedReader(obj, obj.serializedType.m_Type, ctx);
            if (direct != null && direct.Count > 0)
            {
                return direct;
            }
        }

        if (ctx.Resolver.ReadObjectFields != null)
        {
            try
            {
                var custom = ctx.Resolver.ReadObjectFields(obj);
                if (custom != null && custom.Count > 0)
                {
                    return custom;
                }
            }
            catch
            {
                // Fall through to TypeTree / binary fallback.
            }
        }

        var fromTypeTree = TryReadTypeTreeWithSharedReader(obj, obj.serializedType?.m_Type, ctx);
        if (fromTypeTree != null && fromTypeTree.Count > 0)
        {
            return fromTypeTree;
        }

        return isCanvas
            ? TryReadCanvasBinaryFallback(obj, ctx)
            : TryReadCanvasGroupBinaryFallback(obj, ctx);
    }

    private static OrderedDictionary? TryReadCanvasBinaryFallback(AssetStudio.Object obj, BuildContext ctx)
    {
        var fileReader = ctx.GetSharedReader(obj.assetsFile);
        if (fileReader == null)
        {
            return null;
        }

        try
        {
            var reader = CreateFreshObjectReader(fileReader, obj);
            reader.Reset();

            SkipObjectAndEditorExtensionHeader(reader);
            _ = new PPtr<GameObject>(reader); // m_GameObject
            byte enabled = reader.ReadByte();
            reader.AlignStream();

            int renderMode = reader.ReadInt32();
            var camera = new PPtr<AssetStudio.Object>(reader);
            float planeDistance = reader.ReadSingle();
            bool pixelPerfect = reader.ReadBoolean();
            bool receivesEvents = reader.ReadBoolean();
            bool overrideSorting = reader.ReadBoolean();
            bool overridePixelPerfect = reader.ReadBoolean();
            reader.AlignStream();

            int major = reader.version.Length > 0 ? reader.version[0] : 0;
            int minor = reader.version.Length > 1 ? reader.version[1] : 0;
            int patch = reader.version.Length > 2 ? reader.version[2] : 0;

            float sortingBucketNormalizedSize = 0f;
            if (major > 5 || (major == 5 && (minor > 3 || (minor == 3 && patch >= 4))))
            {
                if (reader.RemainingBytes >= 4)
                {
                    sortingBucketNormalizedSize = reader.ReadSingle();
                }
            }

            bool vertexColorAlwaysGammaSpace = false;
            if (major > 2022 || (major == 2022 && minor >= 2))
            {
                if (reader.RemainingBytes >= 4)
                {
                    vertexColorAlwaysGammaSpace = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }

            int additionalShaderChannelsFlag = 0;
            if (major > 5 || (major == 5 && minor >= 6))
            {
                if (reader.RemainingBytes >= 4)
                {
                    additionalShaderChannelsFlag = reader.ReadInt32();
                }
            }

            // Unity 2022.2+ / 2023+ / 6000+ may include m_UpdateRectTransformForStandalone (int32)
            // immediately before the 8-byte tail (int m_SortingLayerID + short m_SortingOrder + sbyte m_TargetDisplay + pad).
            int updateRectTransformForStandalone = 0;
            if ((major > 2022 || (major == 2022 && minor >= 2)) && reader.RemainingBytes >= 12)
            {
                updateRectTransformForStandalone = reader.ReadInt32();
            }

            int sortingLayerId = 0;
            short sortingOrder = 0;
            sbyte targetDisplay = 0;

            if (reader.RemainingBytes >= 4)
            {
                sortingLayerId = reader.ReadInt32();
            }
            if (reader.RemainingBytes >= 2)
            {
                sortingOrder = reader.ReadInt16();
            }
            if ((major > 5 || (major == 5 && minor >= 3)) && reader.RemainingBytes >= 1)
            {
                targetDisplay = reader.ReadSByte();
            }

            return new OrderedDictionary
            {
                ["m_Enabled"] = enabled,
                ["m_RenderMode"] = renderMode,
                ["m_Camera"] = new OrderedDictionary { ["m_FileID"] = camera.m_FileID, ["m_PathID"] = camera.m_PathID },
                ["m_PlaneDistance"] = planeDistance,
                ["m_PixelPerfect"] = pixelPerfect,
                ["m_ReceivesEvents"] = receivesEvents,
                ["m_OverrideSorting"] = overrideSorting,
                ["m_OverridePixelPerfect"] = overridePixelPerfect,
                ["m_SortingBucketNormalizedSize"] = sortingBucketNormalizedSize,
                ["m_VertexColorAlwaysGammaSpace"] = vertexColorAlwaysGammaSpace,
                ["m_AdditionalShaderChannelsFlag"] = additionalShaderChannelsFlag,
                ["m_UpdateRectTransformForStandalone"] = updateRectTransformForStandalone,
                ["m_SortingLayerID"] = sortingLayerId,
                ["m_SortingOrder"] = (int)sortingOrder,
                ["m_TargetDisplay"] = (int)targetDisplay
            };
        }
        catch
        {
            return null;
        }
    }

    private static OrderedDictionary? TryReadCanvasGroupBinaryFallback(AssetStudio.Object obj, BuildContext ctx)
    {
        var fileReader = ctx.GetSharedReader(obj.assetsFile);
        if (fileReader == null)
        {
            return null;
        }

        try
        {
            var reader = CreateFreshObjectReader(fileReader, obj);
            reader.Reset();

            SkipObjectAndEditorExtensionHeader(reader);
            _ = new PPtr<GameObject>(reader); // m_GameObject
            byte enabled = reader.ReadByte();
            reader.AlignStream();

            float alpha = reader.RemainingBytes >= 4 ? reader.ReadSingle() : 1f;
            bool interactable = reader.RemainingBytes >= 1 ? reader.ReadBoolean() : true;
            bool blocksRaycasts = reader.RemainingBytes >= 1 ? reader.ReadBoolean() : true;
            bool ignoreParentGroups = reader.RemainingBytes >= 1 && reader.ReadBoolean();

            if (!float.IsFinite(alpha))
            {
                alpha = 1f;
            }

            return new OrderedDictionary
            {
                ["m_Enabled"] = enabled,
                ["m_Alpha"] = Math.Clamp(alpha, 0f, 1f),
                ["m_Interactable"] = interactable,
                ["m_BlocksRaycasts"] = blocksRaycasts,
                ["m_IgnoreParentGroups"] = ignoreParentGroups
            };
        }
        catch
        {
            return null;
        }
    }

    private static GameObject? TryResolveComponentOwnerGameObject(AssetStudio.Object obj, BuildContext ctx)
    {
        OrderedDictionary? fields = null;
        if (obj.serializedType?.m_Type?.m_Nodes is { Count: > 0 } && obj.assetsFile?.reader != null && obj.byteSize > 0)
        {
            fields = TryReadTypeTreeWithSharedReader(obj, obj.serializedType.m_Type, ctx);
        }

        fields ??= ctx.Resolver.ReadObjectFields?.Invoke(obj) ?? TryReadTypeTreeWithSharedReader(obj, obj.serializedType?.m_Type, ctx);
        if (fields != null && TryReadPPtr(fields, "m_GameObject", out int fId, out long pId) && pId != 0)
        {
            return ResolveObjectByPPtr(obj.assetsFile, fId, pId, ctx) as GameObject;
        }

        // Stripped binary fallback: Canvas/CanvasGroup/CanvasRenderer all begin with Component.m_GameObject.
        var fileReader = ctx.GetSharedReader(obj.assetsFile);
        if (fileReader == null)
        {
            return null;
        }

        try
        {
            var reader = CreateFreshObjectReader(fileReader, obj);
            reader.Reset();
            SkipObjectAndEditorExtensionHeader(reader);
            var goPtr = new PPtr<GameObject>(reader);
            return ResolveGameObjectPPtr(obj.assetsFile, goPtr, ctx);
        }
        catch
        {
            return null;
        }
    }

    private static ObjectReader CreateFreshObjectReader(FileReader fileReader, AssetStudio.Object obj)
    {
        if (obj.assetsFile.ObjectInfoDic != null &&
            obj.assetsFile.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) &&
            info != null)
        {
            return new ObjectReader(fileReader, obj.assetsFile, info);
        }

        var fallbackInfo = new ObjectInfo
        {
            byteStart = obj.reader.byteStart,
            byteSize = obj.byteSize,
            classID = (int)obj.type,
            m_PathID = obj.m_PathID,
            serializedType = obj.serializedType
        };
        return new ObjectReader(fileReader, obj.assetsFile, fallbackInfo);
    }

    private static void SkipObjectAndEditorExtensionHeader(ObjectReader reader)
    {
        if (reader.platform == BuildTarget.NoTarget)
        {
            _ = reader.ReadUInt32(); // m_ObjectHideFlags
            _ = new PPtr<EditorExtension>(reader); // m_PrefabParentObject
            _ = new PPtr<AssetStudio.Object>(reader); // m_PrefabInternal
        }
    }

    // -------------------------------------------------------------------------
    // Hierarchy & PPtr Resolution Helpers
    // -------------------------------------------------------------------------

    private static bool IsReusableUiAsset(AssetStudio.Object obj) =>
        obj is MonoScript or Sprite or Texture2D or Font or Material;

    private static AssetStudio.Object? ResolveObjectByPPtr(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        BuildContext ctx,
        bool cacheInBuildScope = false)
    {
        if (sourceFile == null || pathId == 0 || fileId < 0)
        {
            return null;
        }

        var targetFile = ctx.ResolveTargetSerializedFile(sourceFile, fileId);
        if (targetFile != null)
        {
            var sharedKey = (targetFile, pathId);
            if (ctx.SharedAssetCache.TryGetValue(sharedKey, out var cachedShared))
            {
                return cachedShared;
            }

            if (targetFile.TryGetObject(pathId, out var alreadyMaterialized) && alreadyMaterialized != null)
            {
                return alreadyMaterialized;
            }

            var sharedReader = ctx.GetSharedReader(targetFile);
            if (sharedReader != null
                && targetFile.ObjectInfoDic != null
                && targetFile.ObjectInfoDic.TryGetValue(pathId, out var info)
                && info != null)
            {
                try
                {
                    var objReader = new ObjectReader(sharedReader, targetFile, info);
                    var created = AssetsManager.CreateObjectFromReader(objReader);
                    if (created != null)
                    {
                        created.DetachTemporaryReader();
                        if (cacheInBuildScope || IsReusableUiAsset(created))
                        {
                            ctx.SharedAssetCache[sharedKey] = created;
                        }
                        return created;
                    }
                }
                catch
                {
                    return null;
                }
            }

            // Local PPtr whose PathID is not present in sourceFile's object table.
            if (fileId == 0 && targetFile.reader != null && targetFile.ObjectInfoDic != null)
            {
                return null;
            }
        }

        var fallbackKey = (sourceFile, fileId, pathId);
        if (ctx.FallbackPPtrCache.TryGetValue(fallbackKey, out var cachedFallback))
        {
            return cachedFallback;
        }

        if (ctx.Resolver.ResolvePPtrObject != null)
        {
            try
            {
                var resolved = ctx.Resolver.ResolvePPtrObject(sourceFile, fileId, pathId);
                if (resolved != null)
                {
                    if (fileId > 0 && resolved.assetsFile != null)
                    {
                        ctx.CacheExternalFile(sourceFile, fileId, resolved.assetsFile);
                    }

                    if (cacheInBuildScope || IsReusableUiAsset(resolved))
                    {
                        ctx.FallbackPPtrCache[fallbackKey] = resolved;
                    }

                    return resolved;
                }
            }
            catch
            {
                // Fall through to standard PPtr resolution when target file has no reader.
            }
        }

        if (targetFile == null || targetFile.reader == null)
        {
            var pptr = new PPtr<AssetStudio.Object>(fileId, pathId, sourceFile);
            if (pptr.TryGet(out var fallback) && fallback != null)
            {
                if (fileId > 0 && fallback.assetsFile != null)
                {
                    ctx.CacheExternalFile(sourceFile, fileId, fallback.assetsFile);
                }

                if (cacheInBuildScope || IsReusableUiAsset(fallback))
                {
                    ctx.FallbackPPtrCache[fallbackKey] = fallback;
                }

                return fallback;
            }
        }

        ctx.FallbackPPtrCache[fallbackKey] = null;
        return null;
    }

    private static Transform? ResolveTransformPPtr(SerializedFile? sourceFile, PPtr<Transform>? pptr, BuildContext ctx)
    {
        if (pptr == null || pptr.IsNull)
        {
            return null;
        }

        if (sourceFile != null)
        {
            return ResolveObjectByPPtr(sourceFile, pptr.m_FileID, pptr.m_PathID, ctx) as Transform;
        }

        return pptr.TryGet(out var direct) ? direct : null;
    }

    private static GameObject? ResolveGameObjectPPtr(SerializedFile? sourceFile, PPtr<GameObject>? pptr, BuildContext ctx)
    {
        if (pptr == null || pptr.IsNull)
        {
            return null;
        }

        if (sourceFile != null)
        {
            return ResolveObjectByPPtr(sourceFile, pptr.m_FileID, pptr.m_PathID, ctx) as GameObject;
        }

        return pptr.TryGet(out var direct) ? direct : null;
    }

    private static Transform? GetTransform(GameObject go, BuildContext ctx)
    {
        if (go.m_Transform != null)
        {
            return go.m_Transform;
        }

        if (go.m_Components != null)
        {
            var file = go.assetsFile;
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var ptr = go.m_Components[i];
                if (ptr == null || ptr.IsNull) continue;

                var targetFile = ctx.ResolveTargetSerializedFile(file, ptr.m_FileID);
                if (targetFile != null && targetFile.TryGetObjectClassId(ptr.m_PathID, out int rawClassId))
                {
                    var cid = ClassIDTypeHelper.FromClassId(rawClassId);
                    if (cid is not (ClassIDType.RectTransform or ClassIDType.Transform))
                    {
                        continue;
                    }
                }

                var comp = ResolveObjectByPPtr(file, ptr.m_FileID, ptr.m_PathID, ctx);
                if (comp is Transform t)
                {
                    return t;
                }
            }
        }

        return null;
    }

    private static bool HasUiMarkerOnGameObject(GameObject go, BuildContext ctx)
    {
        if (go.m_Transform is RectTransform)
        {
            return true;
        }

        if (go.m_Components == null)
        {
            return false;
        }

        var file = go.assetsFile;
        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var ptr = go.m_Components[i];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            // Fast zero-materialization ClassID check
            var targetFile = ctx.ResolveTargetSerializedFile(file, ptr.m_FileID);
            if (targetFile != null && targetFile.TryGetObjectClassId(ptr.m_PathID, out int rawClassId))
            {
                var cid = ClassIDTypeHelper.FromClassId(rawClassId);
                if (cid is ClassIDType.Canvas or ClassIDType.RectTransform or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer)
                {
                    return true;
                }

                if (cid != ClassIDType.MonoBehaviour)
                {
                    continue;
                }
            }

            var comp = ResolveObjectByPPtr(file, ptr.m_FileID, ptr.m_PathID, ctx);
            if (comp != null)
            {
                if (comp is RectTransform ||
                    comp.type is ClassIDType.Canvas or ClassIDType.RectTransform or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer)
                {
                    return true;
                }

                if (comp is MonoBehaviour mb)
                {
                    var className = TryGetMonoScriptClassNameFast(mb, ctx);
                    if (!string.IsNullOrEmpty(className) && IsKnownUiScriptName(className))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasRectTransform(GameObject go, BuildContext ctx)
    {
        if (go.m_Transform is RectTransform)
        {
            return true;
        }

        return HasComponentOfType(go, ClassIDType.RectTransform, ctx);
    }

    private static bool HasComponentOfType(GameObject go, ClassIDType classId, BuildContext ctx)
    {
        if (go.m_Components == null)
        {
            return false;
        }

        var file = go.assetsFile;
        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var ptr = go.m_Components[i];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            var targetFile = ctx.ResolveTargetSerializedFile(file, ptr.m_FileID);
            if (targetFile != null && targetFile.TryGetObjectClassId(ptr.m_PathID, out int rawClassId))
            {
                if (ClassIDTypeHelper.FromClassId(rawClassId) == classId)
                {
                    return true;
                }

                continue;
            }

            var comp = ResolveObjectByPPtr(file, ptr.m_FileID, ptr.m_PathID, ctx);
            if (comp != null && comp.type == classId)
            {
                return true;
            }
        }

        return false;
    }

    private static string TryGetMonoScriptClassNameFast(MonoBehaviour mb, BuildContext ctx)
    {
        if (mb.m_Script != null && !mb.m_Script.IsNull)
        {
            (SerializedFile? Source, int FileId, long PathId) scriptKey = (mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID);
            if (ctx.MonoScriptClassNameCache.TryGetValue(scriptKey, out var cachedName))
            {
                return cachedName;
            }

            string resolvedName = string.Empty;
            if (ResolveObjectByPPtr(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, ctx, cacheInBuildScope: true) is MonoScript resolvedScript &&
                !string.IsNullOrWhiteSpace(resolvedScript.m_ClassName))
            {
                resolvedName = resolvedScript.m_ClassName;
            }
            else if (!string.IsNullOrWhiteSpace(mb.m_Name))
            {
                resolvedName = mb.m_Name;
            }

            ctx.MonoScriptClassNameCache[scriptKey] = resolvedName;
            return resolvedName;
        }

        return mb.m_Name ?? string.Empty;
    }

    private static OrderedDictionary? ReadMonoBehaviourFieldsSafe(MonoBehaviour mb, BuildContext ctx)
    {
        if (mb.serializedType?.m_Type?.m_Nodes is { Count: > 0 } && mb.assetsFile?.reader != null && mb.byteSize > 0)
        {
            var direct = TryReadTypeTreeWithSharedReader(mb, mb.serializedType.m_Type, ctx);
            if (direct != null)
            {
                return direct;
            }
        }

        if (ctx.Resolver.ReadMonoBehaviourFields != null)
        {
            try
            {
                var custom = ctx.Resolver.ReadMonoBehaviourFields(mb);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch
            {
                // Fall back to obj.ToType()
            }
        }

        if (ctx.Resolver.ReadObjectFields != null)
        {
            try
            {
                var customObj = ctx.Resolver.ReadObjectFields(mb);
                if (customObj != null)
                {
                    return customObj;
                }
            }
            catch
            {
                // Fall back to obj.ToType()
            }
        }

        return TryReadTypeTreeWithSharedReader(mb, mb.serializedType?.m_Type, ctx);
    }

    private static OrderedDictionary? TryReadTypeTreeWithSharedReader(AssetStudio.Object obj, TypeTree? typeTree, BuildContext ctx)
    {
        if (typeTree == null || typeTree.m_Nodes == null || typeTree.m_Nodes.Count == 0)
        {
            return null;
        }

        var sharedReader = ctx.GetSharedReader(obj.assetsFile);
        if (sharedReader == null)
        {
            return SafeToType(obj);
        }

        try
        {
            var objReader = CreateFreshObjectReader(sharedReader, obj);
            return TypeTreeHelper.ReadType(typeTree, objReader);
        }
        catch
        {
            return null;
        }
    }

    private static OrderedDictionary? SafeToType(AssetStudio.Object obj)
    {
        try
        {
            return obj.ToType();
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Component Class & Field Signature Matchers
    // -------------------------------------------------------------------------

    private static bool IsKnownUiScriptName(string className)
    {
        string shortName = ShortClassName(className);
        return KnownUiMonoScriptNames.Contains(shortName) ||
               shortName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnorableUiScript(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        string shortName = ShortClassName(className);
        return shortName.Equals("GraphicRaycaster", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("EventSystem", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("StandaloneInputModule", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("InputSystemUIInputModule", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_SubMeshUI", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_SubMesh", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Button", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Toggle", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("ToggleGroup", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Slider", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Scrollbar", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("ScrollRect", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Dropdown", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_Dropdown", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("InputField", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_InputField", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Selectable", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("ContentSizeFitter", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("AspectRatioFitter", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("EventTrigger", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRenderCriticalUiScript(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        string shortName = ShortClassName(className);
        return shortName.Equals("Image", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("RawImage", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Text", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_Text", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCanvasScaler(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return HasKeyExactOrInsensitive(fields, "m_UiScaleMode") && HasKeyExactOrInsensitive(fields, "m_ReferenceResolution");
    }

    private static bool IsRectMask2D(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("RectMask2D", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return HasKeyExactOrInsensitive(fields, "m_Padding") && HasKeyExactOrInsensitive(fields, "m_Softness");
    }

    private static bool IsMask(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("Mask", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return HasKeyExactOrInsensitive(fields, "m_ShowMaskGraphic");
    }

    private static UiPreviewLayoutGroupKind DetectLayoutGroupKind(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase))
            return UiPreviewLayoutGroupKind.Horizontal;
        if (shortName.Equals("VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase))
            return UiPreviewLayoutGroupKind.Vertical;
        if (shortName.Equals("GridLayoutGroup", StringComparison.OrdinalIgnoreCase))
            return UiPreviewLayoutGroupKind.Grid;

        if (HasKeyExactOrInsensitive(fields, "m_Padding") && HasKeyExactOrInsensitive(fields, "m_ChildAlignment"))
        {
            if (HasKeyExactOrInsensitive(fields, "m_CellSize") && HasKeyExactOrInsensitive(fields, "m_StartCorner"))
            {
                return UiPreviewLayoutGroupKind.Grid;
            }

            if (HasKeyExactOrInsensitive(fields, "m_ChildForceExpandWidth") && HasKeyExactOrInsensitive(fields, "m_Spacing"))
            {
                return shortName.Contains("Horiz", StringComparison.OrdinalIgnoreCase)
                    ? UiPreviewLayoutGroupKind.Horizontal
                    : UiPreviewLayoutGroupKind.Vertical;
            }
        }

        return UiPreviewLayoutGroupKind.None;
    }

    private static bool IsLayoutElement(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("LayoutElement", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return HasKeyExactOrInsensitive(fields, "m_IgnoreLayout") && HasKeyExactOrInsensitive(fields, "m_PreferredWidth");
    }

    private static bool IsOutlineEffect(string className)
    {
        string shortName = ShortClassName(className);
        return shortName.Equals("Outline", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShadowEffect(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("Shadow", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return HasKeyExactOrInsensitive(fields, "m_EffectColor") && HasKeyExactOrInsensitive(fields, "m_EffectDistance");
    }

    private static bool IsTmpText(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_Text", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Subclasses of TMP_Text / TextMeshProUGUI serialize m_text + m_fontAsset or m_fontSize.
        return HasKeyExact(fields, "m_text") &&
               (HasKeyExactOrInsensitive(fields, "m_fontAsset") || HasKeyExactOrInsensitive(fields, "m_fontSize"));
    }

    private static bool IsLegacyText(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("Text", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasKeyExact(fields, "m_Text") && HasKeyExactOrInsensitive(fields, "m_FontData");
    }

    private static bool IsRawImage(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("RawImage", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasKeyExactOrInsensitive(fields, "m_Texture") && HasKeyExactOrInsensitive(fields, "m_UVRect");
    }

    private static bool IsImage(string className, IDictionary fields)
    {
        string shortName = ShortClassName(className);
        if (shortName.Equals("Image", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Subclasses of UnityEngine.UI.Image expose m_Sprite + m_Color + m_Type (or m_FillMethod / m_PreserveAspect)
        return HasKeyExactOrInsensitive(fields, "m_Sprite") &&
               HasKeyExactOrInsensitive(fields, "m_Color") &&
               (HasKeyExactOrInsensitive(fields, "m_Type")
                || HasKeyExactOrInsensitive(fields, "m_PreserveAspect")
                || HasKeyExactOrInsensitive(fields, "m_FillAmount"));
    }

    private static string ShortClassName(string className)
    {
        if (string.IsNullOrEmpty(className)) return string.Empty;
        int dot = className.LastIndexOf('.');
        return dot >= 0 ? className.Substring(dot + 1) : className;
    }

    private static string BuildResourceKey(string prefix, SerializedFile? file, long pathId)
    {
        return $"{prefix}:{file?.fileName ?? "mem"}:{pathId}";
    }

    // -------------------------------------------------------------------------
    // Math & Dictionary Value Readers
    // -------------------------------------------------------------------------

    private static float ExtractRotationZDegrees(Quaternion q)
    {
        float sinyCosp = 2f * (q.W * q.Z + q.X * q.Y);
        float cosyCosp = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        float deg = MathF.Atan2(sinyCosp, cosyCosp) * RadToDeg;
        return float.IsFinite(deg) ? deg : 0f;
    }

    private static Vector2 SanitizeVector2(Vector2 v, Vector2 fallback)
    {
        return new Vector2(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y);
    }

    private static Vector3 SanitizeVector3(Vector3 v, Vector3 fallback)
    {
        return new Vector3(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z);
    }

    private static Vector4 SanitizeVector4(Vector4 v, Vector4 fallback)
    {
        return new Vector4(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z,
            float.IsFinite(v.W) ? v.W : fallback.W);
    }

    private static bool HasKeyExact(IDictionary? dict, string key)
    {
        return dict != null && dict.Contains(key);
    }

    private static bool HasKeyExactOrInsensitive(IDictionary? dict, string key)
    {
        return TryGetValue(dict, key, out _);
    }

    private static bool TryGetValue(IDictionary? dict, string key, out object? value)
    {
        value = null;
        if (dict == null || string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (dict.Contains(key))
        {
            value = dict[key];
            return true;
        }

        foreach (DictionaryEntry entry in dict)
        {
            if (entry.Key is string k && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }

        return false;
    }

    private static IDictionary? GetNestedDictionary(IDictionary? dict, string key)
    {
        return TryGetValue(dict, key, out var raw) && raw is IDictionary nested ? nested : null;
    }

    private static IEnumerable<object?> EnumerateCollection(IDictionary? dict, string key)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            yield break;
        }

        IEnumerable? seq = raw as IEnumerable;
        if (raw is IDictionary nested && TryGetValue(nested, "Array", out var arr) && arr is IEnumerable arrSeq)
        {
            seq = arrSeq;
        }

        if (seq == null || seq is string)
        {
            yield break;
        }

        foreach (var item in seq)
        {
            yield return item;
        }
    }

    private static string ReadString(IDictionary? dict, string key, string fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }
        return raw is string s ? s : (raw.ToString() ?? fallback);
    }

    private static int ReadInt(IDictionary? dict, string key, int fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        return raw switch
        {
            int i => i,
            uint ui => unchecked((int)ui),
            short s => s,
            ushort us => us,
            byte b => b,
            sbyte sb => sb,
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            ulong ul => (int)Math.Min(ul, (ulong)int.MaxValue),
            bool bo => bo ? 1 : 0,
            float f when float.IsFinite(f) => (int)MathF.Round(f),
            double d when double.IsFinite(d) => (int)Math.Round(d),
            _ => int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback
        };
    }

    private static uint ReadUInt(IDictionary? dict, string key, uint fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        return raw switch
        {
            uint ui => ui,
            int i => unchecked((uint)i),
            ushort us => us,
            short s => unchecked((uint)s),
            byte b => b,
            ulong ul => (uint)Math.Min(ul, (ulong)uint.MaxValue),
            long l => unchecked((uint)l),
            _ => uint.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback
        };
    }

    private static long ReadLong(IDictionary? dict, string key, long fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        return raw switch
        {
            long l => l,
            int i => i,
            uint ui => ui,
            ulong ul => unchecked((long)ul),
            short s => s,
            ushort us => us,
            byte b => b,
            _ => long.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback
        };
    }

    private static float ReadFloat(IDictionary? dict, string key, float fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        float val = raw switch
        {
            float f => f,
            double d => (float)d,
            int i => i,
            uint ui => ui,
            long l => l,
            short s => s,
            ushort us => us,
            byte b => b,
            _ => float.TryParse(raw.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback
        };
        return float.IsFinite(val) ? val : fallback;
    }

    private static bool ReadBool(IDictionary? dict, string key, bool fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        return raw switch
        {
            bool b => b,
            byte by => by != 0,
            sbyte sb => sb != 0,
            int i => i != 0,
            uint ui => ui != 0,
            short s => s != 0,
            long l => l != 0,
            _ => bool.TryParse(raw.ToString(), out var parsed) ? parsed : fallback
        };
    }

    private static Vector2 ReadVector2(IDictionary? dict, string key, Vector2 fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        if (raw is Vector2 v2)
        {
            return SanitizeVector2(v2, fallback);
        }

        if (raw is IDictionary nested)
        {
            float x = ReadFloat(nested, "x", fallback.X);
            float y = ReadFloat(nested, "y", fallback.Y);
            return new Vector2(x, y);
        }

        return fallback;
    }

    private static Vector4 ReadVector4(IDictionary? dict, string key, Vector4 fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        if (raw is Vector4 v4)
        {
            return SanitizeVector4(v4, fallback);
        }

        if (raw is IDictionary nested)
        {
            float x = ReadFloat(nested, "x", fallback.X);
            float y = ReadFloat(nested, "y", fallback.Y);
            float z = ReadFloat(nested, "z", fallback.Z);
            float w = ReadFloat(nested, "w", fallback.W);
            return new Vector4(x, y, z, w);
        }

        return fallback;
    }

    private static Vector4 ReadRectAsVector4(IDictionary? dict, string key, Vector4 fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        if (raw is Vector4 v4)
        {
            return SanitizeVector4(v4, fallback);
        }

        if (raw is IDictionary nested)
        {
            float x = ReadFloat(nested, "x", fallback.X);
            float y = ReadFloat(nested, "y", fallback.Y);
            float w = ReadFloat(nested, "width", ReadFloat(nested, "z", fallback.Z));
            float h = ReadFloat(nested, "height", ReadFloat(nested, "w", fallback.W));
            return new Vector4(x, y, w, h);
        }

        return fallback;
    }

    private static Color ReadColor(IDictionary? dict, string key, Color fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        if (raw is Color c)
        {
            return new Color(
                float.IsFinite(c.R) ? Math.Clamp(c.R, 0f, 1f) : fallback.R,
                float.IsFinite(c.G) ? Math.Clamp(c.G, 0f, 1f) : fallback.G,
                float.IsFinite(c.B) ? Math.Clamp(c.B, 0f, 1f) : fallback.B,
                float.IsFinite(c.A) ? Math.Clamp(c.A, 0f, 1f) : fallback.A);
        }

        if (raw is IDictionary nested)
        {
            float r = Math.Clamp(ReadFloat(nested, "r", fallback.R), 0f, 1f);
            float g = Math.Clamp(ReadFloat(nested, "g", fallback.G), 0f, 1f);
            float b = Math.Clamp(ReadFloat(nested, "b", fallback.B), 0f, 1f);
            float a = Math.Clamp(ReadFloat(nested, "a", fallback.A), 0f, 1f);
            return new Color(r, g, b, a);
        }

        return fallback;
    }

    private static Color ReadColor32(IDictionary? dict, string key, Color fallback)
    {
        if (!TryGetValue(dict, key, out var raw) || raw == null)
        {
            return fallback;
        }

        if (raw is IDictionary nested)
        {
            if (HasKeyExactOrInsensitive(nested, "rgba"))
            {
                uint rgba = ReadUInt(nested, "rgba", 0xFFFFFFFFu);
                return new Color(
                    (rgba & 0xFFu) / 255f,
                    ((rgba >> 8) & 0xFFu) / 255f,
                    ((rgba >> 16) & 0xFFu) / 255f,
                    ((rgba >> 24) & 0xFFu) / 255f);
            }

            if (HasKeyExactOrInsensitive(nested, "r"))
            {
                float r = ReadFloat(nested, "r", 255f);
                float g = ReadFloat(nested, "g", 255f);
                float b = ReadFloat(nested, "b", 255f);
                float a = ReadFloat(nested, "a", 255f);
                float div = (r > 1f || g > 1f || b > 1f || a > 1f) ? 255f : 1f;
                return new Color(
                    Math.Clamp(r / div, 0f, 1f),
                    Math.Clamp(g / div, 0f, 1f),
                    Math.Clamp(b / div, 0f, 1f),
                    Math.Clamp(a / div, 0f, 1f));
            }
        }

        if (raw is uint packedU)
        {
            return new Color(
                (packedU & 0xFFu) / 255f,
                ((packedU >> 8) & 0xFFu) / 255f,
                ((packedU >> 16) & 0xFFu) / 255f,
                ((packedU >> 24) & 0xFFu) / 255f);
        }

        if (raw is int packedI)
        {
            uint packed = unchecked((uint)packedI);
            return new Color(
                (packed & 0xFFu) / 255f,
                ((packed >> 8) & 0xFFu) / 255f,
                ((packed >> 16) & 0xFFu) / 255f,
                ((packed >> 24) & 0xFFu) / 255f);
        }

        return fallback;
    }

    private static bool TryReadPPtr(IDictionary? dict, string key, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        var nested = GetNestedDictionary(dict, key);
        if (nested == null)
        {
            return false;
        }

        return TryParsePPtrDictionary(nested, out fileId, out pathId);
    }

    private static bool TryParsePPtrDictionary(IDictionary? nested, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (nested == null || !HasKeyExactOrInsensitive(nested, "m_PathID"))
        {
            return false;
        }

        fileId = ReadInt(nested, "m_FileID", 0);
        pathId = ReadLong(nested, "m_PathID", 0L);
        return pathId != 0;
    }
}
