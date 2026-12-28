#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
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
        "TMP_SubMeshUI",
        "TMP_SubMesh",
        "TMP_SpriteAsset",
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

                while (queue.Count > 0)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var cur = queue.Dequeue();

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

            while (queue.Count > 0)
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

        var document = new UiPreviewDocument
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
        ctx.MarkResourcesTransferred();
        return document;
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

    /// <summary>
    /// Extracts the unmodified single-channel signed-distance values from a TMP SDF atlas texture
    /// into an Alpha8 bitmap so shaders can evaluate face dilation, outline, softness, and underlay accurately.
    /// </summary>
    public static SKBitmap ExtractTmpSdfDistanceBitmap(SKBitmap rawAtlas)
    {
        ArgumentNullException.ThrowIfNull(rawAtlas);
        int width = rawAtlas.Width;
        int height = rawAtlas.Height;
        if (width <= 0 || height <= 0)
        {
            return new SKBitmap(1, 1, SKColorType.Alpha8, SKAlphaType.Premul);
        }

        if (rawAtlas.ColorType == SKColorType.Alpha8 || rawAtlas.ColorType == SKColorType.Gray8)
        {
            var copy = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
            var srcSpan = rawAtlas.GetPixelSpan();
            var dstSpan = copy.GetWritablePixelSpan();
            int srcStride = rawAtlas.RowBytes;
            int dstStride = copy.RowBytes;
            for (int y = 0; y < height; y++)
            {
                srcSpan.Slice(y * srcStride, width).CopyTo(dstSpan.Slice(y * dstStride, width));
            }
            GC.KeepAlive(rawAtlas);
            GC.KeepAlive(copy);
            return copy;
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

            byte minA = 255;
            byte maxA = 0;
            byte minR = 255;
            byte maxR = 0;
            int stepY = Math.Max(1, height / 64);
            int stepX = Math.Max(1, width / 64);
            for (int y = 0; y < height; y += stepY)
            {
                var row = srcPixels.Slice(y * srcRowBytes, width * 4);
                for (int x = 0; x < width; x += stepX)
                {
                    int off = x * 4;
                    byte r = row[off + 2];
                    byte a = row[off + 3];
                    if (a < minA) minA = a;
                    if (a > maxA) maxA = a;
                    if (r < minR) minR = r;
                    if (r > maxR) maxR = r;
                }
            }

            if (minA == maxA && minR == maxR)
            {
                for (int y = 0; y < height; y++)
                {
                    var row = srcPixels.Slice(y * srcRowBytes, width * 4);
                    for (int x = 0; x < width; x++)
                    {
                        int off = x * 4;
                        byte r = row[off + 2];
                        byte a = row[off + 3];
                        if (a < minA) minA = a;
                        if (a > maxA) maxA = a;
                        if (r < minR) minR = r;
                        if (r > maxR) maxR = r;
                        if (minA < maxA)
                        {
                            break;
                        }
                    }
                    if (minA < maxA)
                    {
                        break;
                    }
                }
            }

            int channelOffset = (minA < maxA || minR == maxR) ? 3 : 2;
            var dst = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
            try
            {
                var dstPixels = dst.GetWritablePixelSpan();
                int dstRowBytes = dst.RowBytes;
                for (int y = 0; y < height; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcRowBytes, width * 4);
                    var dstRow = dstPixels.Slice(y * dstRowBytes, width);
                    for (int x = 0; x < width; x++)
                    {
                        dstRow[x] = srcRow[x * 4 + channelOffset];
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

    private sealed class DefaultTmpFontDiscoveryCache
    {
        public readonly object SyncRoot = new();
        public bool Probed;
        public List<(SerializedFile File, long PathId)> Candidates = new();
    }

    private readonly record struct MonoScriptIdentity(
        string ClassName,
        string Namespace,
        string AssemblyName,
        MonoScript? Script);

    private static readonly ConditionalWeakTable<AssetsManager, DefaultTmpFontDiscoveryCache> DefaultTmpFontCacheByManager = new();

    private sealed class BuildContext : IDisposable
    {
        private readonly Dictionary<SerializedFile, FileReader> _sharedReaders = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(SerializedFile Source, int FileId), SerializedFile> _externalFileCache = new();
        private readonly Dictionary<(SerializedFile File, long PathId), AssetStudio.Object> _sharedAssetCache = new();
        private readonly Dictionary<(SerializedFile Source, int FileId, long PathId), AssetStudio.Object?> _fallbackPPtrCache = new();
        private readonly Dictionary<(SerializedFile? Source, int FileId, long PathId), MonoScriptIdentity> _monoScriptIdentityCache = new();
        private readonly Dictionary<SerializedFile, AssemblyLoader?> _localAutoAssemblyLoaders = new(ReferenceEqualityComparer.Instance);
        private bool _resourcesTransferred;

        public BuildContext(UiAssetResolver resolver, CancellationToken cancellationToken)
        {
            Resolver = resolver;
            CancellationToken = cancellationToken;
        }

        public void MarkResourcesTransferred() => _resourcesTransferred = true;

        public UiAssetResolver Resolver { get; }
        public CancellationToken CancellationToken { get; }
        public UiPreviewResourceBank Resources { get; } = new();
        public Dictionary<long, UiPreviewNode> NodesByPathId { get; } = new();
        public HashSet<(SerializedFile?, long)> VisitedGameObjects { get; } = new();
        public HashSet<string> FailedResourceKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> InProgressTmpFontKeys { get; } = new(StringComparer.Ordinal);
        public UiPreviewCanvasSettings? RootCanvasSettings { get; set; }
        public UiPreviewScalerSettings? RootScalerSettings { get; set; }
        public string? PrimaryResolvedTmpFontKey { get; set; }
        public string PrimaryResolvedTmpFontName { get; set; } = string.Empty;
        public bool ProbedFallbackTmpFont { get; set; }
        public string? FallbackTmpFontKey { get; set; }
        public string FallbackTmpFontName { get; set; } = string.Empty;

        public int TotalNodeCount { get; set; }
        public int ImageCount { get; set; }
        public int TextCount { get; set; }
        public int TmpTextCount { get; set; }
        public int UnreadableMonoBehaviourCount { get; set; }
        public int UnresolvedSpriteCount { get; set; }
        public int UnresolvedFontCount { get; set; }

        public Dictionary<(SerializedFile File, long PathId), AssetStudio.Object> SharedAssetCache => _sharedAssetCache;
        public Dictionary<(SerializedFile Source, int FileId, long PathId), AssetStudio.Object?> FallbackPPtrCache => _fallbackPPtrCache;
        public Dictionary<(SerializedFile? Source, int FileId, long PathId), MonoScriptIdentity> MonoScriptIdentityCache => _monoScriptIdentityCache;

        public AssemblyLoader? GetOrLoadAutoAssemblyLoader(SerializedFile? sf)
        {
            if (sf == null)
            {
                return null;
            }

            if (sf.assetsManager != null)
            {
                return UiAndParticleSceneLoader.TryGetOrLoadAutoAssemblyLoader(sf);
            }

            if (_localAutoAssemblyLoaders.TryGetValue(sf, out var cached))
            {
                return cached;
            }

            var loaded = UiAndParticleSceneLoader.TryGetOrLoadAutoAssemblyLoader(sf);
            _localAutoAssemblyLoaders[sf] = loaded;
            return loaded;
        }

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
            _monoScriptIdentityCache.Clear();
            foreach (var loader in _localAutoAssemblyLoaders.Values)
            {
                try
                {
                    loader?.Clear();
                }
                catch
                {
                }
            }
            _localAutoAssemblyLoaders.Clear();
            if (!_resourcesTransferred)
            {
                try
                {
                    Resources.Dispose();
                }
                catch
                {
                }
            }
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

            if (childNode.TmpSubMesh != null && frame.Node.TmpText != null)
            {
                if (frame.Node.TmpText.SubMeshes is List<UiPreviewTmpSubMeshData> existingSubs)
                {
                    existingSubs.Add(childNode.TmpSubMesh);
                }
                else
                {
                    var updated = new List<UiPreviewTmpSubMeshData>(frame.Node.TmpText.SubMeshes.Count + 1);
                    updated.AddRange(frame.Node.TmpText.SubMeshes);
                    updated.Add(childNode.TmpSubMesh);
                    frame.Node.TmpText = new UiPreviewTmpTextData
                    {
                        Text = frame.Node.TmpText.Text,
                        Color = frame.Node.TmpText.Color,
                        EnableVertexGradient = frame.Node.TmpText.EnableVertexGradient,
                        TopLeft = frame.Node.TmpText.TopLeft,
                        TopRight = frame.Node.TmpText.TopRight,
                        BottomLeft = frame.Node.TmpText.BottomLeft,
                        BottomRight = frame.Node.TmpText.BottomRight,
                        FontSize = frame.Node.TmpText.FontSize,
                        EnableAutoSizing = frame.Node.TmpText.EnableAutoSizing,
                        FontSizeMin = frame.Node.TmpText.FontSizeMin,
                        FontSizeMax = frame.Node.TmpText.FontSizeMax,
                        FontStyle = frame.Node.TmpText.FontStyle,
                        HorizontalAlignment = frame.Node.TmpText.HorizontalAlignment,
                        VerticalAlignment = frame.Node.TmpText.VerticalAlignment,
                        TextAlignment = frame.Node.TmpText.TextAlignment,
                        WordWrapping = frame.Node.TmpText.WordWrapping,
                        RichText = frame.Node.TmpText.RichText,
                        LineSpacing = frame.Node.TmpText.LineSpacing,
                        CharacterSpacing = frame.Node.TmpText.CharacterSpacing,
                        Margin = frame.Node.TmpText.Margin,
                        OverflowMode = frame.Node.TmpText.OverflowMode,
                        OutlineColor = frame.Node.TmpText.OutlineColor,
                        OutlineWidth = frame.Node.TmpText.OutlineWidth,
                        ShadowColor = frame.Node.TmpText.ShadowColor,
                        ShadowOffset = frame.Node.TmpText.ShadowOffset,
                        SdfMaterial = frame.Node.TmpText.SdfMaterial,
                        EnableKerning = frame.Node.TmpText.EnableKerning,
                        TmpFontResourceKey = frame.Node.TmpText.TmpFontResourceKey,
                        SpriteAssetResourceKey = frame.Node.TmpText.SpriteAssetResourceKey,
                        FontName = frame.Node.TmpText.FontName,
                        SubMeshes = updated
                    };
                }
            }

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
        UiPreviewTmpSubMeshData? tmpSubMeshData = null;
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
                        ref tmpSubMeshData,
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
                    LocalRotation = SanitizeQuaternion(transform.m_LocalRotation),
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
            TmpSubMesh = tmpSubMeshData,
            IsTmpSubMesh = tmpSubMeshData != null,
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
        ref UiPreviewTmpSubMeshData? tmpSubMeshData,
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

        if (IsTmpSubMesh(className))
        {
            tmpSubMeshData = ExtractTmpSubMeshData(mb, fields, ctx);
            return;
        }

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
            LocalRotation = SanitizeQuaternion(rt.m_LocalRotation),
            LocalRotationZDegrees = ExtractRotationZDegrees(rt.m_LocalRotation),
            LocalScale = SanitizeVector3(rt.m_LocalScale, Vector3.One),
            IsRectTransform = true
        };
    }

    private static UiPreviewCanvasSettings ExtractCanvasSettings(IDictionary? fields, out UiPreviewCanvasOverrideData overrideData)
    {
        int renderMode = ReadInt(fields, "m_RenderMode", 0);
        int sortingLayerId = ReadInt(fields, "m_SortingLayerID", 0);
        int sortingOrder = ReadInt(fields, "m_SortingOrder", 0);
        int targetDisplay = ReadInt(fields, "m_TargetDisplay", 0);
        bool pixelPerfect = ReadBool(fields, "m_PixelPerfect", false);
        bool overrideSorting = ReadBool(fields, "m_OverrideSorting", false);
        int additionalShaderChannels = ReadInt(fields, "m_AdditionalShaderChannelsFlag", 0);
        float planeDistance = ReadFloat(fields, "m_PlaneDistance", 100f);
        if (!float.IsFinite(planeDistance) || planeDistance <= 0f)
        {
            planeDistance = 100f;
        }

        int camFileId = 0;
        long camPathId = 0;
        TryReadPPtr(fields, "m_Camera", out camFileId, out camPathId);

        overrideData = new UiPreviewCanvasOverrideData
        {
            OverrideSorting = overrideSorting,
            SortingOrder = sortingOrder
        };

        return new UiPreviewCanvasSettings
        {
            RenderMode = renderMode is >= 0 and <= 2 ? renderMode : 0,
            CameraFileId = camFileId,
            CameraPathId = camPathId,
            PlaneDistance = planeDistance,
            SortingLayerId = sortingLayerId,
            SortingOrder = sortingOrder,
            TargetDisplay = targetDisplay,
            PixelPerfect = pixelPerfect,
            OverrideSorting = overrideSorting,
            AdditionalShaderChannelsFlag = additionalShaderChannels,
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

        int physicalUnit = ReadInt(fields, "m_PhysicalUnit", 3);
        if (physicalUnit is < 0 or > 4) physicalUnit = 3;

        float fallbackScreenDpi = ReadFloat(fields, "m_FallbackScreenDPI", ReadFloat(fields, "m_FallbackSpriteDPI", 96f));
        if (!float.IsFinite(fallbackScreenDpi) || fallbackScreenDpi <= 0f) fallbackScreenDpi = 96f;

        float defaultSpriteDpi = ReadFloat(fields, "m_DefaultSpriteDPI", 96f);
        if (!float.IsFinite(defaultSpriteDpi) || defaultSpriteDpi <= 0f) defaultSpriteDpi = 96f;

        float dynamicPpu = ReadFloat(fields, "m_DynamicPixelsPerUnit", 1f);
        if (!float.IsFinite(dynamicPpu) || dynamicPpu <= 0f) dynamicPpu = 1f;

        return new UiPreviewScalerSettings
        {
            ScaleMode = scaleMode is >= 0 and <= 2 ? scaleMode : 0,
            ReferenceResolution = refRes,
            ScaleFactor = scaleFactor,
            ScreenMatchMode = screenMatchMode is >= 0 and <= 2 ? screenMatchMode : 0,
            MatchWidthOrHeight = match,
            ReferencePixelsPerUnit = refPpu,
            PhysicalUnit = physicalUnit,
            FallbackScreenDpi = fallbackScreenDpi,
            DefaultSpriteDpi = defaultSpriteDpi,
            DynamicPixelsPerUnit = dynamicPpu,
            ScreenDpi = fallbackScreenDpi,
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
        string? bitmapFontKey = null;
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
                bitmapFontKey = EnsureLegacyBitmapFontLoaded(unityFont, ctx);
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
            BitmapFontResourceKey = bitmapFontKey,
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
        }

        // In Unity TextMeshPro, a null/unresolved m_fontAsset automatically binds TMP_Settings.defaultFontAsset
        // (or falls back to an available renderable TMP_FontAsset in the project/canvas).
        bool hasRenderableFont = !string.IsNullOrEmpty(tmpFontKey)
            && ctx.Resources.TryGetTmpFont(tmpFontKey, out var resolvedTmpEntry)
            && resolvedTmpEntry is { HasRenderableAtlas: true };

        if (!hasRenderableFont)
        {
            var fallbackKey = ResolveFallbackTmpFontAsset(mb.assetsFile, ctx, out var fallbackName);
            if (!string.IsNullOrEmpty(fallbackKey))
            {
                tmpFontKey = fallbackKey;
                if (string.IsNullOrWhiteSpace(fontName))
                {
                    fontName = fallbackName;
                }
            }
            else if (string.IsNullOrEmpty(tmpFontKey))
            {
                ctx.UnresolvedFontCount++;
            }
        }

        bool enableKerning = ReadBool(fields, "m_enableKerning", true);
        if (!HasKeyExactOrInsensitive(fields, "m_enableKerning") && HasKeyExactOrInsensitive(fields, "m_ActiveFontFeatures"))
        {
            bool foundKern = false;
            int featCount = 0;
            foreach (var fItem in EnumerateCollection(fields, "m_ActiveFontFeatures"))
            {
                featCount++;
                uint tag = fItem switch
                {
                    uint u => u,
                    int ii => unchecked((uint)ii),
                    _ => 0u
                };
                if (tag == 0x6B65726Eu || tag == 1801810542u)
                {
                    foundKern = true;
                    break;
                }
            }
            if (featCount > 0)
            {
                enableKerning = foundKern;
            }
        }

        string? spriteAssetKey = null;
        if (TryReadPPtr(fields, "m_spriteAsset", out int sprFileId, out long sprPathId) && sprPathId != 0)
        {
            var resolvedSpr = ResolveObjectByPPtr(mb.assetsFile, sprFileId, sprPathId, ctx, cacheInBuildScope: true);
            if (resolvedSpr is MonoBehaviour sprMb)
            {
                spriteAssetKey = EnsureTmpSpriteAssetLoaded(sprMb, ctx);
            }
        }

        UiPreviewTmpSdfMaterialParams sdfParams = UiPreviewTmpSdfMaterialParams.Default;
        if (!string.IsNullOrEmpty(tmpFontKey) && ctx.Resources.TryGetTmpFont(tmpFontKey, out var fontEntryForMat) && fontEntryForMat != null)
        {
            sdfParams = fontEntryForMat.DefaultMaterialParams;
        }

        Color outlineColor = new(0f, 0f, 0f, 0f);
        float outlineWidth = 0f;
        Color shadowColor = new(0f, 0f, 0f, 0f);
        Vector2 shadowOffset = Vector2.Zero;
        ExtractTmpMaterialParams(mb.assetsFile, fields, fontSize, ctx, ref sdfParams, ref outlineColor, ref outlineWidth, ref shadowColor, ref shadowOffset);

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
            SdfMaterial = sdfParams,
            EnableKerning = enableKerning,
            TmpFontResourceKey = tmpFontKey,
            SpriteAssetResourceKey = spriteAssetKey,
            FontName = fontName
        };
    }

    private static UiPreviewTmpSubMeshData ExtractTmpSubMeshData(MonoBehaviour mb, IDictionary fields, BuildContext ctx)
    {
        string? fontKey = null;
        if (TryReadPPtr(fields, "m_fontAsset", out int fId, out long pId) && pId != 0)
        {
            if (ResolveObjectByPPtr(mb.assetsFile, fId, pId, ctx, cacheInBuildScope: true) is MonoBehaviour fontMb)
            {
                fontKey = EnsureTmpFontAssetLoaded(fontMb, ctx, out _);
            }
        }

        string? spriteAssetKey = null;
        bool isSprite = false;
        if (TryReadPPtr(fields, "m_spriteAsset", out int sfId, out long spId) && spId != 0)
        {
            isSprite = true;
            if (ResolveObjectByPPtr(mb.assetsFile, sfId, spId, ctx, cacheInBuildScope: true) is MonoBehaviour sprMb)
            {
                spriteAssetKey = EnsureTmpSpriteAssetLoaded(sprMb, ctx);
            }
        }

        var sdf = UiPreviewTmpSdfMaterialParams.Default;
        if (!string.IsNullOrEmpty(fontKey) && ctx.Resources.TryGetTmpFont(fontKey, out var fontEntry) && fontEntry != null)
        {
            sdf = fontEntry.DefaultMaterialParams;
        }

        string matName = string.Empty;
        Material? mat = ResolveTmpMaterial(mb.assetsFile, fields, ctx);
        if (mat != null)
        {
            matName = mat.m_Name ?? string.Empty;
            sdf = ReadTmpMaterialSdfParams(mat, sdf);
        }

        bool isDefaultMat = ReadBool(fields, "m_isDefaultMaterial", true);
        return new UiPreviewTmpSubMeshData
        {
            MaterialName = matName,
            FontResourceKey = fontKey,
            SpriteAssetResourceKey = spriteAssetKey,
            SdfMaterial = sdf,
            IsFallbackMaterial = !isDefaultMat && !isSprite,
            IsSpriteSubMesh = isSprite
        };
    }

    private static Material? ResolveTmpMaterial(SerializedFile? sourceFile, IDictionary fields, BuildContext ctx)
    {
        foreach (var key in new[] { "m_sharedMaterial", "m_Material", "m_fontMaterial", "material" })
        {
            if (TryReadPPtr(fields, key, out int f, out long p) && p != 0)
            {
                if (ResolveObjectByPPtr(sourceFile, f, p, ctx, cacheInBuildScope: true) is Material mat)
                {
                    return mat;
                }
            }
        }
        return null;
    }

    private static UiPreviewTmpSdfMaterialParams ReadTmpMaterialSdfParams(Material mat, UiPreviewTmpSdfMaterialParams baseline)
    {
        if (mat.m_SavedProperties == null)
        {
            return baseline;
        }

        bool outlineEnabled = HasMaterialKeyword(mat, "OUTLINE_ON");
        bool underlayEnabled = HasMaterialKeyword(mat, "UNDERLAY_ON") || HasMaterialKeyword(mat, "UNDERLAY_INNER");

        float faceDilate = TryGetMaterialFloat(mat, "_FaceDilate", baseline.FaceDilate);
        float outlineWidth = TryGetMaterialFloat(mat, "_OutlineWidth", baseline.OutlineWidth);
        float outlineSoftness = TryGetMaterialFloat(mat, "_OutlineSoftness", baseline.OutlineSoftness);
        var outlineColor = TryGetMaterialColor(mat, "_OutlineColor", baseline.OutlineColor);
        var underlayColor = TryGetMaterialColor(mat, "_UnderlayColor", baseline.UnderlayColor);
        float underlayOffsetX = TryGetMaterialFloat(mat, "_UnderlayOffsetX", baseline.UnderlayOffsetX);
        float underlayOffsetY = TryGetMaterialFloat(mat, "_UnderlayOffsetY", baseline.UnderlayOffsetY);
        float underlayDilate = TryGetMaterialFloat(mat, "_UnderlayDilate", baseline.UnderlayDilate);
        float underlaySoftness = TryGetMaterialFloat(mat, "_UnderlaySoftness", baseline.UnderlaySoftness);
        float gradientScale = TryGetMaterialFloat(mat, "_GradientScale", baseline.GradientScale);
        float texW = TryGetMaterialFloat(mat, "_TextureWidth", baseline.TextureWidth);
        float texH = TryGetMaterialFloat(mat, "_TextureHeight", baseline.TextureHeight);
        float weightNormal = TryGetMaterialFloat(mat, "_WeightNormal", baseline.WeightNormal);
        float weightBold = TryGetMaterialFloat(mat, "_WeightBold", baseline.WeightBold);
        float ratioA = TryGetMaterialFloat(mat, "_ScaleRatioA", baseline.ScaleRatioA);
        float ratioB = TryGetMaterialFloat(mat, "_ScaleRatioB", baseline.ScaleRatioB);
        float ratioC = TryGetMaterialFloat(mat, "_ScaleRatioC", baseline.ScaleRatioC);

        return new UiPreviewTmpSdfMaterialParams(
            FaceDilate: faceDilate,
            OutlineWidth: MathF.Max(0f, outlineWidth),
            OutlineSoftness: MathF.Max(0f, outlineSoftness),
            OutlineColor: outlineColor,
            UnderlayColor: underlayColor,
            UnderlayOffsetX: underlayOffsetX,
            UnderlayOffsetY: underlayOffsetY,
            UnderlayDilate: underlayDilate,
            UnderlaySoftness: MathF.Max(0f, underlaySoftness),
            GradientScale: gradientScale > 1e-4f ? gradientScale : 5f,
            TextureWidth: texW > 0f ? texW : 512f,
            TextureHeight: texH > 0f ? texH : 512f,
            HasOutline: (outlineEnabled || outlineWidth > 0.001f) && outlineWidth > 0.001f && outlineColor.A > 0.001f,
            HasUnderlay: (underlayEnabled || (underlayColor.A > 0.001f && (MathF.Abs(underlayOffsetX) > 0.001f || MathF.Abs(underlayOffsetY) > 0.001f || MathF.Abs(underlayDilate) > 0.001f))) && underlayColor.A > 0.001f,
            WeightNormal: weightNormal,
            WeightBold: weightBold,
            ScaleRatioA: ratioA > 1e-4f ? ratioA : 1f,
            ScaleRatioB: ratioB > 1e-4f ? ratioB : 1f,
            ScaleRatioC: ratioC > 1e-4f ? ratioC : 1f);
    }

    private static void ExtractTmpMaterialParams(
        SerializedFile? sourceFile,
        IDictionary fields,
        float fontSize,
        BuildContext ctx,
        ref UiPreviewTmpSdfMaterialParams sdfParams,
        ref Color outlineColor,
        ref float outlineWidth,
        ref Color shadowColor,
        ref Vector2 shadowOffset)
    {
        var mat = ResolveTmpMaterial(sourceFile, fields, ctx);
        if (mat?.m_SavedProperties == null)
        {
            return;
        }

        sdfParams = ReadTmpMaterialSdfParams(mat, sdfParams);

        if (sdfParams.HasOutline)
        {
            outlineColor = sdfParams.OutlineColor;
            outlineWidth = MathF.Max(0f, sdfParams.OutlineWidth * MathF.Max(1f, fontSize) * 0.12f);
        }

        if (sdfParams.HasUnderlay)
        {
            float pxScale = MathF.Max(1f, fontSize) * 0.10f;
            shadowColor = sdfParams.UnderlayColor;
            shadowOffset = new Vector2(
                sdfParams.UnderlayOffsetX * pxScale,
                -sdfParams.UnderlayOffsetY * pxScale);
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

    private static string? EnsureLegacyBitmapFontLoaded(Font unityFont, BuildContext ctx)
    {
        if (unityFont.m_CharacterRects is not { Length: > 0 } rects)
        {
            return null;
        }

        string key = BuildResourceKey("bmpfont", unityFont.assetsFile, unityFont.m_PathID);
        if (ctx.Resources.ContainsBitmapFont(key))
        {
            return key;
        }
        if (ctx.FailedResourceKeys.Contains(key))
        {
            return null;
        }

        Texture2D? atlasTex = null;
        if (unityFont.m_Texture != null && !unityFont.m_Texture.IsNull)
        {
            atlasTex = ResolveObjectByPPtr(unityFont.assetsFile, unityFont.m_Texture.m_FileID, unityFont.m_Texture.m_PathID, ctx, cacheInBuildScope: true) as Texture2D;
        }
        if (atlasTex == null && unityFont.m_DefaultMaterial != null && !unityFont.m_DefaultMaterial.IsNull)
        {
            if (ResolveObjectByPPtr(unityFont.assetsFile, unityFont.m_DefaultMaterial.m_FileID, unityFont.m_DefaultMaterial.m_PathID, ctx, cacheInBuildScope: true) is Material mat &&
                mat.m_SavedProperties?.m_TexEnvs is { Length: > 0 } texEnvs)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    var tp = texEnvs[i].Value?.m_Texture;
                    if (tp == null || tp.IsNull) continue;
                    if (ResolveObjectByPPtr(mat.assetsFile ?? unityFont.assetsFile, tp.m_FileID, tp.m_PathID, ctx, cacheInBuildScope: true) is Texture2D matTex)
                    {
                        if (string.Equals(texEnvs[i].Key, "_MainTex", StringComparison.OrdinalIgnoreCase))
                        {
                            atlasTex = matTex;
                            break;
                        }
                        atlasTex ??= matTex;
                    }
                }
            }
        }

        if (atlasTex == null)
        {
            ctx.FailedResourceKeys.Add(key);
            return null;
        }

        SKBitmap? bmp = null;
        try
        {
            bmp = atlasTex.ConvertToImage(flip: true);
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
            {
                bmp?.Dispose();
                ctx.FailedResourceKeys.Add(key);
                return null;
            }

            var chars = new Dictionary<uint, FontCharacterRect>(rects.Length);
            for (int i = 0; i < rects.Length; i++)
            {
                if (rects[i].Index >= 0)
                {
                    chars[(uint)rects[i].Index] = rects[i];
                }
            }

            var kerning = new Dictionary<ulong, float>();
            if (unityFont.m_KerningValues != null)
            {
                for (int i = 0; i < unityFont.m_KerningValues.Length; i++)
                {
                    var kv = unityFont.m_KerningValues[i];
                    kerning[((ulong)kv.First << 32) | kv.Second] = kv.Value;
                }
            }

            ctx.Resources.AddBitmapFont(key, new UiPreviewBitmapFontEntry
            {
                ResourceKey = key,
                AssetName = unityFont.m_Name ?? string.Empty,
                FontSize = unityFont.m_FontSize > 0f ? unityFont.m_FontSize : 14f,
                LineSpacing = unityFont.m_LineSpacing > 0f ? unityFont.m_LineSpacing : (unityFont.m_FontSize > 0f ? unityFont.m_FontSize * 1.2f : 16f),
                Ascent = unityFont.m_Ascent,
                AtlasBitmap = bmp,
                CharactersByUnicode = chars,
                KerningByPair = kerning
            });
            return key;
        }
        catch
        {
            bmp?.Dispose();
            ctx.FailedResourceKeys.Add(key);
            return null;
        }
    }

    private static string? EnsureTmpSpriteAssetLoaded(MonoBehaviour spriteAssetMb, BuildContext ctx)
    {
        string key = BuildResourceKey("tmpsprite", spriteAssetMb.assetsFile, spriteAssetMb.m_PathID);
        if (ctx.Resources.ContainsTmpSpriteAsset(key))
        {
            return key;
        }
        if (ctx.FailedResourceKeys.Contains(key))
        {
            return null;
        }

        OrderedDictionary? fields = ReadMonoBehaviourFieldsSafe(spriteAssetMb, ctx);
        if (fields == null)
        {
            ctx.FailedResourceKeys.Add(key);
            return null;
        }

        Texture2D? sheetTex = null;
        foreach (var k in new[] { "spriteSheet", "m_SpriteSheet" })
        {
            if (TryReadPPtr(fields, k, out int fId, out long pId) && pId != 0 &&
                ResolveObjectByPPtr(spriteAssetMb.assetsFile, fId, pId, ctx, cacheInBuildScope: true) is Texture2D tex)
            {
                sheetTex = tex;
                break;
            }
        }
        if (sheetTex == null)
        {
            var mat = ResolveTmpMaterial(spriteAssetMb.assetsFile, fields, ctx);
            if (mat?.m_SavedProperties?.m_TexEnvs is { Length: > 0 } texEnvs)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    var tp = texEnvs[i].Value?.m_Texture;
                    if (tp == null || tp.IsNull) continue;
                    if (ResolveObjectByPPtr(mat.assetsFile ?? spriteAssetMb.assetsFile, tp.m_FileID, tp.m_PathID, ctx, cacheInBuildScope: true) is Texture2D matTex)
                    {
                        if (string.Equals(texEnvs[i].Key, "_MainTex", StringComparison.OrdinalIgnoreCase))
                        {
                            sheetTex = matTex;
                            break;
                        }
                        sheetTex ??= matTex;
                    }
                }
            }
        }

        SKBitmap? sheetBmp = null;
        try
        {
            if (sheetTex != null)
            {
                sheetBmp = sheetTex.ConvertToImage(flip: true);
            }
        }
        catch
        {
            sheetBmp?.Dispose();
            sheetBmp = null;
        }

        var byIndex = new Dictionary<int, UiPreviewTmpSpriteGlyph>();
        var byName = new Dictionary<string, UiPreviewTmpSpriteGlyph>(StringComparer.OrdinalIgnoreCase);

        var glyphsByTableIdx = new Dictionary<uint, (float ax, float ay, float aw, float ah, float w, float h, float bx, float by, float adv, float scale)>();
        foreach (var item in EnumerateCollection(fields, "m_SpriteGlyphTable"))
        {
            if (item is not IDictionary gd) continue;
            uint gIdx = ReadUInt(gd, "m_Index", 0);
            var metrics = GetNestedDictionary(gd, "m_Metrics");
            var rect = GetNestedDictionary(gd, "m_GlyphRect");
            float scale = ReadFloat(gd, "m_Scale", 1f);
            if (scale <= 0f) scale = 1f;
            float ax = ReadFloat(rect, "m_X", 0f);
            float ay = ReadFloat(rect, "m_Y", 0f);
            float aw = ReadFloat(rect, "m_Width", 0f);
            float ah = ReadFloat(rect, "m_Height", 0f);
            float w = ReadFloat(metrics, "m_Width", aw);
            float h = ReadFloat(metrics, "m_Height", ah);
            float bx = ReadFloat(metrics, "m_HorizontalBearingX", 0f);
            float by = ReadFloat(metrics, "m_HorizontalBearingY", h);
            float adv = ReadFloat(metrics, "m_HorizontalAdvance", w);
            glyphsByTableIdx[gIdx] = (ax, ay, aw, ah, w, h, bx, by, adv, scale);
        }

        int charIdx = 0;
        foreach (var item in EnumerateCollection(fields, "m_SpriteCharacterTable"))
        {
            if (item is not IDictionary cd) continue;
            string name = ReadString(cd, "m_Name", string.Empty);
            uint unicode = ReadUInt(cd, "m_Unicode", 0);
            uint gIdx = ReadUInt(cd, "m_GlyphIndex", 0);
            float cScale = ReadFloat(cd, "m_Scale", 1f);
            if (cScale <= 0f) cScale = 1f;
            if (glyphsByTableIdx.TryGetValue(gIdx, out var g))
            {
                var entry = new UiPreviewTmpSpriteGlyph(charIdx, name, unicode, g.ax, g.ay, g.aw, g.ah, g.w, g.h, g.bx, g.by, g.adv, g.scale * cScale);
                byIndex[charIdx] = entry;
                if (!string.IsNullOrWhiteSpace(name) && !byName.ContainsKey(name))
                {
                    byName[name] = entry;
                }
            }
            charIdx++;
        }

        if (byIndex.Count == 0)
        {
            int legIdx = 0;
            foreach (var item in EnumerateCollection(fields, "spriteInfoList"))
            {
                if (item is not IDictionary sd) continue;
                string name = ReadString(sd, "name", string.Empty);
                uint unicode = ReadUInt(sd, "unicode", 0);
                float x = ReadFloat(sd, "x", 0f);
                float y = ReadFloat(sd, "y", 0f);
                float w = ReadFloat(sd, "width", 0f);
                float h = ReadFloat(sd, "height", 0f);
                float bx = ReadFloat(sd, "xOffset", 0f);
                float by = ReadFloat(sd, "yOffset", h);
                float adv = ReadFloat(sd, "xAdvance", w);
                float sc = ReadFloat(sd, "scale", 1f);
                if (sc <= 0f) sc = 1f;
                var entry = new UiPreviewTmpSpriteGlyph(legIdx, name, unicode, x, y, w, h, w, h, bx, by, adv, sc);
                byIndex[legIdx] = entry;
                if (!string.IsNullOrWhiteSpace(name) && !byName.ContainsKey(name))
                {
                    byName[name] = entry;
                }
                legIdx++;
            }
        }

        ctx.Resources.AddTmpSpriteAsset(key, new UiPreviewTmpSpriteAssetEntry
        {
            ResourceKey = key,
            AssetName = ReadString(fields, "m_Name", spriteAssetMb.m_Name ?? string.Empty),
            SpriteSheetBitmap = sheetBmp,
            GlyphsByIndex = byIndex,
            GlyphsByName = byName
        });
        return key;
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

        if (!ctx.InProgressTmpFontKeys.Add(key))
        {
            resolvedName = fontAssetMb.m_Name ?? string.Empty;
            return null;
        }

        try
        {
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
            bool isSdf = TmpFontPreviewService.IsSdfRenderMode(renderMode);

            var glyphsByUnicode = ParseTmpGlyphTable(fields);
            var (pairAdjustments, legacyKerning) = ParseTmpKerningTables(fields);

            var atlasTextures = ResolveAllTmpAtlasTextures(fontAssetMb.assetsFile, fields, ctx);
            var sdfPages = new List<SKBitmap?>(atlasTextures.Count);
            var alphaPages = new List<SKBitmap?>(atlasTextures.Count);
            SKBitmap? primaryAlphaAtlas = null;

            for (int pageIndex = 0; pageIndex < atlasTextures.Count; pageIndex++)
            {
                var atlasTex = atlasTextures[pageIndex];
                if (atlasTex == null)
                {
                    sdfPages.Add(null);
                    alphaPages.Add(null);
                    continue;
                }

                try
                {
                    using var rawAtlas = atlasTex.ConvertToImage(flip: true);
                    if (rawAtlas != null && rawAtlas.Width > 0 && rawAtlas.Height > 0)
                    {
                        if (atlasWidth <= 0) atlasWidth = rawAtlas.Width;
                        if (atlasHeight <= 0) atlasHeight = rawAtlas.Height;

                        if (isSdf)
                        {
                            var sdfPage = ExtractTmpSdfDistanceBitmap(rawAtlas);
                            sdfPages.Add(sdfPage);
                            var alphaPage = ConvertTmpAtlasToAlphaBitmap(rawAtlas, isSdf: true);
                            alphaPages.Add(alphaPage);
                            if (pageIndex == 0)
                            {
                                primaryAlphaAtlas = alphaPage;
                            }
                        }
                        else
                        {
                            sdfPages.Add(null);
                            var alphaPage = ConvertTmpAtlasToAlphaBitmap(rawAtlas, isSdf: false);
                            alphaPages.Add(alphaPage);
                            if (pageIndex == 0)
                            {
                                primaryAlphaAtlas = alphaPage;
                            }
                        }
                    }
                    else
                    {
                        sdfPages.Add(null);
                        alphaPages.Add(null);
                    }
                }
                catch
                {
                    sdfPages.Add(null);
                    alphaPages.Add(null);
                }
            }

            var defaultMatParams = new UiPreviewTmpSdfMaterialParams(
                FaceDilate: 0f,
                OutlineWidth: 0f,
                OutlineSoftness: 0f,
                OutlineColor: new Color(0f, 0f, 0f, 1f),
                UnderlayColor: new Color(0f, 0f, 0f, 0f),
                UnderlayOffsetX: 0f,
                UnderlayOffsetY: 0f,
                UnderlayDilate: 0f,
                UnderlaySoftness: 0f,
                GradientScale: MathF.Max(1f, atlasPadding + 1f),
                TextureWidth: atlasWidth > 0 ? atlasWidth : 512f,
                TextureHeight: atlasHeight > 0 ? atlasHeight : 512f,
                HasOutline: false,
                HasUnderlay: false,
                WeightNormal: 0f,
                WeightBold: 0.75f,
                ScaleRatioA: 1f,
                ScaleRatioB: 1f,
                ScaleRatioC: 1f);
            var defaultMat = ResolveTmpMaterial(fontAssetMb.assetsFile, fields, ctx);
            if (defaultMat != null)
            {
                defaultMatParams = ReadTmpMaterialSdfParams(defaultMat, defaultMatParams);
            }

            var fallbackFontKeys = new List<string>();
            foreach (var fbKey in new[] { "m_FallbackFontAssetTable", "fallbackFontAssets", "fallbackFontAssetTable" })
            {
                foreach (var item in EnumerateCollection(fields, fbKey))
                {
                    if (item is IDictionary ptrDict && TryParsePPtrDictionary(ptrDict, out int fbF, out long fbP) && fbP != 0 &&
                        ResolveObjectByPPtr(fontAssetMb.assetsFile, fbF, fbP, ctx, cacheInBuildScope: true) is MonoBehaviour fbMb)
                    {
                        var loadedFbKey = EnsureTmpFontAssetLoaded(fbMb, ctx, out _);
                        if (!string.IsNullOrEmpty(loadedFbKey) && !string.Equals(loadedFbKey, key, StringComparison.Ordinal) &&
                            !fallbackFontKeys.Exists(existingKey => string.Equals(existingKey, loadedFbKey, StringComparison.Ordinal)))
                        {
                            fallbackFontKeys.Add(loadedFbKey);
                        }
                    }
                }
            }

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
                AlphaAtlasBitmap = primaryAlphaAtlas,
                AlphaAtlasPages = alphaPages,
                SdfDistanceAtlasPages = sdfPages,
                FallbackFontResourceKeys = fallbackFontKeys,
                GlyphsByUnicode = glyphsByUnicode,
                GlyphPairAdjustmentsByGlyphIndex = pairAdjustments,
                LegacyKerningByUnicode = legacyKerning,
                DefaultMaterialParams = defaultMatParams,
                FallbackTypeface = fallbackTypeface
            };

            ctx.Resources.AddTmpFont(key, entry);
            resolvedName = !string.IsNullOrWhiteSpace(familyName) ? familyName : assetName;
            if (entry.HasRenderableAtlas && string.IsNullOrEmpty(ctx.PrimaryResolvedTmpFontKey))
            {
                ctx.PrimaryResolvedTmpFontKey = key;
                ctx.PrimaryResolvedTmpFontName = resolvedName;
            }
            return key;
        }
        finally
        {
            ctx.InProgressTmpFontKeys.Remove(key);
        }
    }

    private static List<Texture2D?> ResolveAllTmpAtlasTextures(
        SerializedFile? sourceFile,
        IDictionary fields,
        BuildContext ctx)
    {
        var results = new List<Texture2D?>();
        bool anyNonNull = false;

        foreach (var item in EnumerateCollection(fields, "m_AtlasTextures"))
        {
            if (item is IDictionary ptrDict && TryParsePPtrDictionary(ptrDict, out int fId, out long pId) && pId != 0 &&
                ResolveObjectByPPtr(sourceFile, fId, pId, ctx, cacheInBuildScope: true) is Texture2D tex)
            {
                results.Add(tex);
                anyNonNull = true;
            }
            else
            {
                results.Add(null);
            }
        }

        if (anyNonNull)
        {
            return results;
        }

        results.Clear();
        if (TryReadPPtr(fields, "m_AtlasTexture", out int singleF, out long singleP) && singleP != 0 &&
            ResolveObjectByPPtr(sourceFile, singleF, singleP, ctx, cacheInBuildScope: true) is Texture2D singleTex)
        {
            results.Add(singleTex);
            return results;
        }

        if (TryReadPPtr(fields, "atlas", out int legF, out long legP) && legP != 0 &&
            ResolveObjectByPPtr(sourceFile, legF, legP, ctx, cacheInBuildScope: true) is Texture2D legTex)
        {
            results.Add(legTex);
            return results;
        }

        foreach (var matKey in new[] { "material", "m_Material" })
        {
            if (TryReadPPtr(fields, matKey, out int matF, out long matP) && matP != 0 &&
                ResolveObjectByPPtr(sourceFile, matF, matP, ctx, cacheInBuildScope: true) is Material mat &&
                mat.m_SavedProperties?.m_TexEnvs is { Length: > 0 } texEnvs)
            {
                Texture2D? anyTex = null;
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    var tp = texEnvs[i].Value?.m_Texture;
                    if (tp == null || tp.IsNull)
                    {
                        continue;
                    }
                    if (ResolveObjectByPPtr(mat.assetsFile ?? sourceFile, tp.m_FileID, tp.m_PathID, ctx, cacheInBuildScope: true) is Texture2D matTex)
                    {
                        if (string.Equals(texEnvs[i].Key, "_MainTex", StringComparison.OrdinalIgnoreCase))
                        {
                            results.Add(matTex);
                            return results;
                        }
                        anyTex ??= matTex;
                    }
                }
                if (anyTex != null)
                {
                    results.Add(anyTex);
                    return results;
                }
            }
        }

        return results;
    }

    private static (Dictionary<ulong, UiPreviewGlyphPairAdjustment> PairAdjustments, Dictionary<ulong, float> LegacyKerning) ParseTmpKerningTables(IDictionary fields)
    {
        var pairAdjustments = new Dictionary<ulong, UiPreviewGlyphPairAdjustment>();
        var legacyKerning = new Dictionary<ulong, float>();

        var featureTable = GetNestedDictionary(fields, "m_FontFeatureTable");
        if (featureTable != null)
        {
            foreach (var item in EnumerateCollection(featureTable, "m_GlyphPairAdjustmentRecords"))
            {
                if (item is not IDictionary rec) continue;
                var first = GetNestedDictionary(rec, "m_FirstAdjustmentRecord");
                var second = GetNestedDictionary(rec, "m_SecondAdjustmentRecord");
                if (first == null || second == null) continue;

                uint fIdx = ReadUInt(first, "m_GlyphIndex", 0);
                uint sIdx = ReadUInt(second, "m_GlyphIndex", 0);
                var fVal = GetNestedDictionary(first, "m_GlyphValueRecord");
                var sVal = GetNestedDictionary(second, "m_GlyphValueRecord");

                var adj = new UiPreviewGlyphPairAdjustment(
                    fIdx,
                    sIdx,
                    ReadFloat(fVal, "m_XPlacement", 0f),
                    ReadFloat(fVal, "m_YPlacement", 0f),
                    ReadFloat(fVal, "m_XAdvance", 0f),
                    ReadFloat(fVal, "m_YAdvance", 0f),
                    ReadFloat(sVal, "m_XPlacement", 0f),
                    ReadFloat(sVal, "m_YPlacement", 0f),
                    ReadFloat(sVal, "m_XAdvance", 0f),
                    ReadFloat(sVal, "m_YAdvance", 0f));
                pairAdjustments[((ulong)fIdx << 32) | sIdx] = adj;
            }
        }

        var kernTable = GetNestedDictionary(fields, "m_KerningTable");
        if (kernTable != null)
        {
            foreach (var item in EnumerateCollection(kernTable, "kerningPairs"))
            {
                if (item is not IDictionary kp) continue;
                uint firstGlyph = ReadUInt(kp, "firstGlyph", 0);
                uint secondGlyph = ReadUInt(kp, "secondGlyph", 0);
                float xOff = ReadFloat(kp, "xOffset", 0f);
                if (MathF.Abs(xOff) > 1e-5f)
                {
                    legacyKerning[((ulong)firstGlyph << 32) | secondGlyph] = xOff;
                }
                else
                {
                    var fa = GetNestedDictionary(kp, "firstGlyphAdjustments");
                    var sa = GetNestedDictionary(kp, "secondGlyphAdjustments");
                    if (fa != null || sa != null)
                    {
                        var adj = new UiPreviewGlyphPairAdjustment(
                            firstGlyph,
                            secondGlyph,
                            ReadFloat(fa, "xPlacement", 0f),
                            ReadFloat(fa, "yPlacement", 0f),
                            ReadFloat(fa, "xAdvanceAdjustment", 0f),
                            ReadFloat(fa, "yAdvanceAdjustment", 0f),
                            ReadFloat(sa, "xPlacement", 0f),
                            ReadFloat(sa, "yPlacement", 0f),
                            ReadFloat(sa, "xAdvanceAdjustment", 0f),
                            ReadFloat(sa, "yAdvanceAdjustment", 0f));
                        pairAdjustments[((ulong)firstGlyph << 32) | secondGlyph] = adj;
                    }
                }
            }
        }

        return (pairAdjustments, legacyKerning);
    }

    private static string? ResolveFallbackTmpFontAsset(SerializedFile? sourceFile, BuildContext ctx, out string resolvedName)
    {
        resolvedName = string.Empty;

        if (ctx.ProbedFallbackTmpFont)
        {
            if (!string.IsNullOrEmpty(ctx.FallbackTmpFontKey))
            {
                resolvedName = ctx.FallbackTmpFontName;
                return ctx.FallbackTmpFontKey;
            }
            if (!string.IsNullOrEmpty(ctx.PrimaryResolvedTmpFontKey))
            {
                resolvedName = ctx.PrimaryResolvedTmpFontName;
                return ctx.PrimaryResolvedTmpFontKey;
            }
            return null;
        }

        ctx.ProbedFallbackTmpFont = true;

        var candidates = GetOrDiscoverDefaultTmpFontCandidates(sourceFile, ctx);
        for (int i = 0; i < candidates.Count; i++)
        {
            var (sf, pathId) = candidates[i];
            if (ResolveObjectByPPtr(sf, 0, pathId, ctx, cacheInBuildScope: true) is MonoBehaviour candidateMb)
            {
                var key = EnsureTmpFontAssetLoaded(candidateMb, ctx, out var candName);
                if (!string.IsNullOrEmpty(key)
                    && ctx.Resources.TryGetTmpFont(key, out var entry)
                    && entry is { HasRenderableAtlas: true })
                {
                    ctx.FallbackTmpFontKey = key;
                    ctx.FallbackTmpFontName = candName;
                    resolvedName = candName;
                    return key;
                }
            }
        }

        if (!string.IsNullOrEmpty(ctx.PrimaryResolvedTmpFontKey))
        {
            ctx.FallbackTmpFontKey = ctx.PrimaryResolvedTmpFontKey;
            ctx.FallbackTmpFontName = ctx.PrimaryResolvedTmpFontName;
            resolvedName = ctx.PrimaryResolvedTmpFontName;
            return ctx.PrimaryResolvedTmpFontKey;
        }

        return null;
    }

    private static List<(SerializedFile File, long PathId)> GetOrDiscoverDefaultTmpFontCandidates(
        SerializedFile? sourceFile,
        BuildContext ctx)
    {
        var am = sourceFile?.assetsManager;
        if (am != null)
        {
            var cache = DefaultTmpFontCacheByManager.GetOrCreateValue(am);
            lock (cache.SyncRoot)
            {
                if (cache.Probed)
                {
                    return cache.Candidates;
                }

                cache.Candidates = DiscoverDefaultTmpFontCandidatesCore(am.assetsFileList, ctx);
                cache.Probed = true;
                return cache.Candidates;
            }
        }

        if (sourceFile != null)
        {
            return DiscoverDefaultTmpFontCandidatesCore(new[] { sourceFile }, ctx);
        }

        return new List<(SerializedFile, long)>(0);
    }

    private static List<(SerializedFile File, long PathId)> DiscoverDefaultTmpFontCandidatesCore(
        IReadOnlyList<SerializedFile>? loadedFiles,
        BuildContext ctx)
    {
        var ordered = new List<(SerializedFile File, long PathId)>();
        var seen = new HashSet<(SerializedFile, long)>();
        if (loadedFiles == null || loadedFiles.Count == 0)
        {
            return ordered;
        }

        void AddCandidate(SerializedFile? sf, long pid)
        {
            if (sf != null && pid != 0 && seen.Add((sf, pid)))
            {
                ordered.Add((sf, pid));
            }
        }

        // Snapshot list defensively in case another thread modifies assetsFileList
        var files = new List<SerializedFile>(loadedFiles.Count);
        for (int i = 0; i < loadedFiles.Count; i++)
        {
            var sf = loadedFiles[i];
            if (sf != null)
            {
                files.Add(sf);
            }
        }

        // 1. Collect MonoScript PathIDs for TMP_Settings and TMP_FontAsset (fast: only ClassID 115)
        var settingsScripts = new HashSet<(SerializedFile, long)>();
        var fontAssetScripts = new HashSet<(SerializedFile, long)>();
        for (int f = 0; f < files.Count; f++)
        {
            var sf = files[f];
            var objects = sf.m_Objects;
            if (objects == null) continue;
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i].classID != (int)ClassIDType.MonoScript)
                {
                    continue;
                }
                if (ResolveObjectByPPtr(sf, 0, objects[i].m_PathID, ctx, cacheInBuildScope: true) is MonoScript ms)
                {
                    string shortName = ShortClassName(ms.m_ClassName ?? string.Empty);
                    if (shortName.Equals("TMP_Settings", StringComparison.OrdinalIgnoreCase))
                    {
                        settingsScripts.Add((sf, objects[i].m_PathID));
                    }
                    else if (shortName.Equals("TMP_FontAsset", StringComparison.OrdinalIgnoreCase))
                    {
                        fontAssetScripts.Add((sf, objects[i].m_PathID));
                    }
                }
            }
        }

        var rawFontAssets = new List<(SerializedFile File, long PathId, int Priority)>();

        for (int f = 0; f < files.Count; f++)
        {
            var sf = files[f];
            var objects = sf.m_Objects;
            if (objects == null || objects.Count == 0)
            {
                continue;
            }

            // Fast map of local (fileId, pathId) script PPtrs for this file
            var localSettingsPtrs = BuildLocalScriptPPtrSet(sf, settingsScripts);
            var localFontPtrs = BuildLocalScriptPPtrSet(sf, fontAssetScripts);
            var sharedReader = ctx.GetSharedReader(sf);
            // Deduplicate per SerializedType (0=other, 1=TMP_Settings, 2=TMP_FontAsset) so huge files
            // probe at most ONE MonoBehaviour header per unique script type instead of scanning every instance.
            var kindByType = new Dictionary<SerializedType, byte>(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < objects.Count; i++)
            {
                var info = objects[i];
                if (info.classID != (int)ClassIDType.MonoBehaviour)
                {
                    continue;
                }

                byte kind = 0;
                var st = info.serializedType;
                if (st != null && kindByType.TryGetValue(st, out kind))
                {
                    if (kind == 0)
                    {
                        continue;
                    }
                }
                else
                {
                    // Fast TypeTree check when embedded TypeTrees exist (zero disk reads!)
                    var nodes = st?.m_Type?.m_Nodes;
                    if (nodes is { Count: > 0 })
                    {
                        for (int n = 0; n < nodes.Count; n++)
                        {
                            string nodeName = nodes[n].m_Name;
                            if (nodeName == "m_defaultFontAsset")
                            {
                                kind = 1;
                                break;
                            }
                            if (nodeName == "m_AtlasTextures" || nodeName == "m_glyphInfoList")
                            {
                                kind = 2;
                                break;
                            }
                        }
                    }
                    else if (sharedReader != null && info.byteSize >= 28 && (localSettingsPtrs.Count > 0 || localFontPtrs.Count > 0))
                    {
                        // Stripped TypeTree: read ONLY the 12-byte m_Script PPtr once per unique SerializedType
                        try
                        {
                            var objReader = new ObjectReader(sharedReader, sf, info);
                            objReader.Reset();
                            SkipObjectAndEditorExtensionHeader(objReader);
                            _ = new PPtr<GameObject>(objReader);
                            _ = objReader.ReadByte();
                            objReader.AlignStream();
                            var scriptPtr = new PPtr<MonoScript>(objReader);
                            var key = (scriptPtr.m_FileID, scriptPtr.m_PathID);
                            if (localSettingsPtrs.Contains(key))
                            {
                                kind = 1;
                            }
                            else if (localFontPtrs.Contains(key))
                            {
                                kind = 2;
                            }
                        }
                        catch
                        {
                            continue;
                        }
                    }
                    else if (sf.TryGetObject(info.m_PathID, out var matObj) && matObj is MonoBehaviour matMb)
                    {
                        var id = TryGetMonoScriptIdentityFast(matMb, ctx);
                        string sn = ShortClassName(id.ClassName);
                        if (sn.Equals("TMP_Settings", StringComparison.OrdinalIgnoreCase))
                        {
                            kind = 1;
                        }
                        else if (sn.Equals("TMP_FontAsset", StringComparison.OrdinalIgnoreCase))
                        {
                            kind = 2;
                        }
                    }

                    if (st != null)
                    {
                        kindByType[st] = kind;
                    }
                }

                bool isSettings = kind == 1;
                bool isFontAsset = kind == 2;

                if (isSettings)
                {
                    if (ResolveObjectByPPtr(sf, 0, info.m_PathID, ctx, cacheInBuildScope: true) is MonoBehaviour settingsMb)
                    {
                        var settingsFields = ReadMonoBehaviourFieldsSafe(settingsMb, ctx);
                        if (settingsFields != null)
                        {
                            if (TryReadPPtr(settingsFields, "m_defaultFontAsset", out int dfid, out long dpid) && dpid != 0)
                            {
                                var resolvedDefault = ResolveObjectByPPtr(settingsMb.assetsFile, dfid, dpid, ctx, cacheInBuildScope: true);
                                if (resolvedDefault is MonoBehaviour defaultFontMb)
                                {
                                    AddCandidate(defaultFontMb.assetsFile, defaultFontMb.m_PathID);
                                }
                            }

                            foreach (var fbItem in EnumerateCollection(settingsFields, "m_fallbackFontAssets"))
                            {
                                if (fbItem is IDictionary fbd && TryParsePPtrDictionary(fbd, out int ffid, out long fpid) && fpid != 0)
                                {
                                    var resolvedFb = ResolveObjectByPPtr(settingsMb.assetsFile, ffid, fpid, ctx, cacheInBuildScope: true);
                                    if (resolvedFb is MonoBehaviour fbFontMb)
                                    {
                                        AddCandidate(fbFontMb.assetsFile, fbFontMb.m_PathID);
                                    }
                                }
                            }
                        }
                    }
                }
                else if (isFontAsset)
                {
                    int prio = 0;
                    if (ResolveObjectByPPtr(sf, 0, info.m_PathID, ctx, cacheInBuildScope: true) is MonoBehaviour faMb)
                    {
                        string faName = faMb.m_Name ?? string.Empty;
                        if (faName.Contains("LiberationSans", StringComparison.OrdinalIgnoreCase)
                            || faName.Contains("ARIAL", StringComparison.OrdinalIgnoreCase))
                        {
                            prio = 20;
                        }
                        else if (faName.Contains("SDF", StringComparison.OrdinalIgnoreCase))
                        {
                            prio = 10;
                        }
                        if (faName.Contains("Fallback", StringComparison.OrdinalIgnoreCase))
                        {
                            prio -= 5;
                        }
                    }
                    rawFontAssets.Add((sf, info.m_PathID, prio));
                }
            }
        }

        rawFontAssets.Sort(static (a, b) => b.Priority.CompareTo(a.Priority));
        for (int i = 0; i < rawFontAssets.Count; i++)
        {
            AddCandidate(rawFontAssets[i].File, rawFontAssets[i].PathId);
        }

        return ordered;
    }

    private static HashSet<(int FileId, long PathId)> BuildLocalScriptPPtrSet(
        SerializedFile sf,
        HashSet<(SerializedFile File, long PathId)> globalScripts)
    {
        var result = new HashSet<(int, long)>();
        if (globalScripts.Count == 0)
        {
            return result;
        }

        foreach (var (scriptSf, pid) in globalScripts)
        {
            if (ReferenceEquals(scriptSf, sf))
            {
                result.Add((0, pid));
                continue;
            }

            if (sf.m_Externals != null)
            {
                for (int ei = 0; ei < sf.m_Externals.Count; ei++)
                {
                    if (string.Equals(sf.m_Externals[ei].fileName, scriptSf.fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add((ei + 1, pid));
                    }
                }
            }
        }

        return result;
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
        return TryGetMonoScriptIdentityFast(mb, ctx).ClassName;
    }

    private static MonoScriptIdentity TryGetMonoScriptIdentityFast(MonoBehaviour mb, BuildContext ctx)
    {
        if (mb.m_Script != null && !mb.m_Script.IsNull)
        {
            (SerializedFile? Source, int FileId, long PathId) scriptKey = (mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID);
            if (ctx.MonoScriptIdentityCache.TryGetValue(scriptKey, out var cachedIdentity))
            {
                return cachedIdentity;
            }

            MonoScriptIdentity resolvedIdentity;
            if (ResolveObjectByPPtr(mb.assetsFile, mb.m_Script.m_FileID, mb.m_Script.m_PathID, ctx, cacheInBuildScope: true) is MonoScript resolvedScript &&
                !string.IsNullOrWhiteSpace(resolvedScript.m_ClassName))
            {
                resolvedIdentity = new MonoScriptIdentity(
                    resolvedScript.m_ClassName,
                    resolvedScript.m_Namespace ?? string.Empty,
                    resolvedScript.m_AssemblyName ?? string.Empty,
                    resolvedScript);
            }
            else
            {
                resolvedIdentity = new MonoScriptIdentity(
                    mb.m_Name ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    null);
            }

            ctx.MonoScriptIdentityCache[scriptKey] = resolvedIdentity;
            return resolvedIdentity;
        }

        return new MonoScriptIdentity(mb.m_Name ?? string.Empty, string.Empty, string.Empty, null);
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
                // Fall back to subsequent deserializers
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
                // Fall back to subsequent deserializers
            }
        }

        var embeddedFallback = TryReadTypeTreeWithSharedReader(mb, mb.serializedType?.m_Type, ctx);
        if (embeddedFallback != null)
        {
            return embeddedFallback;
        }

        var identity = TryGetMonoScriptIdentityFast(mb, ctx);

        // Auto-discover Mono Managed/ assemblies when TypeTrees are stripped and the host did not wire an AssemblyLoader.
        var autoLoader = ctx.GetOrLoadAutoAssemblyLoader(mb.assetsFile);
        if (autoLoader is { Loaded: true })
        {
            try
            {
                var tt = identity.Script != null
                    ? mb.ConvertToTypeTree(identity.Script, autoLoader)
                    : mb.ConvertToTypeTree(autoLoader);
                if (tt?.m_Nodes is { Count: > 0 })
                {
                    var autoRead = TryReadTypeTreeWithSharedReader(mb, tt, ctx);
                    if (autoRead != null)
                    {
                        return autoRead;
                    }
                }
            }
            catch
            {
                // Fall through to stripped-TypeTree binary fallback
            }
        }

        // IL2CPP / stripped-TypeTree safe binary fallback for core UnityEngine.UI and TMPro MonoBehaviours.
        return TryReadKnownUiMonoBehaviourBinaryFallback(mb, identity, ctx);
    }

    // -------------------------------------------------------------------------
    // Stripped-TypeTree Binary Fallback Readers for UnityEngine.UI & TMPro
    // -------------------------------------------------------------------------

    private static bool IsAllowedUnityUiNamespace(string ns, string asm)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return string.IsNullOrWhiteSpace(asm)
                || asm.Contains("UnityEngine.UI", StringComparison.OrdinalIgnoreCase)
                || asm.Equals("UnityEngine.dll", StringComparison.OrdinalIgnoreCase);
        }

        return ns.Equals("UnityEngine.UI", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("UnityEngine.UI.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedTmpNamespace(string ns, string asm)
    {
        if (string.IsNullOrWhiteSpace(ns))
        {
            return string.IsNullOrWhiteSpace(asm)
                || asm.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase)
                || asm.Contains("TMPro", StringComparison.OrdinalIgnoreCase);
        }

        return ns.Equals("TMPro", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("TMPro.", StringComparison.OrdinalIgnoreCase);
    }

    private static OrderedDictionary? TryReadKnownUiMonoBehaviourBinaryFallback(
        MonoBehaviour mb,
        MonoScriptIdentity identity,
        BuildContext ctx)
    {
        string shortName = ShortClassName(identity.ClassName);
        if (string.IsNullOrEmpty(shortName))
        {
            return null;
        }

        bool isUiClass = shortName.Equals("Image", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("RawImage", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Text", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Mask", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("RectMask2D", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("LayoutElement", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("GridLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Shadow", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("Outline", StringComparison.OrdinalIgnoreCase);

        bool isTmpClass = shortName.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_FontAsset", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_Settings", StringComparison.OrdinalIgnoreCase);

        if (isUiClass && !IsAllowedUnityUiNamespace(identity.Namespace, identity.AssemblyName))
        {
            return null;
        }
        if (isTmpClass && !IsAllowedTmpNamespace(identity.Namespace, identity.AssemblyName))
        {
            return null;
        }
        if (!isUiClass && !isTmpClass)
        {
            return null;
        }

        var fileReader = ctx.GetSharedReader(mb.assetsFile);
        ObjectReader? objReader = null;
        if (fileReader != null)
        {
            objReader = CreateFreshObjectReader(fileReader, mb);
        }
        else if (mb.reader != null && mb.byteSize > 0)
        {
            objReader = mb.reader;
        }

        if (objReader == null)
        {
            return null;
        }

        return TryReadKnownUiMonoBehaviourBinaryFallback(objReader, shortName, identity.Namespace, identity.AssemblyName);
    }

    internal static OrderedDictionary? TryReadKnownUiMonoBehaviourBinaryFallback(
        ObjectReader reader,
        string className,
        string? scriptNamespace = null,
        string? assemblyName = null)
    {
        if (reader == null || string.IsNullOrWhiteSpace(className))
        {
            return null;
        }

        string shortName = ShortClassName(className);
        string ns = scriptNamespace ?? string.Empty;
        string asm = assemblyName ?? string.Empty;

        try
        {
            reader.Reset();
            if (!TrySkipMonoBehaviourHeader(reader, out byte enabled, out string name))
            {
                return null;
            }

            int major = reader.version is { Length: > 0 } ? reader.version[0] : 0;
            int minor = reader.version is { Length: > 1 } ? reader.version[1] : 0;

            if (shortName.Equals("Image", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseImageBinary(reader, enabled, name, major, minor);
            }
            if (shortName.Equals("RawImage", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseRawImageBinary(reader, enabled, name, major, minor);
            }
            if (shortName.Equals("Text", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseLegacyTextBinary(reader, enabled, name, major, minor);
            }
            if (shortName.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseCanvasScalerBinary(reader, enabled, name);
            }
            if (shortName.Equals("Mask", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseMaskBinary(reader, enabled, name);
            }
            if (shortName.Equals("RectMask2D", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseRectMask2DBinary(reader, enabled, name);
            }
            if (shortName.Equals("LayoutElement", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseLayoutElementBinary(reader, enabled, name);
            }
            if (shortName.Equals("HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase)
                || shortName.Equals("VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseHorizontalOrVerticalLayoutGroupBinary(reader, enabled, name);
            }
            if (shortName.Equals("GridLayoutGroup", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseGridLayoutGroupBinary(reader, enabled, name);
            }
            if (shortName.Equals("Shadow", StringComparison.OrdinalIgnoreCase)
                || shortName.Equals("Outline", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedUnityUiNamespace(ns, asm)) return null;
                return TryParseShadowOrOutlineBinary(reader, enabled, name);
            }
            if (shortName.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
                || shortName.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedTmpNamespace(ns, asm)) return null;
                bool hasGraphicBase = shortName.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase);
                return TryParseTmpTextBinary(reader, enabled, name, major, minor, hasGraphicBase);
            }
            if (shortName.Equals("TMP_FontAsset", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedTmpNamespace(ns, asm)) return null;
                return TryParseTmpFontAssetBinary(reader, enabled, name, major, minor);
            }
            if (shortName.Equals("TMP_Settings", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAllowedTmpNamespace(ns, asm)) return null;
                return TryParseTmpSettingsBinary(reader, enabled, name);
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static int GetPPtrByteSize(ObjectReader reader) =>
        reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

    private static bool TrySkipMonoBehaviourHeader(ObjectReader reader, out byte enabled, out string name)
    {
        enabled = 1;
        name = string.Empty;

        int pptrSize = GetPPtrByteSize(reader);
        SkipObjectAndEditorExtensionHeader(reader);
        if (reader.RemainingBytes < pptrSize + 4 + pptrSize + 4)
        {
            return false;
        }

        _ = new PPtr<GameObject>(reader);
        enabled = reader.ReadByte();
        reader.AlignStream();
        _ = new PPtr<MonoScript>(reader);
        return TryReadAlignedString(reader, 16384, out name);
    }

    private static bool TryReadAlignedString(ObjectReader reader, int maxBytes, out string value)
    {
        value = string.Empty;
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int len = reader.ReadInt32();
        if (len < 0 || len > reader.RemainingBytes)
        {
            return false;
        }

        if (len == 0)
        {
            return true;
        }

        var bytes = reader.ReadBytes(len);
        reader.AlignStream();
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    private static bool TryReadAlignedBool(ObjectReader reader, out bool value)
    {
        value = false;
        if (reader.RemainingBytes < 1)
        {
            return false;
        }

        byte raw = reader.ReadByte();
        if (reader.RemainingBytes >= 3)
        {
            reader.AlignStream();
        }
        else if (reader.RemainingBytes > 0)
        {
            long alignRem = (reader.Position - reader.byteStart) & 3L;
            if (alignRem != 0 && (4 - alignRem) <= reader.RemainingBytes)
            {
                reader.AlignStream();
            }
        }
        value = raw != 0;
        return true;
    }

    private static bool TryReadPPtrDict(ObjectReader reader, out OrderedDictionary pptrDict)
    {
        pptrDict = new OrderedDictionary();
        int size = GetPPtrByteSize(reader);
        if (reader.RemainingBytes < size)
        {
            return false;
        }

        int fid = reader.ReadInt32();
        long pid = size == 8 ? reader.ReadInt32() : reader.ReadInt64();
        pptrDict["m_FileID"] = fid;
        pptrDict["m_PathID"] = pid;
        return true;
    }

    private static bool TryReadPPtrArray(ObjectReader reader, int maxCount, out List<object> items)
    {
        items = new List<object>();
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int count = reader.ReadInt32();
        int elemSize = GetPPtrByteSize(reader);
        if (count < 0 || (long)count * elemSize > reader.RemainingBytes)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (!TryReadPPtrDict(reader, out var d))
            {
                return false;
            }
            items.Add(d);
        }
        return true;
    }

    private static bool TryReadColorRgba(ObjectReader reader, out OrderedDictionary colorDict)
    {
        colorDict = new OrderedDictionary();
        if (reader.RemainingBytes < 16)
        {
            return false;
        }

        colorDict["r"] = reader.ReadSingle();
        colorDict["g"] = reader.ReadSingle();
        colorDict["b"] = reader.ReadSingle();
        colorDict["a"] = reader.ReadSingle();
        return true;
    }

    private static bool TryReadVector2Dict(ObjectReader reader, out OrderedDictionary vec)
    {
        vec = new OrderedDictionary();
        if (reader.RemainingBytes < 8)
        {
            return false;
        }

        vec["x"] = reader.ReadSingle();
        vec["y"] = reader.ReadSingle();
        return true;
    }

    private static bool TryReadVector4Dict(ObjectReader reader, out OrderedDictionary vec)
    {
        vec = new OrderedDictionary();
        if (reader.RemainingBytes < 16)
        {
            return false;
        }

        vec["x"] = reader.ReadSingle();
        vec["y"] = reader.ReadSingle();
        vec["z"] = reader.ReadSingle();
        vec["w"] = reader.ReadSingle();
        return true;
    }

    private static bool TryReadRectOffsetDict(ObjectReader reader, out OrderedDictionary rectOffset)
    {
        rectOffset = new OrderedDictionary();
        if (reader.RemainingBytes < 16)
        {
            return false;
        }

        rectOffset["m_Left"] = reader.ReadInt32();
        rectOffset["m_Right"] = reader.ReadInt32();
        rectOffset["m_Top"] = reader.ReadInt32();
        rectOffset["m_Bottom"] = reader.ReadInt32();
        return true;
    }

    private static bool TrySkipUnityEvent(ObjectReader reader, int major, int minor)
    {
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int callCount = reader.ReadInt32();
        if (callCount < 0 || (long)callCount * 24L > reader.RemainingBytes)
        {
            return false;
        }

        int pptrSize = GetPPtrByteSize(reader);
        bool hasTargetAssemblyTypeName = major >= 2020;

        for (int i = 0; i < callCount; i++)
        {
            if (reader.RemainingBytes < pptrSize) return false;
            _ = new PPtr<AssetStudio.Object>(reader); // m_Target

            if (hasTargetAssemblyTypeName)
            {
                if (!TryReadAlignedString(reader, 4096, out _)) return false;
            }

            if (!TryReadAlignedString(reader, 4096, out _)) return false; // m_MethodName
            if (reader.RemainingBytes < 4) return false;
            _ = reader.ReadInt32(); // m_Mode

            // ArgumentCache
            if (reader.RemainingBytes < pptrSize) return false;
            _ = new PPtr<AssetStudio.Object>(reader); // m_ObjectArgument
            if (!TryReadAlignedString(reader, 4096, out _)) return false; // m_ObjectArgumentAssemblyTypeName
            if (reader.RemainingBytes < 8) return false;
            _ = reader.ReadInt32(); // m_IntArgument
            _ = reader.ReadSingle(); // m_FloatArgument
            if (!TryReadAlignedString(reader, 65536, out _)) return false; // m_StringArgument
            if (!TryReadAlignedBool(reader, out _)) return false; // m_BoolArgument

            if (reader.RemainingBytes < 4) return false;
            _ = reader.ReadInt32(); // m_CallState
        }

        // Unity < 2019.1 includes string m_TypeName after m_PersistentCalls.
        if (major > 0 && major < 2019)
        {
            if (!TryReadAlignedString(reader, 4096, out _))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadGraphicBase(
        ObjectReader reader,
        byte enabled,
        string name,
        int major,
        int minor,
        out OrderedDictionary fields)
    {
        fields = new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name
        };

        if (!TryReadPPtrDict(reader, out var mat)) return false;
        if (!TryReadColorRgba(reader, out var color)) return false;
        if (!TryReadAlignedBool(reader, out bool raycastTarget)) return false;

        fields["m_Material"] = mat;
        fields["m_Color"] = color;
        fields["m_RaycastTarget"] = raycastTarget;

        // Unity 2020.1+ added Vector4 m_RaycastPadding + bool m_Maskable to Graphic/MaskableGraphic.
        bool hasRaycastPaddingAndMaskable = major >= 2020;
        if (hasRaycastPaddingAndMaskable)
        {
            if (!TryReadVector4Dict(reader, out var raycastPadding)) return false;
            if (!TryReadAlignedBool(reader, out bool maskable)) return false;
            fields["m_RaycastPadding"] = raycastPadding;
            fields["m_Maskable"] = maskable;
        }

        if (!TrySkipUnityEvent(reader, major, minor))
        {
            return false;
        }

        return true;
    }

    private static OrderedDictionary? TryParseImageBinary(ObjectReader reader, byte enabled, string name, int major, int minor)
    {
        if (!TryReadGraphicBase(reader, enabled, name, major, minor, out var fields))
        {
            return null;
        }

        if (!TryReadPPtrDict(reader, out var sprite)) return null;
        if (reader.RemainingBytes < 4) return null;
        int imageType = reader.ReadInt32();
        if (!TryReadAlignedBool(reader, out bool preserveAspect)) return null;
        if (!TryReadAlignedBool(reader, out bool fillCenter)) return null;
        if (reader.RemainingBytes < 8) return null;
        int fillMethod = reader.ReadInt32();
        float fillAmount = reader.ReadSingle();
        if (!TryReadAlignedBool(reader, out bool fillClockwise)) return null;
        if (reader.RemainingBytes < 4) return null;
        int fillOrigin = reader.ReadInt32();

        bool useSpriteMesh = false;
        float ppuMult = 1f;
        if (reader.RemainingBytes >= 8)
        {
            _ = TryReadAlignedBool(reader, out useSpriteMesh);
            if (reader.RemainingBytes >= 4)
            {
                ppuMult = reader.ReadSingle();
            }
        }

        fields["m_Sprite"] = sprite;
        fields["m_Type"] = imageType;
        fields["m_PreserveAspect"] = preserveAspect;
        fields["m_FillCenter"] = fillCenter;
        fields["m_FillMethod"] = fillMethod;
        fields["m_FillAmount"] = fillAmount;
        fields["m_FillClockwise"] = fillClockwise;
        fields["m_FillOrigin"] = fillOrigin;
        fields["m_UseSpriteMesh"] = useSpriteMesh;
        fields["m_PixelsPerUnitMultiplier"] = float.IsFinite(ppuMult) && ppuMult > 0f ? ppuMult : 1f;
        return fields;
    }

    private static OrderedDictionary? TryParseRawImageBinary(ObjectReader reader, byte enabled, string name, int major, int minor)
    {
        if (!TryReadGraphicBase(reader, enabled, name, major, minor, out var fields))
        {
            return null;
        }

        if (!TryReadPPtrDict(reader, out var tex)) return null;
        if (reader.RemainingBytes < 16) return null;

        var uvRect = new OrderedDictionary
        {
            ["x"] = reader.ReadSingle(),
            ["y"] = reader.ReadSingle(),
            ["width"] = reader.ReadSingle(),
            ["height"] = reader.ReadSingle()
        };

        fields["m_Texture"] = tex;
        fields["m_UVRect"] = uvRect;
        return fields;
    }

    private static OrderedDictionary? TryParseLegacyTextBinary(ObjectReader reader, byte enabled, string name, int major, int minor)
    {
        if (!TryReadGraphicBase(reader, enabled, name, major, minor, out var fields))
        {
            return null;
        }

        if (!TryReadPPtrDict(reader, out var font)) return null;
        if (reader.RemainingBytes < 8) return null;
        int fontSize = reader.ReadInt32();
        int fontStyle = reader.ReadInt32();
        if (!TryReadAlignedBool(reader, out bool bestFit)) return null;
        if (reader.RemainingBytes < 12) return null;
        int minSize = reader.ReadInt32();
        int maxSize = reader.ReadInt32();
        int alignment = reader.ReadInt32();
        if (!TryReadAlignedBool(reader, out bool alignByGeometry)) return null;
        if (!TryReadAlignedBool(reader, out bool richText)) return null;
        if (reader.RemainingBytes < 12) return null;
        int horizOverflow = reader.ReadInt32();
        int vertOverflow = reader.ReadInt32();
        float lineSpacing = reader.ReadSingle();
        if (!TryReadAlignedString(reader, 1_048_576, out string text)) return null;

        fields["m_FontData"] = new OrderedDictionary
        {
            ["m_Font"] = font,
            ["m_FontSize"] = fontSize,
            ["m_FontStyle"] = fontStyle,
            ["m_BestFit"] = bestFit,
            ["m_MinSize"] = minSize,
            ["m_MaxSize"] = maxSize,
            ["m_Alignment"] = alignment,
            ["m_AlignByGeometry"] = alignByGeometry,
            ["m_RichText"] = richText,
            ["m_HorizontalOverflow"] = horizOverflow,
            ["m_VerticalOverflow"] = vertOverflow,
            ["m_LineSpacing"] = lineSpacing
        };
        fields["m_Text"] = text;
        return fields;
    }

    private static OrderedDictionary? TryParseCanvasScalerBinary(ObjectReader reader, byte enabled, string name)
    {
        if (reader.RemainingBytes < 44)
        {
            return null;
        }

        int uiScaleMode = reader.ReadInt32();
        float refPpu = reader.ReadSingle();
        float scaleFactor = reader.ReadSingle();
        if (!TryReadVector2Dict(reader, out var refRes)) return null;
        int screenMatchMode = reader.ReadInt32();
        float match = reader.ReadSingle();
        int physicalUnit = reader.ReadInt32();
        float fallbackDpi = reader.ReadSingle();
        float defaultSpriteDpi = reader.ReadSingle();
        float dynamicPpu = reader.ReadSingle();
        bool presetIsWorld = false;
        if (reader.RemainingBytes >= 1)
        {
            _ = TryReadAlignedBool(reader, out presetIsWorld);
        }

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_UiScaleMode"] = uiScaleMode,
            ["m_ReferencePixelsPerUnit"] = refPpu,
            ["m_ScaleFactor"] = scaleFactor,
            ["m_ReferenceResolution"] = refRes,
            ["m_ScreenMatchMode"] = screenMatchMode,
            ["m_MatchWidthOrHeight"] = match,
            ["m_PhysicalUnit"] = physicalUnit,
            ["m_FallbackScreenDPI"] = fallbackDpi,
            ["m_DefaultSpriteDPI"] = defaultSpriteDpi,
            ["m_DynamicPixelsPerUnit"] = dynamicPpu,
            ["m_PresetInfoIsWorld"] = presetIsWorld
        };
    }

    private static OrderedDictionary? TryParseMaskBinary(ObjectReader reader, byte enabled, string name)
    {
        bool showMaskGraphic = true;
        if (reader.RemainingBytes >= 1 && !TryReadAlignedBool(reader, out showMaskGraphic))
        {
            return null;
        }

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_ShowMaskGraphic"] = showMaskGraphic
        };
    }

    private static OrderedDictionary? TryParseRectMask2DBinary(ObjectReader reader, byte enabled, string name)
    {
        var fields = new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name
        };

        if (reader.RemainingBytes >= 16 && TryReadVector4Dict(reader, out var padding))
        {
            fields["m_Padding"] = padding;
        }
        if (reader.RemainingBytes >= 8)
        {
            int sx = reader.ReadInt32();
            int sy = reader.ReadInt32();
            fields["m_Softness"] = new OrderedDictionary { ["x"] = (float)sx, ["y"] = (float)sy };
        }

        return fields;
    }

    private static OrderedDictionary? TryParseLayoutElementBinary(ObjectReader reader, byte enabled, string name)
    {
        if (!TryReadAlignedBool(reader, out bool ignoreLayout)) return null;
        if (reader.RemainingBytes < 24) return null;

        float minW = reader.ReadSingle();
        float minH = reader.ReadSingle();
        float prefW = reader.ReadSingle();
        float prefH = reader.ReadSingle();
        float flexW = reader.ReadSingle();
        float flexH = reader.ReadSingle();
        int priority = reader.RemainingBytes >= 4 ? reader.ReadInt32() : 1;

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_IgnoreLayout"] = ignoreLayout,
            ["m_MinWidth"] = minW,
            ["m_MinHeight"] = minH,
            ["m_PreferredWidth"] = prefW,
            ["m_PreferredHeight"] = prefH,
            ["m_FlexibleWidth"] = flexW,
            ["m_FlexibleHeight"] = flexH,
            ["m_LayoutPriority"] = priority
        };
    }

    private static OrderedDictionary? TryParseHorizontalOrVerticalLayoutGroupBinary(ObjectReader reader, byte enabled, string name)
    {
        if (!TryReadRectOffsetDict(reader, out var padding)) return null;
        if (reader.RemainingBytes < 8) return null;
        int childAlign = reader.ReadInt32();
        float spacing = reader.ReadSingle();
        if (!TryReadAlignedBool(reader, out bool expandW)) return null;
        if (!TryReadAlignedBool(reader, out bool expandH)) return null;
        if (!TryReadAlignedBool(reader, out bool controlW)) return null;
        if (!TryReadAlignedBool(reader, out bool controlH)) return null;

        bool scaleW = false;
        bool scaleH = false;
        bool reverse = false;
        if (reader.RemainingBytes >= 8)
        {
            _ = TryReadAlignedBool(reader, out scaleW);
            _ = TryReadAlignedBool(reader, out scaleH);
        }
        if (reader.RemainingBytes >= 1)
        {
            _ = TryReadAlignedBool(reader, out reverse);
        }

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_Padding"] = padding,
            ["m_ChildAlignment"] = childAlign,
            ["m_Spacing"] = spacing,
            ["m_ChildForceExpandWidth"] = expandW,
            ["m_ChildForceExpandHeight"] = expandH,
            ["m_ChildControlWidth"] = controlW,
            ["m_ChildControlHeight"] = controlH,
            ["m_ChildScaleWidth"] = scaleW,
            ["m_ChildScaleHeight"] = scaleH,
            ["m_ReverseArrangement"] = reverse
        };
    }

    private static OrderedDictionary? TryParseGridLayoutGroupBinary(ObjectReader reader, byte enabled, string name)
    {
        if (!TryReadRectOffsetDict(reader, out var padding)) return null;
        if (reader.RemainingBytes < 36) return null;
        int childAlign = reader.ReadInt32();
        int startCorner = reader.ReadInt32();
        int startAxis = reader.ReadInt32();
        if (!TryReadVector2Dict(reader, out var cellSize)) return null;
        if (!TryReadVector2Dict(reader, out var spacing)) return null;
        int constraint = reader.ReadInt32();
        int constraintCount = reader.ReadInt32();

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_Padding"] = padding,
            ["m_ChildAlignment"] = childAlign,
            ["m_StartCorner"] = startCorner,
            ["m_StartAxis"] = startAxis,
            ["m_CellSize"] = cellSize,
            ["m_Spacing"] = spacing,
            ["m_Constraint"] = constraint,
            ["m_ConstraintCount"] = constraintCount
        };
    }

    private static OrderedDictionary? TryParseShadowOrOutlineBinary(ObjectReader reader, byte enabled, string name)
    {
        if (!TryReadColorRgba(reader, out var effectColor)) return null;
        if (!TryReadVector2Dict(reader, out var effectDistance)) return null;
        bool useGraphicAlpha = true;
        if (reader.RemainingBytes >= 1)
        {
            _ = TryReadAlignedBool(reader, out useGraphicAlpha);
        }

        return new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name,
            ["m_EffectColor"] = effectColor,
            ["m_EffectDistance"] = effectDistance,
            ["m_UseGraphicAlpha"] = useGraphicAlpha
        };
    }

    private static OrderedDictionary? TryParseTmpTextBinary(
        ObjectReader reader,
        byte enabled,
        string name,
        int major,
        int minor,
        bool hasGraphicBase)
    {
        OrderedDictionary fields;
        if (hasGraphicBase)
        {
            if (!TryReadGraphicBase(reader, enabled, name, major, minor, out fields))
            {
                return null;
            }
        }
        else
        {
            fields = new OrderedDictionary
            {
                ["m_Enabled"] = enabled,
                ["m_Name"] = name
            };
        }

        if (!TryReadAlignedString(reader, 1_048_576, out string text)) return null;
        if (!TryReadAlignedBool(reader, out bool isRtl)) return null;
        if (!TryReadPPtrDict(reader, out var fontAsset)) return null;
        if (!TryReadPPtrDict(reader, out var sharedMat)) return null;
        if (!TryReadPPtrArray(reader, 4096, out var fontSharedMats)) return null;
        if (!TryReadPPtrDict(reader, out var fontMat)) return null;
        if (!TryReadPPtrArray(reader, 4096, out var fontMats)) return null;

        if (reader.RemainingBytes < 4) return null;
        uint fontColor32 = reader.ReadUInt32();
        if (!TryReadColorRgba(reader, out var fontColor)) return null;
        if (!TryReadAlignedBool(reader, out bool enableGrad)) return null;
        if (reader.RemainingBytes < 4) return null;
        int colorMode = reader.ReadInt32();
        if (!TryReadColorRgba(reader, out var tl)) return null;
        if (!TryReadColorRgba(reader, out var tr)) return null;
        if (!TryReadColorRgba(reader, out var bl)) return null;
        if (!TryReadColorRgba(reader, out var br)) return null;
        if (!TryReadPPtrDict(reader, out _)) return null; // m_fontColorGradientPreset
        if (!TryReadPPtrDict(reader, out var spriteAsset)) return null;
        if (!TryReadAlignedBool(reader, out _)) return null; // m_tintAllSprites

        fields["m_text"] = text;
        fields["m_spriteAsset"] = spriteAsset;
        fields["m_isRightToLeft"] = isRtl;
        fields["m_fontAsset"] = fontAsset;
        fields["m_sharedMaterial"] = sharedMat;
        fields["m_fontSharedMaterials"] = fontSharedMats;
        fields["m_fontMaterial"] = fontMat;
        fields["m_fontMaterials"] = fontMats;
        fields["m_fontColor32"] = new OrderedDictionary { ["rgba"] = fontColor32 };
        fields["m_fontColor"] = fontColor;
        fields["m_enableVertexGradient"] = enableGrad;
        fields["m_colorMode"] = colorMode;
        fields["m_fontColorGradient"] = new OrderedDictionary
        {
            ["topLeft"] = tl,
            ["topRight"] = tr,
            ["bottomLeft"] = bl,
            ["bottomRight"] = br
        };

        // Bridge between m_tintAllSprites and m_fontSize differs between TMP 2.0 (Unity 2019) and TMP 3.x/4.x (Unity 2020+).
        // Probe TMP 3.x/4.x layout first when major >= 2020 (or by validating fontSize/fontWeight signature), then TMP 2.0.
        int pptrSize = GetPPtrByteSize(reader);
        long bridgePos = reader.Position;
        bool isModernTmp = false;

        bool MatchesFontSizeHeader(long offsetFromBridge)
        {
            long target = bridgePos + offsetFromBridge;
            if (target + 12 > reader.byteStart + reader.byteSize)
            {
                return false;
            }
            reader.Position = target;
            float fs = reader.ReadSingle();
            float fsBase = reader.ReadSingle();
            int weight = reader.ReadInt32();
            return float.IsFinite(fs) && fs >= 0.5f && fs <= 4096f
                && float.IsFinite(fsBase) && fsBase >= 0.5f && fsBase <= 4096f
                && (weight == 0 || (weight >= 100 && weight <= 900 && (weight % 100) == 0));
        }

        int modernSkip = pptrSize + 4 + 4 + 4; // m_StyleSheet + m_TextStyleHashCode + m_overrideHtmlColors + m_faceColor
        int legacySkip = 4 + 4 + 4;            // m_overrideHtmlColors + m_faceColor + m_outlineColor

        if (major >= 2020 && MatchesFontSizeHeader(modernSkip))
        {
            isModernTmp = true;
            reader.Position = bridgePos + modernSkip;
        }
        else if (MatchesFontSizeHeader(legacySkip))
        {
            isModernTmp = false;
            reader.Position = bridgePos + legacySkip;
        }
        else if (MatchesFontSizeHeader(modernSkip))
        {
            isModernTmp = true;
            reader.Position = bridgePos + modernSkip;
        }
        else
        {
            // Return basic text + fontAsset + color even if an exotic TMP fork altered trailing fields
            return fields;
        }

        if (reader.RemainingBytes < 28)
        {
            return fields;
        }

        float fontSize = reader.ReadSingle();
        _ = reader.ReadSingle(); // m_fontSizeBase
        _ = reader.ReadInt32();  // m_fontWeight
        if (!TryReadAlignedBool(reader, out bool autoSize)) return fields;
        if (reader.RemainingBytes < 12) return fields;
        float fontSizeMin = reader.ReadSingle();
        float fontSizeMax = reader.ReadSingle();
        int fontStyle = reader.ReadInt32();

        fields["m_fontSize"] = fontSize;
        fields["m_enableAutoSizing"] = autoSize;
        fields["m_fontSizeMin"] = fontSizeMin;
        fields["m_fontSizeMax"] = fontSizeMax;
        fields["m_fontStyle"] = fontStyle;

        if (isModernTmp)
        {
            if (reader.RemainingBytes >= 12)
            {
                int hAlign = reader.ReadInt32();
                int vAlign = reader.ReadInt32();
                int textAlign = reader.ReadInt32();
                fields["m_HorizontalAlignment"] = hAlign;
                fields["m_VerticalAlignment"] = vAlign;
                fields["m_textAlignment"] = textAlign;
            }
            if (reader.RemainingBytes >= 28)
            {
                float charSpacing = reader.ReadSingle();
                _ = reader.ReadSingle(); // m_characterHorizontalScale
                _ = reader.ReadSingle(); // m_wordSpacing
                float lineSpacing = reader.ReadSingle();
                _ = reader.ReadSingle(); // m_lineSpacingMax
                _ = reader.ReadSingle(); // m_paragraphSpacing
                _ = reader.ReadSingle(); // m_charWidthMaxAdj
                fields["m_characterSpacing"] = charSpacing;
                fields["m_lineSpacing"] = lineSpacing;
            }
        }
        else
        {
            if (reader.RemainingBytes >= 4)
            {
                fields["m_textAlignment"] = reader.ReadInt32();
            }
            if (reader.RemainingBytes >= 24)
            {
                float charSpacing = reader.ReadSingle();
                _ = reader.ReadSingle(); // m_wordSpacing
                float lineSpacing = reader.ReadSingle();
                _ = reader.ReadSingle(); // m_lineSpacingMax
                _ = reader.ReadSingle(); // m_paragraphSpacing
                _ = reader.ReadSingle(); // m_charWidthMaxAdj
                fields["m_characterSpacing"] = charSpacing;
                fields["m_lineSpacing"] = lineSpacing;
            }
        }

        if (reader.RemainingBytes >= 12)
        {
            int wrapRaw = reader.ReadInt32(); // bool m_enableWordWrapping (0/1) or int m_TextWrappingMode (0=NoWrap,1=Normal,2=PreserveWhitespace)
            _ = reader.ReadSingle();          // m_wordWrappingRatios
            int overflowMode = reader.ReadInt32();
            fields["m_enableWordWrapping"] = wrapRaw != 0;
            fields["m_overflowMode"] = overflowMode;
        }

        // Attempt to read m_margin from the known tail structure of TextMeshProUGUI:
        // ... Vector4 m_margin (16B) + bool m_isUsingLegacyAnimationComponent (4B) + bool m_isVolumetricText (4B)
        //     + bool m_hasFontAssetChanged (4B) + PPtr m_baseMaterial (12B) + Vector4 m_maskOffset (16B) = 56B tail (TMP 3.x/4.x)
        if (hasGraphicBase && isModernTmp)
        {
            long tailStart = reader.byteStart + reader.byteSize - (16 + 4 + 4 + 4 + pptrSize + 16);
            if (tailStart >= reader.Position)
            {
                reader.Position = tailStart;
                if (TryReadVector4Dict(reader, out var margin))
                {
                    float mx = Convert.ToSingle(margin["x"]);
                    float my = Convert.ToSingle(margin["y"]);
                    float mz = Convert.ToSingle(margin["z"]);
                    float mw = Convert.ToSingle(margin["w"]);
                    if (float.IsFinite(mx) && float.IsFinite(my) && float.IsFinite(mz) && float.IsFinite(mw)
                        && MathF.Abs(mx) < 10000f && MathF.Abs(my) < 10000f && MathF.Abs(mz) < 10000f && MathF.Abs(mw) < 10000f)
                    {
                        fields["m_margin"] = margin;
                    }
                }
            }
        }

        return fields;
    }

    private static bool PeekIsAsciiVersionString(ObjectReader reader)
    {
        long saved = reader.Position;
        try
        {
            if (reader.RemainingBytes < 8) return false;
            int len = reader.ReadInt32();
            if (len < 1 || len > 16 || len > reader.RemainingBytes) return false;
            var bytes = reader.ReadBytes(len);
            bool hasDigit = false;
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b >= (byte)'0' && b <= (byte)'9')
                {
                    hasDigit = true;
                    continue;
                }
                if (b == (byte)'.' || b == (byte)'-' || (b >= (byte)'a' && b <= (byte)'z') || (b >= (byte)'A' && b <= (byte)'Z'))
                {
                    continue;
                }
                return false;
            }
            return hasDigit;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private static bool PeekIsPlausibleAlignedString(ObjectReader reader, int maxLen)
    {
        long saved = reader.Position;
        try
        {
            if (reader.RemainingBytes < 4) return false;
            int len = reader.ReadInt32();
            if (len < 0 || len > reader.RemainingBytes) return false;
            if (len == 0) return true;
            var bytes = reader.ReadBytes(Math.Min(len, 64));
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == 0) return false;
            }
            return true;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private static OrderedDictionary? TryParseTmpFontAssetBinary(
        ObjectReader reader,
        byte enabled,
        string name,
        int major,
        int minor)
    {
        var fields = new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name
        };

        // Detect Era B (TMP 4.x / Unity 2023.2–6000.x: m_Version string immediately follows m_Name)
        // vs Era A (TMP 2.x/3.x / Unity 2019–2022: hashCode + material + materialHashCode + m_Version).
        bool isEraB = PeekIsAsciiVersionString(reader);

        if (isEraB)
        {
            if (!TryReadAlignedString(reader, 64, out _)) return null; // m_Version
            if (!TryReadTmpFaceInfo(reader, major, out var faceInfo)) return null;
            fields["m_FaceInfo"] = faceInfo;

            if (!TryReadPPtrDict(reader, out var matPtr)) return null;
            fields["material"] = matPtr;
            fields["m_Material"] = matPtr;

            if (!TryReadAlignedString(reader, 256, out _)) return null; // m_SourceFontFileGUID
            if (!TrySkipTmpCreationSettings(reader, major)) return null;
            if (!TryReadPPtrDict(reader, out var srcFont)) return null;
            fields["m_SourceFontFile"] = srcFont;

            // Unity 2023.2 / 6000.x includes string m_SourceFontFilePath before m_AtlasPopulationMode
            if (PeekIsPlausibleAlignedString(reader, 1024))
            {
                long savedBeforePath = reader.Position;
                if (!TryReadAlignedString(reader, 1024, out _))
                {
                    reader.Position = savedBeforePath;
                }
            }

            if (reader.RemainingBytes < 4) return fields;
            _ = reader.ReadInt32(); // m_AtlasPopulationMode
            if (reader.RemainingBytes >= 4)
            {
                // InternalDynamicOS (bool aligned4) present in TMP 4.x / 6000.x
                long savedDyn = reader.Position;
                int maybeDyn = reader.ReadInt32();
                if (maybeDyn != 0 && maybeDyn != 1)
                {
                    reader.Position = savedDyn;
                }
            }

            if (TryReadTmpGlyphAndAtlasSection(reader, fields))
            {
                // Era B places m_AtlasWidth/Height/Padding/RenderMode right after m_ClearDynamicDataOnBuild
                // (after m_AtlasTextureIndex + 2 or 3 bools)
                if (reader.RemainingBytes >= 4) _ = reader.ReadInt32(); // m_AtlasTextureIndex
                for (int b = 0; b < 4 && reader.RemainingBytes >= 20; b++)
                {
                    long savedPos = reader.Position;
                    int w = reader.ReadInt32();
                    int h = reader.ReadInt32();
                    int pad = reader.ReadInt32();
                    int rm = reader.ReadInt32();
                    if (w is >= 64 and <= 16384 && (w & (w - 1)) == 0
                        && h is >= 64 and <= 16384 && (h & (h - 1)) == 0
                        && pad is >= 0 and <= 128)
                    {
                        fields["m_AtlasWidth"] = w;
                        fields["m_AtlasHeight"] = h;
                        fields["m_AtlasPadding"] = pad;
                        fields["m_AtlasRenderMode"] = rm;
                        break;
                    }
                    reader.Position = savedPos + 4;
                }
            }

            return fields;
        }
        else
        {
            // Era A (TMP 2.x / 3.x — Unity 2019..2022)
            if (reader.RemainingBytes < 4) return null;
            _ = reader.ReadInt32(); // hashCode
            if (!TryReadPPtrDict(reader, out var matPtr)) return null;
            fields["material"] = matPtr;
            if (reader.RemainingBytes < 4) return null;
            _ = reader.ReadInt32(); // materialHashCode
            if (!TryReadAlignedString(reader, 64, out _)) return null; // m_Version
            if (!TryReadAlignedString(reader, 256, out _)) return null; // m_SourceFontFileGUID
            if (!TryReadPPtrDict(reader, out var srcFont)) return null;
            fields["m_SourceFontFile"] = srcFont;
            if (reader.RemainingBytes < 4) return null;
            _ = reader.ReadInt32(); // m_AtlasPopulationMode

            if (!TryReadTmpFaceInfo(reader, major, out var faceInfo)) return null;
            fields["m_FaceInfo"] = faceInfo;

            if (TryReadTmpGlyphAndAtlasSection(reader, fields))
            {
                // Skip m_AtlasTextureIndex + optional bools + m_UsedGlyphRects + m_FreeGlyphRects + m_fontInfo to reach atlas / m_AtlasWidth
                if (reader.RemainingBytes >= 4) _ = reader.ReadInt32(); // m_AtlasTextureIndex
                // Scan optional bools (0..2) until a valid GlyphRect array pair appears
                for (int skipBools = 0; skipBools <= 2 && reader.RemainingBytes >= 8; skipBools++)
                {
                    long saved = reader.Position;
                    if (TrySkipGlyphRectList(reader) && TrySkipGlyphRectList(reader))
                    {
                        if (TryReadLegacyFaceInfoAndTail(reader, fields))
                        {
                            break;
                        }
                    }
                    reader.Position = saved + 4;
                }
            }

            return fields;
        }
    }

    private static bool TryReadTmpFaceInfo(ObjectReader reader, int major, out OrderedDictionary faceInfo)
    {
        faceInfo = new OrderedDictionary();
        if (reader.RemainingBytes < 72)
        {
            return false;
        }

        // Detect optional int m_FaceIndex (present in Unity 2020.1+ TMP FaceInfo)
        long startPos = reader.Position;
        int firstInt = reader.ReadInt32();
        bool hasFaceIndex = false;
        if (firstInt >= 0 && firstInt <= 64 && PeekIsPlausibleAlignedString(reader, 256))
        {
            // Verify that interpreting firstInt as string length would NOT be a printable string,
            // OR that firstInt == 0 followed by a non-empty family name string.
            long afterFaceIdx = reader.Position;
            int nextLen = reader.ReadInt32();
            reader.Position = afterFaceIdx;
            if (nextLen > 0 && nextLen <= 256)
            {
                hasFaceIndex = true;
            }
            else if (firstInt == 0 && major >= 2020)
            {
                hasFaceIndex = true;
            }
        }
        if (!hasFaceIndex)
        {
            reader.Position = startPos;
        }

        if (!TryReadAlignedString(reader, 256, out string familyName)) return false;
        if (!TryReadAlignedString(reader, 256, out string styleName)) return false;
        if (reader.RemainingBytes < 68) return false;

        int rawPointSize = reader.ReadInt32();
        float pointSize = (major >= 6000 || (uint)rawPointSize >= 0x3F000000u)
            ? BitConverter.Int32BitsToSingle(rawPointSize)
            : (float)rawPointSize;
        if (!float.IsFinite(pointSize) || pointSize <= 0f || pointSize > 4096f)
        {
            pointSize = 36f;
        }

        float scale = reader.ReadSingle();

        // Detect optional int m_UnitsPerEM (present in TMP 3.0.6+ / Unity 2021.3+ / 6000.x):
        // After m_Scale (usually 1.0f), either m_LineHeight (float >= 1.0f) follows directly,
        // or int m_UnitsPerEM (0, 256..16384 — whose bit pattern as float is tiny/subnormal < 1e-30!) precedes m_LineHeight.
        long afterScale = reader.Position;
        int maybeUnits = reader.ReadInt32();
        float asFloat = BitConverter.Int32BitsToSingle(maybeUnits);
        bool hasUnitsPerEm = (maybeUnits == 0) || (maybeUnits > 0 && maybeUnits <= 32768 && (!float.IsFinite(asFloat) || MathF.Abs(asFloat) < 0.01f));
        if (!hasUnitsPerEm)
        {
            reader.Position = afterScale;
        }

        if (reader.RemainingBytes < 60) // 15 floats: LineHeight .. TabWidth
        {
            return false;
        }

        float lineHeight = reader.ReadSingle();
        float ascentLine = reader.ReadSingle();
        _ = reader.ReadSingle(); // m_CapLine
        _ = reader.ReadSingle(); // m_MeanLine
        _ = reader.ReadSingle(); // m_Baseline
        float descentLine = reader.ReadSingle();
        for (int i = 0; i < 9; i++)
        {
            _ = reader.ReadSingle(); // Superscript/Subscript/Underline/Strikethrough/TabWidth
        }

        faceInfo["m_FamilyName"] = familyName;
        faceInfo["m_StyleName"] = styleName;
        faceInfo["m_PointSize"] = pointSize;
        faceInfo["m_Scale"] = scale;
        faceInfo["m_LineHeight"] = lineHeight;
        faceInfo["m_AscentLine"] = ascentLine;
        faceInfo["m_DescentLine"] = descentLine;
        return true;
    }

    private static bool TrySkipTmpCreationSettings(ObjectReader reader, int major)
    {
        if (!TryReadAlignedString(reader, 512, out _)) return false; // sourceFontFileName
        if (!TryReadAlignedString(reader, 256, out _)) return false; // sourceFontFileGUID

        // TMP 4.x (2023.2 / 6000.x) has 9 ints (faceIndex, pointSizeSamplingMode, pointSize, padding, paddingMode,
        // packingMode, atlasWidth, atlasHeight, characterSetSelectionMode); earlier TMP had 7 ints.
        long intsStart = reader.Position;
        int intCount = 9;
        if (intsStart + 9 * 4 + 4 <= reader.byteStart + reader.byteSize)
        {
            reader.Position = intsStart + 9 * 4;
            if (!PeekIsPlausibleAlignedString(reader, 65536))
            {
                reader.Position = intsStart + 7 * 4;
                if (PeekIsPlausibleAlignedString(reader, 65536))
                {
                    intCount = 7;
                }
            }
        }
        else
        {
            intCount = 7;
        }

        reader.Position = intsStart + intCount * 4;
        if (reader.RemainingBytes < 16) return false;
        if (!TryReadAlignedString(reader, 262144, out _)) return false; // characterSequence
        if (!TryReadAlignedString(reader, 256, out _)) return false;    // referencedFontAssetGUID
        if (!TryReadAlignedString(reader, 256, out _)) return false;    // referencedTextAssetGUID
        if (reader.RemainingBytes < 16) return false;
        _ = reader.ReadInt32();  // fontStyle
        _ = reader.ReadSingle(); // fontStyleModifier
        _ = reader.ReadInt32();  // renderMode
        return TryReadAlignedBool(reader, out _); // includeFontFeatures
    }

    private static bool TryReadTmpGlyphAndAtlasSection(ObjectReader reader, OrderedDictionary fields)
    {
        if (reader.RemainingBytes < 12)
        {
            return false;
        }

        int glyphCount = reader.ReadInt32();
        if (glyphCount < 0 || (long)glyphCount * 48L > reader.RemainingBytes)
        {
            return false;
        }

        long glyphsStart = reader.Position;
        int pptrSize = GetPPtrByteSize(reader);

        int detectedStride = 52;
        if (glyphCount > 0)
        {
            bool StrideLandsOnValidCharAndAtlas(int stride)
            {
                long charCountPos = glyphsStart + (long)glyphCount * stride;
                if (charCountPos + 4 > reader.byteStart + reader.byteSize) return false;
                reader.Position = charCountPos;
                int cCount = reader.ReadInt32();
                if (cCount < 0 || (long)cCount * 16L > reader.byteStart + reader.byteSize - (charCountPos + 4)) return false;
                long atlasCountPos = charCountPos + 4 + (long)cCount * 16;
                if (atlasCountPos + 4 > reader.byteStart + reader.byteSize) return false;
                if (cCount > 0)
                {
                    int elemType = reader.ReadInt32();
                    if (elemType is not (1 or 2)) return false;
                }
                reader.Position = atlasCountPos;
                int aCount = reader.ReadInt32();
                return aCount >= 0 && atlasCountPos + 4 + (long)aCount * pptrSize <= reader.byteStart + reader.byteSize;
            }

            if (StrideLandsOnValidCharAndAtlas(52))
            {
                detectedStride = 52;
            }
            else if (StrideLandsOnValidCharAndAtlas(48))
            {
                detectedStride = 48;
            }
            else
            {
                return false;
            }
        }

        reader.Position = glyphsStart;
        var glyphList = new List<object>(glyphCount);
        for (int i = 0; i < glyphCount; i++)
        {
            uint index = reader.ReadUInt32();
            float mw = reader.ReadSingle();
            float mh = reader.ReadSingle();
            float bx = reader.ReadSingle();
            float by = reader.ReadSingle();
            float adv = reader.ReadSingle();
            int rx = reader.ReadInt32();
            int ry = reader.ReadInt32();
            int rw = reader.ReadInt32();
            int rh = reader.ReadInt32();
            float scale = reader.ReadSingle();
            int atlasIdx = reader.ReadInt32();
            if (detectedStride == 52)
            {
                _ = reader.ReadInt32(); // m_ClassDefinitionType
            }

            glyphList.Add(new OrderedDictionary
            {
                ["m_Index"] = index,
                ["m_Metrics"] = new OrderedDictionary
                {
                    ["m_Width"] = mw,
                    ["m_Height"] = mh,
                    ["m_HorizontalBearingX"] = bx,
                    ["m_HorizontalBearingY"] = by,
                    ["m_HorizontalAdvance"] = adv
                },
                ["m_GlyphRect"] = new OrderedDictionary
                {
                    ["m_X"] = rx,
                    ["m_Y"] = ry,
                    ["m_Width"] = rw,
                    ["m_Height"] = rh
                },
                ["m_Scale"] = scale,
                ["m_AtlasIndex"] = atlasIdx
            });
        }

        if (reader.RemainingBytes < 4) return false;
        int charCount = reader.ReadInt32();
        if (charCount < 0 || (long)charCount * 16 > reader.RemainingBytes)
        {
            return false;
        }

        var charList = new List<object>(charCount);
        for (int i = 0; i < charCount; i++)
        {
            _ = reader.ReadInt32(); // m_ElementType (byte aligned4)
            uint unicode = reader.ReadUInt32();
            uint glyphIndex = reader.ReadUInt32();
            float cScale = reader.ReadSingle();
            charList.Add(new OrderedDictionary
            {
                ["m_Unicode"] = unicode,
                ["m_GlyphIndex"] = glyphIndex,
                ["m_Scale"] = cScale
            });
        }

        if (!TryReadPPtrArray(reader, 64, out var atlasTextures))
        {
            return false;
        }

        fields["m_GlyphTable"] = glyphList;
        fields["m_CharacterTable"] = charList;
        fields["m_AtlasTextures"] = atlasTextures;
        return true;
    }

    private static bool TrySkipGlyphRectList(ObjectReader reader)
    {
        if (reader.RemainingBytes < 4) return false;
        int count = reader.ReadInt32();
        if (count < 0 || (long)count * 16 > reader.RemainingBytes) return false;
        reader.Position += (long)count * 16;
        return true;
    }

    private static bool TryReadLegacyFaceInfoAndTail(ObjectReader reader, OrderedDictionary fields)
    {
        if (!TryReadAlignedString(reader, 256, out string legName)) return false;
        if (reader.RemainingBytes < 80) return false; // 20 floats/ints in FaceInfo_Legacy
        float ptSz = reader.ReadSingle();
        float legScale = reader.ReadSingle();
        _ = reader.ReadInt32(); // CharacterCount
        float lineH = reader.ReadSingle();
        _ = reader.ReadSingle(); // Baseline
        float asc = reader.ReadSingle();
        _ = reader.ReadSingle(); // CapHeight
        float desc = reader.ReadSingle();
        for (int i = 0; i < 9; i++) _ = reader.ReadSingle();
        float legPad = reader.ReadSingle();
        float legAw = reader.ReadSingle();
        float legAh = reader.ReadSingle();

        if (!TryReadPPtrDict(reader, out var legacyAtlas)) return false;
        if (reader.RemainingBytes < 16) return false;
        int aw = reader.ReadInt32();
        int ah = reader.ReadInt32();
        int apad = reader.ReadInt32();
        int arm = reader.ReadInt32();

        if (!fields.Contains("m_fontInfo"))
        {
            fields["m_fontInfo"] = new OrderedDictionary
            {
                ["Name"] = legName,
                ["PointSize"] = ptSz,
                ["Scale"] = legScale,
                ["LineHeight"] = lineH,
                ["Ascender"] = asc,
                ["Descender"] = desc,
                ["Padding"] = legPad,
                ["AtlasWidth"] = legAw,
                ["AtlasHeight"] = legAh
            };
        }
        fields["atlas"] = legacyAtlas;
        if (aw > 0) fields["m_AtlasWidth"] = aw;
        if (ah > 0) fields["m_AtlasHeight"] = ah;
        if (apad >= 0) fields["m_AtlasPadding"] = apad;
        fields["m_AtlasRenderMode"] = arm;

        // Optional legacy m_glyphInfoList (36 bytes per entry: int id + 8 floats)
        if (reader.RemainingBytes >= 4)
        {
            int lgCount = reader.ReadInt32();
            if (lgCount > 0 && (long)lgCount * 36 <= reader.RemainingBytes)
            {
                var lgList = new List<object>(lgCount);
                for (int i = 0; i < lgCount; i++)
                {
                    lgList.Add(new OrderedDictionary
                    {
                        ["id"] = reader.ReadInt32(),
                        ["x"] = reader.ReadSingle(),
                        ["y"] = reader.ReadSingle(),
                        ["width"] = reader.ReadSingle(),
                        ["height"] = reader.ReadSingle(),
                        ["xOffset"] = reader.ReadSingle(),
                        ["yOffset"] = reader.ReadSingle(),
                        ["xAdvance"] = reader.ReadSingle(),
                        ["scale"] = reader.ReadSingle()
                    });
                }
                fields["m_glyphInfoList"] = lgList;
            }
        }

        return true;
    }

    private static OrderedDictionary? TryParseTmpSettingsBinary(ObjectReader reader, byte enabled, string name)
    {
        var fields = new OrderedDictionary
        {
            ["m_Enabled"] = enabled,
            ["m_Name"] = name
        };

        // Era B (TMP 4.x / 2023.2–6000.x): starts with string assetVersion (e.g. "2" / "1")
        bool isEraB = PeekIsAsciiVersionString(reader);
        if (isEraB)
        {
            if (!TryReadAlignedString(reader, 32, out _)) return null; // assetVersion
            if (reader.RemainingBytes < 12) return null;
            _ = reader.ReadInt32(); // m_TextWrappingMode
            if (!TryReadAlignedBool(reader, out _)) return null; // m_enableKerning
            if (reader.RemainingBytes < 4) return null;
            int featCount = reader.ReadInt32();
            if (featCount < 0 || (long)featCount * 4 > reader.RemainingBytes) return null;
            reader.Position += (long)featCount * 4;
            if (reader.RemainingBytes < 32) return null;
            for (int i = 0; i < 8; i++)
            {
                _ = reader.ReadInt32(); // enableExtraPadding, enableTintAllSprites, enableParseEscapeCharacters, EnableRaycastTarget, GetFontFeaturesAtRuntime, missingGlyphCharacter, ClearDynamicDataOnBuild, warningsDisabled
            }
        }
        else
        {
            // Era A (TMP 2.x/3.x — Unity 2019–2022): 9 × 4-byte bools/ints before m_defaultFontAsset
            if (reader.RemainingBytes < 36) return null;
            for (int i = 0; i < 9; i++)
            {
                _ = reader.ReadInt32();
            }
        }

        if (!TryReadPPtrDict(reader, out var defaultFont)) return null;
        fields["m_defaultFontAsset"] = defaultFont;

        // Parse m_fallbackFontAssets right after m_defaultFontAssetPath + default sizes + container sizes + 2 bools
        if (TryReadAlignedString(reader, 512, out _) && reader.RemainingBytes >= 36)
        {
            _ = reader.ReadSingle(); // m_defaultFontSize
            _ = reader.ReadSingle(); // m_defaultAutoSizeMinRatio
            _ = reader.ReadSingle(); // m_defaultAutoSizeMaxRatio
            _ = reader.ReadSingle(); // container1.x
            _ = reader.ReadSingle(); // container1.y
            _ = reader.ReadSingle(); // container2.x
            _ = reader.ReadSingle(); // container2.y
            _ = reader.ReadInt32();  // m_autoSizeTextContainer (bool a4)
            _ = reader.ReadInt32();  // m_IsTextObjectScaleStatic (bool a4)
            if (TryReadPPtrArray(reader, 256, out var fallbacks))
            {
                fields["m_fallbackFontAssets"] = fallbacks;
            }
        }

        return fields;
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

    private static bool IsTmpSubMesh(string className)
    {
        string shortName = ShortClassName(className);
        return shortName.Equals("TMP_SubMeshUI", StringComparison.OrdinalIgnoreCase)
            || shortName.Equals("TMP_SubMesh", StringComparison.OrdinalIgnoreCase);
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

    private static Quaternion SanitizeQuaternion(Quaternion q)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
        {
            return new Quaternion(0f, 0f, 0f, 1f);
        }

        float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (lenSq <= 1e-8f)
        {
            return new Quaternion(0f, 0f, 0f, 1f);
        }

        float invLen = 1f / MathF.Sqrt(lenSq);
        return new Quaternion(q.X * invLen, q.Y * invLen, q.Z * invLen, q.W * invLen);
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
