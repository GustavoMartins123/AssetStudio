#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;

namespace AssetStudio;

public readonly record struct UiScriptIdentity(string ClassName, string Namespace, string AssemblyName);

public sealed class UnityUiReconstructionService
{
    private const float RadToDeg = 180f / MathF.PI;
    private const float DegToRad = MathF.PI / 180f;

    public static long ComputeDeterministicFileId(string assetKind, string? serializedFileName, long pathId, string? fallbackKey = null)
    {
        var guid = UnityProjectGuidUtility.ComputeAssetGuid(assetKind, serializedFileName, pathId, fallbackKey);
        if (ulong.TryParse(guid.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
        {
            long positive = (long)(parsed & 0x7FFF_FFFF_FFFF_FFFFUL);
            return positive == 0 ? 1L : positive;
        }

        return 1L;
    }

    public UiCanvasDocument ExtractCanvasDocument(
        GameObject rootGameObject,
        float previewViewportWidth = 1920f,
        float previewViewportHeight = 1080f,
        Func<Object, OrderedDictionary?>? fieldProvider = null,
        Func<MonoBehaviour, UiScriptIdentity?>? scriptInfoProvider = null)
    {
        if (rootGameObject == null)
        {
            throw new ArgumentNullException(nameof(rootGameObject));
        }

        float safeViewportW = previewViewportWidth > 0f && !float.IsNaN(previewViewportWidth) ? previewViewportWidth : 1920f;
        float safeViewportH = previewViewportHeight > 0f && !float.IsNaN(previewViewportHeight) ? previewViewportHeight : 1080f;

        var diagnostics = new List<string>();
        var visited = new HashSet<(SerializedFile?, long)>();
        var rootNode = BuildHierarchyNode(rootGameObject, fieldProvider, scriptInfoProvider, diagnostics, visited);

        var canvasSettings = rootNode.CanvasSettings ?? new UiCanvasSettings();
        var document = new UiCanvasDocument
        {
            RootName = string.IsNullOrWhiteSpace(rootGameObject.m_Name) ? $"Canvas_{rootGameObject.m_PathID}" : rootGameObject.m_Name,
            CanvasSettings = canvasSettings,
            PreviewViewportWidth = safeViewportW,
            PreviewViewportHeight = safeViewportH,
            RootNodes = new List<UiHierarchyNode> { rootNode },
            Diagnostics = diagnostics
        };

        ComputeLayoutRects(document);
        return document;
    }

    public List<UiCanvasDocument> ExtractAllCanvasDocuments(
        IEnumerable<GameObject> gameObjects,
        float previewViewportWidth = 1920f,
        float previewViewportHeight = 1080f,
        Func<Object, OrderedDictionary?>? fieldProvider = null,
        Func<MonoBehaviour, UiScriptIdentity?>? scriptInfoProvider = null)
    {
        if (gameObjects == null)
        {
            throw new ArgumentNullException(nameof(gameObjects));
        }

        var canvasRoots = new List<GameObject>();
        var seen = new HashSet<(SerializedFile?, long)>();

        foreach (var go in gameObjects)
        {
            if (go == null || !seen.Add((go.assetsFile, go.m_PathID)))
            {
                continue;
            }

            if (!HasComponentOfType(go, ClassIDType.Canvas))
            {
                continue;
            }

            if (HasAncestorCanvas(go))
            {
                continue;
            }

            canvasRoots.Add(go);
        }

        canvasRoots.Sort(static (a, b) =>
        {
            int fileCmp = StringComparer.Ordinal.Compare(a.assetsFile?.fileName ?? string.Empty, b.assetsFile?.fileName ?? string.Empty);
            return fileCmp != 0 ? fileCmp : a.m_PathID.CompareTo(b.m_PathID);
        });

        var results = new List<UiCanvasDocument>(canvasRoots.Count);
        for (int i = 0; i < canvasRoots.Count; i++)
        {
            results.Add(ExtractCanvasDocument(canvasRoots[i], previewViewportWidth, previewViewportHeight, fieldProvider, scriptInfoProvider));
        }

        return results;
    }

    public static float ComputeCanvasScaleFactor(UiCanvasSettings settings, float viewportWidth, float viewportHeight)
    {
        return ComputeCanvasScaleFactor(settings, viewportWidth, viewportHeight, screenDpi: 0f);
    }

    public static float ComputeCanvasScaleFactor(UiCanvasSettings settings, float viewportWidth, float viewportHeight, float screenDpi)
    {
        if (settings == null)
        {
            return 1f;
        }

        float safeW = viewportWidth > 0f && float.IsFinite(viewportWidth) ? viewportWidth : 1920f;
        float safeH = viewportHeight > 0f && float.IsFinite(viewportHeight) ? viewportHeight : 1080f;

        switch (settings.ScaleMode)
        {
            case UiScaleMode.ScaleWithScreenSize:
            {
                float refW = settings.ReferenceResolutionX > 0f && float.IsFinite(settings.ReferenceResolutionX) ? settings.ReferenceResolutionX : 800f;
                float refH = settings.ReferenceResolutionY > 0f && float.IsFinite(settings.ReferenceResolutionY) ? settings.ReferenceResolutionY : 600f;
                float factor = settings.ScreenMatchMode switch
                {
                    UiScreenMatchMode.Expand => MathF.Min(safeW / refW, safeH / refH),
                    UiScreenMatchMode.Shrink => MathF.Max(safeW / refW, safeH / refH),
                    _ => ComputeWeightedScaleFactor(safeW, safeH, refW, refH, settings.MatchWidthOrHeight)
                };
                return factor > 0f && float.IsFinite(factor) ? factor : 1f;
            }
            case UiScaleMode.ConstantPhysicalSize:
            {
                float currentDpi = screenDpi > 0f && float.IsFinite(screenDpi)
                    ? screenDpi
                    : (settings.ScreenDpi > 0f && float.IsFinite(settings.ScreenDpi)
                        ? settings.ScreenDpi
                        : (settings.FallbackScreenDpi > 0f && float.IsFinite(settings.FallbackScreenDpi) ? settings.FallbackScreenDpi : 96f));
                float unitDpi = settings.PhysicalUnit switch
                {
                    UiPhysicalUnit.Centimeters => 2.54f,
                    UiPhysicalUnit.Millimeters => 25.4f,
                    UiPhysicalUnit.Inches => 1f,
                    UiPhysicalUnit.Points => 72f,
                    UiPhysicalUnit.Picas => 6f,
                    _ => 72f
                };
                float factor = currentDpi / unitDpi;
                return factor > 0f && float.IsFinite(factor) ? factor : 1f;
            }
            case UiScaleMode.ConstantPixelSize:
            default:
                return settings.ScaleFactor > 0f && float.IsFinite(settings.ScaleFactor) ? settings.ScaleFactor : 1f;
        }
    }

    private static float ComputeWeightedScaleFactor(float width, float height, float refWidth, float refHeight, float matchWidthOrHeight)
    {
        float match = float.IsFinite(matchWidthOrHeight) ? Math.Clamp(matchWidthOrHeight, 0f, 1f) : 0.5f;
        float logWidth = MathF.Log2(width / refWidth);
        float logHeight = MathF.Log2(height / refHeight);
        return MathF.Pow(2f, logWidth + (logHeight - logWidth) * match);
    }

    public static void ComputeLayoutRects(UiCanvasDocument document)
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        ComputeLayoutRects(
            document.RootNodes,
            document.CanvasSettings,
            document.PreviewViewportWidth,
            document.PreviewViewportHeight);

        int totalCount = 0;
        int tmpCount = 0;
        CountNodes(document.RootNodes, ref totalCount, ref tmpCount);
        document.TotalNodeCount = totalCount;
        document.TextMeshProCount = tmpCount;
    }

    public static void ComputeLayoutRects(
        IReadOnlyList<UiHierarchyNode> rootNodes,
        UiCanvasSettings canvasSettings,
        float viewportWidth,
        float viewportHeight)
    {
        if (rootNodes == null)
        {
            throw new ArgumentNullException(nameof(rootNodes));
        }

        float safeW = viewportWidth > 0f && !float.IsNaN(viewportWidth) ? viewportWidth : 1920f;
        float safeH = viewportHeight > 0f && !float.IsNaN(viewportHeight) ? viewportHeight : 1080f;
        var effectiveSettings = canvasSettings ?? new UiCanvasSettings();
        float scaleFactor = ComputeCanvasScaleFactor(effectiveSettings, safeW, safeH);
        float canvasWidth = safeW / scaleFactor;
        float canvasHeight = safeH / scaleFactor;

        var rootCanvasRect = new UiRect(0f, 0f, canvasWidth, canvasHeight);
        for (int i = 0; i < rootNodes.Count; i++)
        {
            var root = rootNodes[i];
            if (root == null)
            {
                continue;
            }

            if (root.CanvasSettings != null && root.CanvasSettings.RenderMode != UiCanvasRenderMode.WorldSpace)
            {
                root.RectTransform ??= new UiRectTransformData();
                root.RectTransform.ComputedScreenRect = new UiRect(0f, 0f, safeW, safeH);
                for (int c = 0; c < root.Children.Count; c++)
                {
                    ComputeNodeLayoutRecursive(root.Children[c], rootCanvasRect, canvasHeight, scaleFactor);
                }
            }
            else
            {
                ComputeNodeLayoutRecursive(root, rootCanvasRect, canvasHeight, scaleFactor);
            }
        }
    }

    private static void ComputeNodeLayoutRecursive(
        UiHierarchyNode node,
        UiRect parentCanvasRect,
        float canvasHeight,
        float scaleFactor)
    {
        if (node == null)
        {
            return;
        }

        var rt = node.RectTransform ??= new UiRectTransformData();

        float anchorMinX = parentCanvasRect.X + parentCanvasRect.Width * rt.AnchorMin.X;
        float anchorMaxX = parentCanvasRect.X + parentCanvasRect.Width * rt.AnchorMax.X;
        float anchorMinY = parentCanvasRect.Y + parentCanvasRect.Height * rt.AnchorMin.Y;
        float anchorMaxY = parentCanvasRect.Y + parentCanvasRect.Height * rt.AnchorMax.Y;

        float width = (anchorMaxX - anchorMinX) + rt.SizeDelta.X;
        float height = (anchorMaxY - anchorMinY) + rt.SizeDelta.Y;

        float anchorRefX = anchorMinX + (anchorMaxX - anchorMinX) * rt.Pivot.X;
        float anchorRefY = anchorMinY + (anchorMaxY - anchorMinY) * rt.Pivot.Y;

        float pivotX = anchorRefX + rt.AnchoredPosition.X;
        float pivotY = anchorRefY + rt.AnchoredPosition.Y;

        float scaleX = MathF.Abs(rt.LocalScale.X);
        float scaleY = MathF.Abs(rt.LocalScale.Y);
        float scaledWidth = width * scaleX;
        float scaledHeight = height * scaleY;

        float left = pivotX - scaledWidth * rt.Pivot.X;
        float bottom = pivotY - scaledHeight * rt.Pivot.Y;

        float screenX = left * scaleFactor;
        float screenY = (canvasHeight - (bottom + scaledHeight)) * scaleFactor;
        float screenW = scaledWidth * scaleFactor;
        float screenH = scaledHeight * scaleFactor;

        rt.ComputedScreenRect = new UiRect(screenX, screenY, screenW, screenH);

        var childParentRect = new UiRect(left, bottom, scaledWidth, scaledHeight);
        for (int i = 0; i < node.Children.Count; i++)
        {
            ComputeNodeLayoutRecursive(node.Children[i], childParentRect, canvasHeight, scaleFactor);
        }
    }

    public static string BuildUnityYaml(UiCanvasDocument document)
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var sb = new StringBuilder(2048);
        sb.Append("%YAML 1.1\n");
        sb.Append("%TAG !u! tag:unity3d.com,2011:\n");

        for (int i = 0; i < document.RootNodes.Count; i++)
        {
            AppendNodeYamlRecursive(sb, document.RootNodes[i], fatherRectTransformFileId: 0L, rootOrder: i);
        }

        return sb.ToString();
    }

    private static void AppendNodeYamlRecursive(StringBuilder sb, UiHierarchyNode node, long fatherRectTransformFileId, int rootOrder)
    {
        long goFileId = node.DeterministicFileId > 0
            ? node.DeterministicFileId
            : ComputeDeterministicFileId("ui-go", node.SerializedFileName, node.GameObjectPathId, node.Name);

        long rtFileId = ComputeDeterministicFileId("ui-rt", node.SerializedFileName, node.GameObjectPathId, $"{node.Name}|rt");
        bool emitCanvas = node.CanvasSettings != null;
        long canvasFileId = emitCanvas
            ? ComputeDeterministicFileId("ui-canvas", node.SerializedFileName, node.GameObjectPathId, $"{node.Name}|canvas")
            : 0L;

        bool emitCanvasRenderer = node.HasCanvasRenderer || node.TextData != null || node.GraphicData != null;
        long crFileId = emitCanvasRenderer
            ? ComputeDeterministicFileId("ui-cr", node.SerializedFileName, node.GameObjectPathId, $"{node.Name}|cr")
            : 0L;

        bool emitTmp = node.TextData != null && node.TextData.IsTextMeshPro;
        long tmpFileId = emitTmp
            ? ComputeDeterministicFileId("ui-tmp", node.SerializedFileName, node.GameObjectPathId, $"{node.Name}|tmp")
            : 0L;

        // 1. GameObject (classID 1)
        sb.Append("--- !u!1 &").Append(goFileId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("GameObject:\n");
        sb.Append("  m_ObjectHideFlags: 0\n");
        sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
        sb.Append("  m_PrefabInstance: {fileID: 0}\n");
        sb.Append("  m_PrefabAsset: {fileID: 0}\n");
        sb.Append("  serializedVersion: 6\n");
        sb.Append("  m_Component:\n");
        sb.Append("  - component: {fileID: ").Append(rtFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        if (emitCanvas)
        {
            sb.Append("  - component: {fileID: ").Append(canvasFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        }
        if (emitCanvasRenderer)
        {
            sb.Append("  - component: {fileID: ").Append(crFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        }
        if (emitTmp)
        {
            sb.Append("  - component: {fileID: ").Append(tmpFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        }
        sb.Append("  m_Layer: 5\n");
        sb.Append("  m_Name: ").Append(FormatYamlScalarString(node.Name)).Append('\n');
        sb.Append("  m_TagString: Untagged\n");
        sb.Append("  m_Icon: {fileID: 0}\n");
        sb.Append("  m_NavMeshLayer: 0\n");
        sb.Append("  m_StaticEditorFlags: 0\n");
        sb.Append("  m_IsActive: ").Append(node.IsActive ? "1\n" : "0\n");

        // 2. RectTransform (classID 224)
        var rt = node.RectTransform ?? new UiRectTransformData();
        float halfRad = rt.LocalRotationZ * DegToRad * 0.5f;
        float qz = MathF.Sin(halfRad);
        float qw = MathF.Cos(halfRad);

        sb.Append("--- !u!224 &").Append(rtFileId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("RectTransform:\n");
        sb.Append("  m_ObjectHideFlags: 0\n");
        sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
        sb.Append("  m_PrefabInstance: {fileID: 0}\n");
        sb.Append("  m_PrefabAsset: {fileID: 0}\n");
        sb.Append("  m_GameObject: {fileID: ").Append(goFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        sb.Append("  m_LocalRotation: {x: 0, y: 0, z: ").Append(FormatFloat(qz)).Append(", w: ").Append(FormatFloat(qw, 1f)).Append("}\n");
        sb.Append("  m_LocalPosition: {x: 0, y: 0, z: 0}\n");
        sb.Append("  m_LocalScale: {x: ").Append(FormatFloat(rt.LocalScale.X, 1f)).Append(", y: ").Append(FormatFloat(rt.LocalScale.Y, 1f)).Append(", z: 1}\n");

        if (node.Children.Count == 0)
        {
            sb.Append("  m_Children: []\n");
        }
        else
        {
            sb.Append("  m_Children:\n");
            for (int i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                long childRtFileId = ComputeDeterministicFileId("ui-rt", child.SerializedFileName, child.GameObjectPathId, $"{child.Name}|rt");
                sb.Append("  - {fileID: ").Append(childRtFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
            }
        }

        sb.Append("  m_Father: {fileID: ").Append(fatherRectTransformFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
        sb.Append("  m_RootOrder: ").Append(rootOrder.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("  m_AnchorMin: {x: ").Append(FormatFloat(rt.AnchorMin.X)).Append(", y: ").Append(FormatFloat(rt.AnchorMin.Y)).Append("}\n");
        sb.Append("  m_AnchorMax: {x: ").Append(FormatFloat(rt.AnchorMax.X)).Append(", y: ").Append(FormatFloat(rt.AnchorMax.Y)).Append("}\n");
        sb.Append("  m_AnchoredPosition: {x: ").Append(FormatFloat(rt.AnchoredPosition.X)).Append(", y: ").Append(FormatFloat(rt.AnchoredPosition.Y)).Append("}\n");
        sb.Append("  m_SizeDelta: {x: ").Append(FormatFloat(rt.SizeDelta.X)).Append(", y: ").Append(FormatFloat(rt.SizeDelta.Y)).Append("}\n");
        sb.Append("  m_Pivot: {x: ").Append(FormatFloat(rt.Pivot.X)).Append(", y: ").Append(FormatFloat(rt.Pivot.Y)).Append("}\n");

        // 3. Canvas (classID 223)
        if (emitCanvas && node.CanvasSettings != null)
        {
            var cs = node.CanvasSettings;
            sb.Append("--- !u!223 &").Append(canvasFileId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("Canvas:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_GameObject: {fileID: ").Append(goFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
            sb.Append("  m_Enabled: 1\n");
            sb.Append("  serializedVersion: 3\n");
            sb.Append("  m_RenderMode: ").Append(((int)cs.RenderMode).ToString(CultureInfo.InvariantCulture)).Append('\n');
            long localCamFileId = cs.CameraFileId == 0 ? cs.CameraPathId : 0L;
            sb.Append("  m_Camera: {fileID: ").Append(localCamFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
            sb.Append("  m_PlaneDistance: ").Append(FormatFloat(cs.PlaneDistance, 100f)).Append('\n');
            sb.Append("  m_PixelPerfect: ").Append(cs.PixelPerfect ? "1\n" : "0\n");
            sb.Append("  m_ReceivesEvents: 1\n");
            sb.Append("  m_OverrideSorting: ").Append(cs.OverrideSorting ? "1\n" : "0\n");
            sb.Append("  m_OverridePixelPerfect: 0\n");
            sb.Append("  m_SortingBucketNormalizedSize: 0\n");
            sb.Append("  m_AdditionalShaderChannelsFlag: ").Append(cs.AdditionalShaderChannelsFlag.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("  m_SortingLayerID: ").Append(cs.SortingLayerId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("  m_SortingOrder: ").Append(cs.SortOrder.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("  m_TargetDisplay: ").Append(cs.TargetDisplay.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        // 4. CanvasRenderer (classID 222)
        if (emitCanvasRenderer)
        {
            sb.Append("--- !u!222 &").Append(crFileId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("CanvasRenderer:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_GameObject: {fileID: ").Append(goFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
            sb.Append("  m_CullTransparentMesh: 1\n");
        }

        // 5. TextMeshProUGUI MonoBehaviour (classID 114)
        if (emitTmp && node.TextData != null)
        {
            var tmp = node.TextData;
            var tmpGuid = UnityProjectGuidUtility.ComputeScriptGuid("Unity.TextMeshPro", "TMPro", "TextMeshProUGUI");
            sb.Append("--- !u!114 &").Append(tmpFileId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("MonoBehaviour:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_GameObject: {fileID: ").Append(goFileId.ToString(CultureInfo.InvariantCulture)).Append("}\n");
            sb.Append("  m_Enabled: 1\n");
            sb.Append("  m_EditorHideFlags: 0\n");
            sb.Append("  m_Script: {fileID: 11500000, guid: ").Append(tmpGuid).Append(", type: 3}\n");
            sb.Append("  m_Name: \n");
            sb.Append("  m_EditorClassIdentifier: \n");
            sb.Append("  m_Color: {r: ").Append(FormatFloat(tmp.ColorRgba.R, 1f))
                .Append(", g: ").Append(FormatFloat(tmp.ColorRgba.G, 1f))
                .Append(", b: ").Append(FormatFloat(tmp.ColorRgba.B, 1f))
                .Append(", a: ").Append(FormatFloat(tmp.ColorRgba.A, 1f)).Append("}\n");
            sb.Append("  m_RaycastTarget: ").Append((node.GraphicData?.RaycastTarget ?? true) ? "1\n" : "0\n");
            sb.Append("  m_text: ").Append(FormatYamlScalarString(tmp.Text)).Append('\n');
            sb.Append("  m_fontSize: ").Append(FormatFloat(tmp.FontSize, 36f)).Append('\n');
            sb.Append("  m_fontColor: {r: ").Append(FormatFloat(tmp.ColorRgba.R, 1f))
                .Append(", g: ").Append(FormatFloat(tmp.ColorRgba.G, 1f))
                .Append(", b: ").Append(FormatFloat(tmp.ColorRgba.B, 1f))
                .Append(", a: ").Append(FormatFloat(tmp.ColorRgba.A, 1f)).Append("}\n");
            sb.Append("  m_textAlignment: ").Append(MapAlignmentNameToTmpCode(tmp.Alignment).ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("  m_enableWordWrapping: ").Append(tmp.EnableWordWrapping ? "1\n" : "0\n");
            sb.Append("  m_isRichText: ").Append(tmp.RichText ? "1\n" : "0\n");
            sb.Append("  m_overflowMode: ").Append(MapOverflowNameToTmpCode(tmp.OverflowMode).ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("  m_fontAsset: {fileID: 0}\n");
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            AppendNodeYamlRecursive(sb, node.Children[i], rtFileId, i);
        }
    }

    private UiHierarchyNode BuildHierarchyNode(
        GameObject go,
        Func<Object, OrderedDictionary?>? fieldProvider,
        Func<MonoBehaviour, UiScriptIdentity?>? scriptInfoProvider,
        List<string> diagnostics,
        HashSet<(SerializedFile?, long)> visited)
    {
        visited.Add((go.assetsFile, go.m_PathID));

        var fileName = go.assetsFile?.fileName;
        var nodeName = string.IsNullOrWhiteSpace(go.m_Name) ? $"UIObject_{go.m_PathID}" : go.m_Name;

        var node = new UiHierarchyNode
        {
            Name = nodeName,
            GameObjectPathId = go.m_PathID,
            IsActive = go.m_IsActive,
            DeterministicFileId = ComputeDeterministicFileId("ui-go", fileName, go.m_PathID, nodeName),
            SerializedFileName = fileName
        };

        Transform? transform = go.m_Transform;
        UiCanvasSettings? canvasSettings = null;
        OrderedDictionary? canvasScalerFields = null;

        if (go.m_Components != null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull || !compPtr.TryGet<Object>(out var comp) || comp == null)
                {
                    continue;
                }

                if (comp is RectTransform rectTransform)
                {
                    transform = rectTransform;
                    node.RectTransform = ExtractRectTransformData(rectTransform);
                }
                else if (comp is Transform plainTransform && transform == null)
                {
                    transform = plainTransform;
                }
                else if (comp.type == ClassIDType.Canvas)
                {
                    var fields = ReadFields(comp, fieldProvider);
                    canvasSettings = ExtractCanvasSettings(fields, canvasSettings);
                }
                else if (comp.type == ClassIDType.CanvasRenderer)
                {
                    node.HasCanvasRenderer = true;
                }
                else if (comp is MonoBehaviour mb)
                {
                    ProcessMonoBehaviour(mb, node, ref canvasSettings, ref canvasScalerFields, fieldProvider, scriptInfoProvider);
                }
            }
        }

        if (transform is RectTransform rtFromGo && node.RectTransform.SizeDelta == new Vector2(100f, 100f) &&
            node.RectTransform.AnchorMin == new Vector2(0.5f, 0.5f) &&
            node.RectTransform.AnchorMax == new Vector2(0.5f, 0.5f) &&
            node.RectTransform.AnchoredPosition == Vector2.Zero)
        {
            node.RectTransform = ExtractRectTransformData(rtFromGo);
        }
        else if (transform != null && transform is not RectTransform)
        {
            node.RectTransform = new UiRectTransformData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                AnchoredPosition = new Vector2(transform.m_LocalPosition.X, transform.m_LocalPosition.Y),
                SizeDelta = Vector2.Zero,
                Pivot = new Vector2(0.5f, 0.5f),
                LocalScale = new Vector2(transform.m_LocalScale.X, transform.m_LocalScale.Y),
                LocalRotationZ = ExtractRotationZDegrees(transform.m_LocalRotation)
            };
            diagnostics.Add($"Node '{nodeName}' (PathID {go.m_PathID}) uses Transform instead of RectTransform; fallback rect applied.");
        }

        if (canvasScalerFields != null)
        {
            canvasSettings ??= new UiCanvasSettings();
            ApplyCanvasScalerFields(canvasScalerFields, canvasSettings);
        }

        node.CanvasSettings = canvasSettings;

        if (transform?.m_Children != null)
        {
            for (int i = 0; i < transform.m_Children.Length; i++)
            {
                var childPtr = transform.m_Children[i];
                if (childPtr == null || childPtr.IsNull || !childPtr.TryGet(out var childTransform) || childTransform == null)
                {
                    continue;
                }

                if (childTransform.m_GameObject == null || !childTransform.m_GameObject.TryGet(out var childGo) || childGo == null)
                {
                    continue;
                }

                if (!visited.Add((childGo.assetsFile, childGo.m_PathID)))
                {
                    diagnostics.Add($"Cycle detected at child '{childGo.m_Name}' (PathID {childGo.m_PathID}); skipped.");
                    continue;
                }

                var childNode = BuildHierarchyNode(childGo, fieldProvider, scriptInfoProvider, diagnostics, visited);
                node.Children.Add(childNode);
            }
        }

        return node;
    }

    private static UiRectTransformData ExtractRectTransformData(RectTransform rt)
    {
        return new UiRectTransformData
        {
            AnchorMin = rt.m_AnchorMin,
            AnchorMax = rt.m_AnchorMax,
            AnchoredPosition = rt.m_AnchoredPosition,
            SizeDelta = rt.m_SizeDelta,
            Pivot = rt.m_Pivot,
            LocalScale = new Vector2(rt.m_LocalScale.X, rt.m_LocalScale.Y),
            LocalRotationZ = ExtractRotationZDegrees(rt.m_LocalRotation)
        };
    }

    private static float ExtractRotationZDegrees(Quaternion q)
    {
        float sinyCosp = 2f * (q.W * q.Z + q.X * q.Y);
        float cosyCosp = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        float angle = MathF.Atan2(sinyCosp, cosyCosp) * RadToDeg;
        return float.IsNaN(angle) || float.IsInfinity(angle) ? 0f : angle;
    }

    private static void ProcessMonoBehaviour(
        MonoBehaviour mb,
        UiHierarchyNode node,
        ref UiCanvasSettings? canvasSettings,
        ref OrderedDictionary? canvasScalerFields,
        Func<Object, OrderedDictionary?>? fieldProvider,
        Func<MonoBehaviour, UiScriptIdentity?>? scriptInfoProvider)
    {
        var identity = ResolveScriptIdentity(mb, scriptInfoProvider);
        var fields = ReadFields(mb, fieldProvider);

        var className = identity?.ClassName ?? string.Empty;

        if (IsCanvasScaler(className, fields))
        {
            canvasScalerFields = fields;
            return;
        }

        if (IsTextMeshPro(className, fields))
        {
            var tmpData = ExtractTextMeshProData(mb, fields, isTextMeshPro: true);
            node.TextData = tmpData;
            node.GraphicData = new UiGraphicData
            {
                GraphicKind = UiGraphicKind.TextMeshPro,
                ColorRgba = tmpData.ColorRgba,
                RaycastTarget = ReadBool(fields, "m_RaycastTarget", true)
            };
            return;
        }

        if (IsLegacyText(className, fields))
        {
            var textData = ExtractLegacyTextData(mb, fields);
            node.TextData = textData;
            node.GraphicData = new UiGraphicData
            {
                GraphicKind = UiGraphicKind.LegacyText,
                ColorRgba = textData.ColorRgba,
                RaycastTarget = ReadBool(fields, "m_RaycastTarget", true)
            };
            return;
        }

        if (IsImage(className, fields))
        {
            var (spritePathId, spriteName) = ReadAssetPPtr(mb.assetsFile, fields, "m_Sprite");
            node.GraphicData = new UiGraphicData
            {
                GraphicKind = UiGraphicKind.Image,
                ColorRgba = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f)),
                SpritePathId = spritePathId,
                SpriteName = spriteName,
                RaycastTarget = ReadBool(fields, "m_RaycastTarget", true),
                PreserveAspect = ReadBool(fields, "m_PreserveAspect", false)
            };
            return;
        }

        if (IsRawImage(className, fields))
        {
            var (texPathId, texName) = ReadAssetPPtr(mb.assetsFile, fields, "m_Texture");
            node.GraphicData = new UiGraphicData
            {
                GraphicKind = UiGraphicKind.RawImage,
                ColorRgba = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f)),
                SpritePathId = texPathId,
                SpriteName = texName,
                RaycastTarget = ReadBool(fields, "m_RaycastTarget", true)
            };
            return;
        }

        if (IsMask(className))
        {
            node.GraphicData ??= new UiGraphicData
            {
                GraphicKind = UiGraphicKind.Mask,
                ColorRgba = new Color(1f, 1f, 1f, 1f),
                RaycastTarget = false
            };
            return;
        }

        if (string.Equals(className, "Button", StringComparison.OrdinalIgnoreCase))
        {
            node.HasButton = true;
        }
    }

    private static UiScriptIdentity? ResolveScriptIdentity(MonoBehaviour mb, Func<MonoBehaviour, UiScriptIdentity?>? scriptInfoProvider)
    {
        if (scriptInfoProvider != null)
        {
            var provided = scriptInfoProvider(mb);
            if (provided.HasValue)
            {
                return provided.Value;
            }
        }

        if (mb.m_Script != null && !mb.m_Script.IsNull && mb.m_Script.TryGet(out var script) && script != null)
        {
            return new UiScriptIdentity(
                script.m_ClassName ?? string.Empty,
                script.m_Namespace ?? string.Empty,
                script.m_AssemblyName ?? string.Empty);
        }

        return null;
    }

    private static OrderedDictionary? ReadFields(Object obj, Func<Object, OrderedDictionary?>? fieldProvider)
    {
        if (fieldProvider != null)
        {
            var provided = fieldProvider(obj);
            if (provided != null)
            {
                return provided;
            }
        }

        try
        {
            return obj.ToType();
        }
        catch
        {
            return null;
        }
    }

    private static UiCanvasSettings ExtractCanvasSettings(OrderedDictionary? fields, UiCanvasSettings? existing)
    {
        var settings = existing ?? new UiCanvasSettings();
        if (fields == null)
        {
            return settings;
        }

        int renderModeRaw = ReadInt(fields, "m_RenderMode", (int)settings.RenderMode);
        settings.RenderMode = renderModeRaw switch
        {
            0 => UiCanvasRenderMode.ScreenSpaceOverlay,
            1 => UiCanvasRenderMode.ScreenSpaceCamera,
            2 => UiCanvasRenderMode.WorldSpace,
            _ => UiCanvasRenderMode.ScreenSpaceOverlay
        };

        var camDict = GetNestedDictionary(fields, "m_Camera");
        if (camDict != null)
        {
            settings.CameraFileId = ReadInt(camDict, "m_FileID", settings.CameraFileId);
            settings.CameraPathId = ReadLong(camDict, "m_PathID", settings.CameraPathId);
        }

        float planeDist = ReadFloat(fields, "m_PlaneDistance", settings.PlaneDistance);
        if (planeDist > 0f && float.IsFinite(planeDist))
        {
            settings.PlaneDistance = planeDist;
        }

        settings.SortingLayerId = ReadInt(fields, "m_SortingLayerID", settings.SortingLayerId);
        settings.SortOrder = ReadInt(fields, "m_SortingOrder", settings.SortOrder);
        settings.TargetDisplay = ReadInt(fields, "m_TargetDisplay", settings.TargetDisplay);
        settings.PixelPerfect = ReadBool(fields, "m_PixelPerfect", settings.PixelPerfect);
        settings.OverrideSorting = ReadBool(fields, "m_OverrideSorting", settings.OverrideSorting);
        settings.AdditionalShaderChannelsFlag = ReadInt(fields, "m_AdditionalShaderChannelsFlag", settings.AdditionalShaderChannelsFlag);
        return settings;
    }

    private static void ApplyCanvasScalerFields(OrderedDictionary fields, UiCanvasSettings settings)
    {
        int scaleModeRaw = ReadInt(fields, "m_UiScaleMode", (int)settings.ScaleMode);
        settings.ScaleMode = scaleModeRaw switch
        {
            0 => UiScaleMode.ConstantPixelSize,
            1 => UiScaleMode.ScaleWithScreenSize,
            2 => UiScaleMode.ConstantPhysicalSize,
            _ => UiScaleMode.ConstantPixelSize
        };

        var refRes = ReadVector2(fields, "m_ReferenceResolution", new Vector2(settings.ReferenceResolutionX, settings.ReferenceResolutionY));
        if (refRes.X > 0f)
        {
            settings.ReferenceResolutionX = refRes.X;
        }
        if (refRes.Y > 0f)
        {
            settings.ReferenceResolutionY = refRes.Y;
        }

        float scaleFactor = ReadFloat(fields, "m_ScaleFactor", settings.ScaleFactor);
        if (scaleFactor > 0f)
        {
            settings.ScaleFactor = scaleFactor;
        }

        int screenMatchRaw = ReadInt(fields, "m_ScreenMatchMode", (int)settings.ScreenMatchMode);
        settings.ScreenMatchMode = screenMatchRaw switch
        {
            1 => UiScreenMatchMode.Expand,
            2 => UiScreenMatchMode.Shrink,
            _ => UiScreenMatchMode.MatchWidthOrHeight
        };

        settings.MatchWidthOrHeight = Math.Clamp(ReadFloat(fields, "m_MatchWidthOrHeight", settings.MatchWidthOrHeight), 0f, 1f);

        int physUnitRaw = ReadInt(fields, "m_PhysicalUnit", (int)settings.PhysicalUnit);
        settings.PhysicalUnit = physUnitRaw switch
        {
            0 => UiPhysicalUnit.Centimeters,
            1 => UiPhysicalUnit.Millimeters,
            2 => UiPhysicalUnit.Inches,
            3 => UiPhysicalUnit.Points,
            4 => UiPhysicalUnit.Picas,
            _ => UiPhysicalUnit.Points
        };

        float fallbackDpi = ReadFloat(fields, "m_FallbackScreenDPI", ReadFloat(fields, "m_FallbackSpriteDPI", settings.FallbackScreenDpi));
        if (fallbackDpi > 0f && float.IsFinite(fallbackDpi))
        {
            settings.FallbackScreenDpi = fallbackDpi;
        }

        float defaultSpriteDpi = ReadFloat(fields, "m_DefaultSpriteDPI", settings.DefaultSpriteDpi);
        if (defaultSpriteDpi > 0f && float.IsFinite(defaultSpriteDpi))
        {
            settings.DefaultSpriteDpi = defaultSpriteDpi;
        }

        float refPpu = ReadFloat(fields, "m_ReferencePixelsPerUnit", settings.ReferencePixelsPerUnit);
        if (refPpu > 0f && float.IsFinite(refPpu))
        {
            settings.ReferencePixelsPerUnit = refPpu;
        }
    }

    private static UiTextMeshProData ExtractTextMeshProData(MonoBehaviour mb, OrderedDictionary? fields, bool isTextMeshPro)
    {
        var color = ReadColor(fields, "m_fontColor", ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f)));
        if (fields != null && !ContainsKey(fields, "m_fontColor") && ContainsKey(fields, "m_fontColor32"))
        {
            color = ReadColor32(fields, "m_fontColor32", color);
        }

        bool wordWrap = true;
        if (fields != null)
        {
            if (ContainsKey(fields, "m_enableWordWrapping"))
            {
                wordWrap = ReadBool(fields, "m_enableWordWrapping", true);
            }
            else if (ContainsKey(fields, "m_textWrappingMode"))
            {
                wordWrap = ReadInt(fields, "m_textWrappingMode", 1) != 0;
            }
        }

        var (fontPathId, fontName) = ReadAssetPPtr(mb.assetsFile, fields, "m_fontAsset");
        int alignmentCode = ReadInt(fields, "m_textAlignment", 257);
        int overflowCode = ReadInt(fields, "m_overflowMode", 0);

        return new UiTextMeshProData
        {
            Text = ReadString(fields, "m_text", string.Empty),
            FontSize = ReadFloat(fields, "m_fontSize", 36f),
            ColorRgba = color,
            Alignment = MapTmpAlignmentCode(alignmentCode),
            EnableWordWrapping = wordWrap,
            RichText = ReadBool(fields, "m_isRichText", ReadBool(fields, "m_RichText", true)),
            OverflowMode = MapTmpOverflowCode(overflowCode),
            FontAssetName = fontName,
            FontAssetPathId = fontPathId,
            IsTextMeshPro = isTextMeshPro
        };
    }

    private static UiTextMeshProData ExtractLegacyTextData(MonoBehaviour mb, OrderedDictionary? fields)
    {
        var fontData = GetNestedDictionary(fields, "m_FontData");
        var (fontPathId, fontName) = ReadAssetPPtr(mb.assetsFile, fontData ?? fields, "m_Font");
        int alignmentCode = ReadInt(fontData, "m_Alignment", 0);
        int horizontalOverflow = ReadInt(fontData, "m_HorizontalOverflow", 0);

        return new UiTextMeshProData
        {
            Text = ReadString(fields, "m_Text", string.Empty),
            FontSize = ReadFloat(fontData, "m_FontSize", 14f),
            ColorRgba = ReadColor(fields, "m_Color", new Color(1f, 1f, 1f, 1f)),
            Alignment = MapLegacyAlignmentCode(alignmentCode),
            EnableWordWrapping = horizontalOverflow == 0,
            RichText = ReadBool(fontData, "m_RichText", true),
            OverflowMode = horizontalOverflow == 0 ? "Wrap" : "Overflow",
            FontAssetName = fontName,
            FontAssetPathId = fontPathId,
            IsTextMeshPro = false
        };
    }

    private static bool IsCanvasScaler(string className, OrderedDictionary? fields)
    {
        if (string.Equals(className, "CanvasScaler", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(className) && fields != null &&
               (ContainsKey(fields, "m_UiScaleMode") || ContainsKey(fields, "m_ReferenceResolution"));
    }

    private static bool IsTextMeshPro(string className, OrderedDictionary? fields)
    {
        if (string.Equals(className, "TextMeshProUGUI", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(className, "TMP_Text", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(className, "TextMeshPro", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(className) && fields != null &&
               ContainsKey(fields, "m_text") && (ContainsKey(fields, "m_fontSize") || ContainsKey(fields, "m_fontAsset"));
    }

    private static bool IsLegacyText(string className, OrderedDictionary? fields)
    {
        if (string.Equals(className, "Text", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(className) && fields != null &&
               ContainsKey(fields, "m_Text") && ContainsKey(fields, "m_FontData");
    }

    private static bool IsImage(string className, OrderedDictionary? fields)
    {
        if (string.Equals(className, "Image", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(className) && fields != null &&
               ContainsKey(fields, "m_Sprite") && ContainsKey(fields, "m_Color");
    }

    private static bool IsRawImage(string className, OrderedDictionary? fields)
    {
        if (string.Equals(className, "RawImage", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrEmpty(className) && fields != null &&
               ContainsKey(fields, "m_Texture") && ContainsKey(fields, "m_UVRect");
    }

    private static bool IsMask(string className)
    {
        return string.Equals(className, "Mask", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(className, "RectMask2D", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasComponentOfType(GameObject go, ClassIDType classId)
    {
        if (go.m_Components == null)
        {
            return false;
        }

        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var ptr = go.m_Components[i];
            if (ptr != null && !ptr.IsNull && ptr.TryGet<Object>(out var comp) && comp != null && comp.type == classId)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAncestorCanvas(GameObject go)
    {
        var current = go.m_Transform;
        var visited = new HashSet<(SerializedFile?, long)>();
        if (current != null)
        {
            visited.Add((current.assetsFile, current.m_PathID));
        }

        while (current != null)
        {
            if (current.m_Father == null || current.m_Father.IsNull || !current.m_Father.TryGet(out var parent) || parent == null)
            {
                return false;
            }

            if (!visited.Add((parent.assetsFile, parent.m_PathID)))
            {
                return false;
            }

            if (parent.m_GameObject != null && parent.m_GameObject.TryGet(out var parentGo) && parentGo != null &&
                HasComponentOfType(parentGo, ClassIDType.Canvas))
            {
                return true;
            }

            current = parent;
        }

        return false;
    }

    private static void CountNodes(IReadOnlyList<UiHierarchyNode> nodes, ref int totalCount, ref int tmpCount)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node == null)
            {
                continue;
            }

            totalCount++;
            if (node.TextData != null && node.TextData.IsTextMeshPro)
            {
                tmpCount++;
            }

            if (node.Children.Count > 0)
            {
                CountNodes(node.Children, ref totalCount, ref tmpCount);
            }
        }
    }

    private static bool ContainsKey(OrderedDictionary? dict, string key)
    {
        return dict != null && dict.Contains(key);
    }

    private static OrderedDictionary? GetNestedDictionary(OrderedDictionary? dict, string key)
    {
        if (dict == null || !dict.Contains(key))
        {
            return null;
        }

        return dict[key] as OrderedDictionary;
    }

    private static string ReadString(OrderedDictionary? dict, string key, string fallback)
    {
        if (dict == null || !dict.Contains(key))
        {
            return fallback;
        }

        return dict[key]?.ToString() ?? fallback;
    }

    private static int ReadInt(OrderedDictionary? dict, string key, int fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        try
        {
            return Convert.ToInt32(dict[key], CultureInfo.InvariantCulture);
        }
        catch
        {
            return fallback;
        }
    }

    private static long ReadLong(OrderedDictionary? dict, string key, long fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        try
        {
            return Convert.ToInt64(dict[key], CultureInfo.InvariantCulture);
        }
        catch
        {
            return fallback;
        }
    }

    private static float ReadFloat(OrderedDictionary? dict, string key, float fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        try
        {
            float val = Convert.ToSingle(dict[key], CultureInfo.InvariantCulture);
            return float.IsNaN(val) || float.IsInfinity(val) ? fallback : val;
        }
        catch
        {
            return fallback;
        }
    }

    private static bool ReadBool(OrderedDictionary? dict, string key, bool fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        var raw = dict[key];
        if (raw is bool b)
        {
            return b;
        }

        try
        {
            return Convert.ToInt32(raw, CultureInfo.InvariantCulture) != 0;
        }
        catch
        {
            return fallback;
        }
    }

    private static Vector2 ReadVector2(OrderedDictionary? dict, string key, Vector2 fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        if (dict[key] is Vector2 v2)
        {
            return v2;
        }

        if (dict[key] is OrderedDictionary nested)
        {
            float x = ReadFloat(nested, "x", ReadFloat(nested, "X", fallback.X));
            float y = ReadFloat(nested, "y", ReadFloat(nested, "Y", fallback.Y));
            return new Vector2(x, y);
        }

        return fallback;
    }

    private static Color ReadColor(OrderedDictionary? dict, string key, Color fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        if (dict[key] is Color c)
        {
            return c;
        }

        if (dict[key] is OrderedDictionary nested)
        {
            float r = ReadFloat(nested, "r", ReadFloat(nested, "R", fallback.R));
            float g = ReadFloat(nested, "g", ReadFloat(nested, "G", fallback.G));
            float b = ReadFloat(nested, "b", ReadFloat(nested, "B", fallback.B));
            float a = ReadFloat(nested, "a", ReadFloat(nested, "A", fallback.A));
            return new Color(r, g, b, a);
        }

        return fallback;
    }

    private static Color ReadColor32(OrderedDictionary? dict, string key, Color fallback)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return fallback;
        }

        uint rgba;
        if (dict[key] is OrderedDictionary nested && nested.Contains("rgba") && nested["rgba"] != null)
        {
            rgba = Convert.ToUInt32(nested["rgba"], CultureInfo.InvariantCulture);
        }
        else
        {
            try
            {
                rgba = Convert.ToUInt32(dict[key], CultureInfo.InvariantCulture);
            }
            catch
            {
                return fallback;
            }
        }

        float r = (rgba & 0xFF) / 255f;
        float g = ((rgba >> 8) & 0xFF) / 255f;
        float b = ((rgba >> 16) & 0xFF) / 255f;
        float a = ((rgba >> 24) & 0xFF) / 255f;
        return new Color(r, g, b, a);
    }

    private static (long PathId, string? Name) ReadAssetPPtr(SerializedFile? sourceFile, OrderedDictionary? dict, string key)
    {
        if (dict == null || !dict.Contains(key) || dict[key] == null)
        {
            return (0L, null);
        }

        if (dict[key] is OrderedDictionary pptr)
        {
            int fileId = ReadInt(pptr, "m_FileID", 0);
            long pathId = ReadLong(pptr, "m_PathID", 0L);
            string? explicitName = pptr.Contains("m_Name") ? pptr["m_Name"]?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(explicitName))
            {
                return (pathId, explicitName);
            }

            if (pathId != 0L && fileId == 0 && sourceFile?.ObjectsDic != null &&
                sourceFile.ObjectsDic.TryGetValue(pathId, out var target) && target != null)
            {
                if (target is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name))
                {
                    return (pathId, named.m_Name);
                }
            }

            return (pathId, null);
        }

        return (0L, null);
    }

    private static string MapTmpAlignmentCode(int code)
    {
        return code switch
        {
            257 => "TopLeft",
            258 => "Top",
            260 => "TopRight",
            264 => "TopJustified",
            513 => "Left",
            514 => "Center",
            516 => "Right",
            520 => "Justified",
            1025 => "BottomLeft",
            1026 => "Bottom",
            1028 => "BottomRight",
            2049 => "BaselineLeft",
            2050 => "Baseline",
            2052 => "BaselineRight",
            4097 => "MidlineLeft",
            4098 => "Midline",
            4100 => "MidlineRight",
            _ => $"Custom({code.ToString(CultureInfo.InvariantCulture)})"
        };
    }

    private static int MapAlignmentNameToTmpCode(string? alignment)
    {
        return alignment switch
        {
            "TopLeft" => 257,
            "Top" => 258,
            "TopRight" => 260,
            "TopJustified" => 264,
            "Left" => 513,
            "Center" => 514,
            "Right" => 516,
            "Justified" => 520,
            "BottomLeft" => 1025,
            "Bottom" => 1026,
            "BottomRight" => 1028,
            "BaselineLeft" => 2049,
            "Baseline" => 2050,
            "BaselineRight" => 2052,
            "MidlineLeft" => 4097,
            "Midline" => 4098,
            "MidlineRight" => 4100,
            _ => 257
        };
    }

    private static string MapLegacyAlignmentCode(int code)
    {
        return code switch
        {
            0 => "TopLeft",
            1 => "Top",
            2 => "TopRight",
            3 => "Left",
            4 => "Center",
            5 => "Right",
            6 => "BottomLeft",
            7 => "Bottom",
            8 => "BottomRight",
            _ => "TopLeft"
        };
    }

    private static string MapTmpOverflowCode(int code)
    {
        return code switch
        {
            0 => "Overflow",
            1 => "Ellipsis",
            2 => "Masking",
            3 => "Truncate",
            4 => "ScrollRect",
            5 => "Page",
            6 => "Linked",
            _ => "Overflow"
        };
    }

    private static int MapOverflowNameToTmpCode(string? overflow)
    {
        return overflow switch
        {
            "Overflow" => 0,
            "Ellipsis" => 1,
            "Masking" => 2,
            "Truncate" => 3,
            "ScrollRect" => 4,
            "Page" => 5,
            "Linked" => 6,
            _ => 0
        };
    }

    private static string FormatFloat(float value, float fallback = 0f)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            value = fallback;
        }

        if (value == 0f)
        {
            value = 0f;
        }

        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string FormatYamlScalarString(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsQuote = value.StartsWith(' ') || value.EndsWith(' ') ||
                          value.Contains('\n') || value.Contains('\r') ||
                          value.Contains(':') || value.Contains('#') ||
                          value.Contains('"') || value.Contains('\'') ||
                          value.Contains('{') || value.Contains('}') ||
                          value.Contains('[') || value.Contains(']');

        if (!needsQuote)
        {
            return value;
        }

        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

        return $"\"{escaped}\"";
    }
}
