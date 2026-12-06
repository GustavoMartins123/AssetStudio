#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityUiReconstructionAndPreviewTests
{
    [Fact]
    public void ComputeLayoutRects_ResolvesStretchedCornerPivotsAndNestedScaleWithScreenSize()
    {
        var canvasNode = new UiHierarchyNode
        {
            Name = "HudCanvas",
            GameObjectPathId = 100,
            DeterministicFileId = UnityUiReconstructionService.ComputeDeterministicFileId("ui-go", "CAB-ui", 100, "HudCanvas"),
            CanvasSettings = new UiCanvasSettings
            {
                RenderMode = UiCanvasRenderMode.ScreenSpaceOverlay,
                ScaleMode = UiScaleMode.ScaleWithScreenSize,
                ReferenceResolutionX = 1920f,
                ReferenceResolutionY = 1080f,
                MatchWidthOrHeight = 0.5f,
                SortOrder = 10
            },
            RectTransform = new UiRectTransformData
            {
                AnchorMin = Vector2.Zero,
                AnchorMax = new Vector2(1f, 1f),
                SizeDelta = Vector2.Zero,
                Pivot = new Vector2(0.5f, 0.5f)
            }
        };

        // Stretched full-screen panel with 40px horizontal margin and 20px vertical margin in 1920x1080 canvas space
        var safePanel = new UiHierarchyNode
        {
            Name = "SafePanel",
            GameObjectPathId = 101,
            RectTransform = new UiRectTransformData
            {
                AnchorMin = Vector2.Zero,
                AnchorMax = new Vector2(1f, 1f),
                AnchoredPosition = Vector2.Zero,
                SizeDelta = new Vector2(-80f, -40f),
                Pivot = new Vector2(0.5f, 0.5f)
            }
        };

        // Top-left corner anchored button with top-left pivot (0, 1)
        var topLeftButton = new UiHierarchyNode
        {
            Name = "MenuButton",
            GameObjectPathId = 102,
            RectTransform = new UiRectTransformData
            {
                AnchorMin = new Vector2(0f, 1f),
                AnchorMax = new Vector2(0f, 1f),
                AnchoredPosition = new Vector2(30f, -20f),
                SizeDelta = new Vector2(200f, 60f),
                Pivot = new Vector2(0f, 1f)
            }
        };

        // Non-center pivot (0.25, 0.75) anchored to center of SafePanel
        var badge = new UiHierarchyNode
        {
            Name = "StatusBadge",
            GameObjectPathId = 103,
            RectTransform = new UiRectTransformData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                AnchoredPosition = new Vector2(10f, -20f),
                SizeDelta = new Vector2(100f, 80f),
                Pivot = new Vector2(0.25f, 0.75f)
            }
        };

        // Child inside badge scaled 2x around center pivot
        var badgeLabel = new UiHierarchyNode
        {
            Name = "BadgeLabel",
            GameObjectPathId = 104,
            RectTransform = new UiRectTransformData
            {
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                AnchoredPosition = Vector2.Zero,
                SizeDelta = new Vector2(40f, 20f),
                Pivot = new Vector2(0.5f, 0.5f),
                LocalScale = new Vector2(2f, 2f)
            },
            TextData = new UiTextMeshProData
            {
                Text = "READY",
                FontSize = 24f,
                IsTextMeshPro = true
            }
        };

        badge.Children.Add(badgeLabel);
        safePanel.Children.Add(topLeftButton);
        safePanel.Children.Add(badge);
        canvasNode.Children.Add(safePanel);

        var doc = new UiCanvasDocument
        {
            RootName = "HudCanvas",
            CanvasSettings = canvasNode.CanvasSettings,
            PreviewViewportWidth = 960f,
            PreviewViewportHeight = 540f,
            RootNodes = new List<UiHierarchyNode> { canvasNode }
        };

        UnityUiReconstructionService.ComputeLayoutRects(doc);

        Assert.Equal(5, doc.TotalNodeCount);
        Assert.Equal(1, doc.TextMeshProCount);

        // ScaleFactor = 0.5 (960x540 preview of 1920x1080 reference)
        AssertRectEqual(0f, 0f, 960f, 540f, canvasNode.RectTransform.ComputedScreenRect);

        // SafePanel in canvas units: left=40, bottom=20, w=1840, h=1040 -> top=1060 -> screenY = (1080-1060)*0.5 = 10
        AssertRectEqual(20f, 10f, 920f, 520f, safePanel.RectTransform.ComputedScreenRect);

        // MenuButton in canvas units: anchor=(40, 1060), pivot=(70, 1040), left=70, bottom=980, top=1040
        // Screen: x=35, y=(1080-1040)*0.5=20, w=100, h=30
        AssertRectEqual(35f, 20f, 100f, 30f, topLeftButton.RectTransform.ComputedScreenRect);

        // StatusBadge in canvas units: parent center=(40+920, 20+520)=(960, 540), pivot=(970, 520)
        // left = 970 - 100*0.25 = 945, bottom = 520 - 80*0.75 = 460, top = 540
        // Screen: x=472.5, y=(1080-540)*0.5=270, w=50, h=40
        AssertRectEqual(472.5f, 270f, 50f, 40f, badge.RectTransform.ComputedScreenRect);

        // BadgeLabel in canvas units: parent center=(945+50, 460+40)=(995, 500), scaled w=80, h=40
        // left=955, bottom=480, top=520 -> Screen: x=477.5, y=(1080-520)*0.5=280, w=40, h=20
        AssertRectEqual(477.5f, 280f, 40f, 20f, badgeLabel.RectTransform.ComputedScreenRect);
    }

    [Fact]
    public void ExtractCanvasDocument_ExtractsCanvasScalerTextMeshProAndImageAndGeneratesDeterministicYamlAndJson()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-ui-scene", "2022.3.40f1");

        // Scripts
        var scalerScript = CreateSyntheticMonoScript(sf, 10, "UnityEngine.UI", "CanvasScaler", "UnityEngine.UI.dll");
        var imageScript = CreateSyntheticMonoScript(sf, 11, "UnityEngine.UI", "Image", "UnityEngine.UI.dll");
        var tmpScript = CreateSyntheticMonoScript(sf, 12, "TMPro", "TextMeshProUGUI", "Unity.TextMeshPro.dll");
        var buttonScript = CreateSyntheticMonoScript(sf, 13, "UnityEngine.UI", "Button", "UnityEngine.UI.dll");

        // Referenced assets
        var bgSprite = CreateSyntheticObject<Sprite>(sf, 500, ClassIDType.Sprite);
        bgSprite.m_Name = "PanelBackgroundSprite";
        var tmpFont = CreateSyntheticObject<NamedObject>(sf, 501, ClassIDType.MonoBehaviour);
        tmpFont.m_Name = "LiberationSans SDF";

        // Root Canvas GameObject
        var canvasGo = CreateSyntheticGameObject(sf, 1000, "MainMenuCanvas", isActive: true);
        var canvasRt = CreateSyntheticRectTransform(
            sf, 1001, canvasGo, father: null,
            anchorMin: Vector2.Zero, anchorMax: Vector2.Zero,
            anchoredPos: Vector2.Zero, sizeDelta: new Vector2(1920f, 1080f),
            pivot: new Vector2(0.5f, 0.5f));
        var canvasComp = CreateSyntheticComponent(sf, 1002, ClassIDType.Canvas, canvasGo);
        var scalerMb = CreateSyntheticMonoBehaviour(sf, 1003, canvasGo, scalerScript);

        // Child Image + Button
        var panelGo = CreateSyntheticGameObject(sf, 2000, "StartButton", isActive: true);
        var panelRt = CreateSyntheticRectTransform(
            sf, 2001, panelGo, father: canvasRt,
            anchorMin: new Vector2(0.5f, 0.5f), anchorMax: new Vector2(0.5f, 0.5f),
            anchoredPos: new Vector2(0f, -100f), sizeDelta: new Vector2(320f, 80f),
            pivot: new Vector2(0.5f, 0.5f));
        var panelCr = CreateSyntheticComponent(sf, 2002, ClassIDType.CanvasRenderer, panelGo);
        var panelImg = CreateSyntheticMonoBehaviour(sf, 2003, panelGo, imageScript);
        var panelBtn = CreateSyntheticMonoBehaviour(sf, 2004, panelGo, buttonScript);

        // Grandchild TextMeshProUGUI
        var titleGo = CreateSyntheticGameObject(sf, 3000, "StartLabel", isActive: true);
        var titleRt = CreateSyntheticRectTransform(
            sf, 3001, titleGo, father: panelRt,
            anchorMin: Vector2.Zero, anchorMax: new Vector2(1f, 1f),
            anchoredPos: Vector2.Zero, sizeDelta: Vector2.Zero,
            pivot: new Vector2(0.5f, 0.5f));
        var titleCr = CreateSyntheticComponent(sf, 3002, ClassIDType.CanvasRenderer, titleGo);
        var titleTmp = CreateSyntheticMonoBehaviour(sf, 3003, titleGo, tmpScript);

        // Link hierarchy
        canvasRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, panelRt.m_PathID) };
        panelRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, titleRt.m_PathID) };
        canvasGo.m_Transform = canvasRt;
        panelGo.m_Transform = panelRt;
        titleGo.m_Transform = titleRt;

        AttachComponents(canvasGo, canvasRt, canvasComp, scalerMb);
        AttachComponents(panelGo, panelRt, panelCr, panelImg, panelBtn);
        AttachComponents(titleGo, titleRt, titleCr, titleTmp);

        var fieldMap = new Dictionary<long, OrderedDictionary>
        {
            [canvasComp.m_PathID] = new OrderedDictionary
            {
                ["m_RenderMode"] = 0,
                ["m_SortingOrder"] = 5,
                ["m_PixelPerfect"] = true
            },
            [scalerMb.m_PathID] = new OrderedDictionary
            {
                ["m_UiScaleMode"] = 1,
                ["m_ReferenceResolution"] = new OrderedDictionary { ["x"] = 1920f, ["y"] = 1080f },
                ["m_ScaleFactor"] = 1f,
                ["m_MatchWidthOrHeight"] = 0.5f
            },
            [panelImg.m_PathID] = new OrderedDictionary
            {
                ["m_Color"] = new OrderedDictionary { ["r"] = 0.2f, ["g"] = 0.4f, ["b"] = 0.8f, ["a"] = 1f },
                ["m_Sprite"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = bgSprite.m_PathID },
                ["m_RaycastTarget"] = true,
                ["m_PreserveAspect"] = true
            },
            [titleTmp.m_PathID] = new OrderedDictionary
            {
                ["m_text"] = "<b>Play</b> Now: Ready!",
                ["m_fontSize"] = 42f,
                ["m_fontColor"] = new OrderedDictionary { ["r"] = 1f, ["g"] = 0.95f, ["b"] = 0.2f, ["a"] = 1f },
                ["m_textAlignment"] = 514, // Center
                ["m_enableWordWrapping"] = false,
                ["m_isRichText"] = true,
                ["m_overflowMode"] = 1, // Ellipsis
                ["m_RaycastTarget"] = false,
                ["m_fontAsset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = tmpFont.m_PathID }
            }
        };

        var service = new UnityUiReconstructionService();
        var doc1 = service.ExtractCanvasDocument(
            canvasGo,
            previewViewportWidth: 1920f,
            previewViewportHeight: 1080f,
            fieldProvider: obj => fieldMap.TryGetValue(obj.m_PathID, out var d) ? d : null);

        var doc2 = service.ExtractCanvasDocument(
            canvasGo,
            previewViewportWidth: 1920f,
            previewViewportHeight: 1080f,
            fieldProvider: obj => fieldMap.TryGetValue(obj.m_PathID, out var d) ? d : null);

        Assert.Equal(1, doc1.SchemaVersion);
        Assert.Equal("MainMenuCanvas", doc1.RootName);
        Assert.Equal(3, doc1.TotalNodeCount);
        Assert.Equal(1, doc1.TextMeshProCount);
        Assert.Equal(UiCanvasRenderMode.ScreenSpaceOverlay, doc1.CanvasSettings.RenderMode);
        Assert.Equal(UiScaleMode.ScaleWithScreenSize, doc1.CanvasSettings.ScaleMode);
        Assert.Equal(5, doc1.CanvasSettings.SortOrder);
        Assert.True(doc1.CanvasSettings.PixelPerfect);

        var panelNode = Assert.Single(doc1.RootNodes[0].Children);
        Assert.NotNull(panelNode.GraphicData);
        Assert.Equal(UiGraphicKind.Image, panelNode.GraphicData!.GraphicKind);
        Assert.Equal("PanelBackgroundSprite", panelNode.GraphicData.SpriteName);
        Assert.Equal(bgSprite.m_PathID, panelNode.GraphicData.SpritePathId);
        Assert.True(panelNode.GraphicData.PreserveAspect);
        Assert.True(panelNode.HasButton);
        // Center of 1920x1080 is (960, 540); anchoredPos=(0, -100) -> center bottom-up Y=440 -> top=480 -> screenY=1080-480=600
        AssertRectEqual(800f, 600f, 320f, 80f, panelNode.RectTransform.ComputedScreenRect);

        var labelNode = Assert.Single(panelNode.Children);
        Assert.NotNull(labelNode.TextData);
        Assert.True(labelNode.TextData!.IsTextMeshPro);
        Assert.Equal("<b>Play</b> Now: Ready!", labelNode.TextData.Text);
        Assert.Equal(42f, labelNode.TextData.FontSize);
        Assert.Equal("Center", labelNode.TextData.Alignment);
        Assert.False(labelNode.TextData.EnableWordWrapping);
        Assert.True(labelNode.TextData.RichText);
        Assert.Equal("Ellipsis", labelNode.TextData.OverflowMode);
        Assert.Equal("LiberationSans SDF", labelNode.TextData.FontAssetName);
        Assert.Equal(tmpFont.m_PathID, labelNode.TextData.FontAssetPathId);
        AssertRectEqual(800f, 600f, 320f, 80f, labelNode.RectTransform.ComputedScreenRect);

        // Deterministic JSON verification
        var json1 = doc1.ToDeterministicJson();
        var json2 = doc2.ToDeterministicJson();
        Assert.Equal(json1, json2);
        using (var parsed = JsonDocument.Parse(json1))
        {
            Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("MainMenuCanvas", parsed.RootElement.GetProperty("rootName").GetString());
            Assert.Equal("scaleWithScreenSize", parsed.RootElement.GetProperty("canvasSettings").GetProperty("scaleMode").GetString());
        }

        // Deterministic Unity YAML verification (classIDs 1, 224, 223, 222, 114)
        var yaml1 = UnityUiReconstructionService.BuildUnityYaml(doc1);
        var yaml2 = UnityUiReconstructionService.BuildUnityYaml(doc2);
        Assert.Equal(yaml1, yaml2);
        Assert.Contains("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n", yaml1, StringComparison.Ordinal);
        Assert.Contains("--- !u!1 &", yaml1, StringComparison.Ordinal);
        Assert.Contains("--- !u!224 &", yaml1, StringComparison.Ordinal);
        Assert.Contains("--- !u!223 &", yaml1, StringComparison.Ordinal);
        Assert.Contains("--- !u!222 &", yaml1, StringComparison.Ordinal);
        Assert.Contains("--- !u!114 &", yaml1, StringComparison.Ordinal);

        var expectedTmpGuid = UnityProjectGuidUtility.ComputeScriptGuid("Unity.TextMeshPro", "TMPro", "TextMeshProUGUI");
        Assert.Contains($"m_Script: {{fileID: 11500000, guid: {expectedTmpGuid}, type: 3}}", yaml1, StringComparison.Ordinal);
        Assert.Contains("m_text: \"<b>Play</b> Now: Ready!\"", yaml1, StringComparison.Ordinal);
        Assert.Contains("m_fontSize: 42", yaml1, StringComparison.Ordinal);
        Assert.Contains("m_textAlignment: 514", yaml1, StringComparison.Ordinal);
        Assert.Contains("m_overflowMode: 1", yaml1, StringComparison.Ordinal);
        Assert.Contains("m_SortingOrder: 5", yaml1, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractAllCanvasDocuments_SkipsNestedCanvasAsSeparateRoot()
    {
        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-nested-canvas", "2022.3.40f1");

        var rootGo = CreateSyntheticGameObject(sf, 1, "RootCanvas", true);
        var rootRt = CreateSyntheticRectTransform(sf, 2, rootGo, null, Vector2.Zero, new Vector2(1f, 1f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var rootCanvas = CreateSyntheticComponent(sf, 3, ClassIDType.Canvas, rootGo);

        var childGo = CreateSyntheticGameObject(sf, 10, "SubCanvas", true);
        var childRt = CreateSyntheticRectTransform(sf, 11, childGo, rootRt, Vector2.Zero, new Vector2(1f, 1f), Vector2.Zero, Vector2.Zero, new Vector2(0.5f, 0.5f));
        var childCanvas = CreateSyntheticComponent(sf, 12, ClassIDType.Canvas, childGo);

        rootRt.m_Children = new[] { CreatePPtr<Transform>(sf, 0, childRt.m_PathID) };
        rootGo.m_Transform = rootRt;
        childGo.m_Transform = childRt;
        AttachComponents(rootGo, rootRt, rootCanvas);
        AttachComponents(childGo, childRt, childCanvas);

        var service = new UnityUiReconstructionService();
        var docs = service.ExtractAllCanvasDocuments(new[] { childGo, rootGo });

        var onlyDoc = Assert.Single(docs);
        Assert.Equal("RootCanvas", onlyDoc.RootName);
        Assert.Equal(2, onlyDoc.TotalNodeCount);
        Assert.Single(onlyDoc.RootNodes[0].Children);
        Assert.Equal("SubCanvas", onlyDoc.RootNodes[0].Children[0].Name);
    }

    [Fact]
    public void RealUnityFixtureInspection_ExtractsWithoutErrorAndProducesDeterministicOutput()
    {
        var repoRoot = FindRepoRoot();
        var fixtureCandidates = new[]
        {
            Path.Combine(repoRoot, "AssetStudio.Tests", "Fixtures", "Unity", "2022.3", "fixture", "StandaloneWindows64", "lz4", "fixture"),
            Path.Combine(repoRoot, "AssetStudio.Tests", "Fixtures", "Unity", "2022.3", "player-mono", "sharedassets0.assets")
        };

        var existingFixtures = fixtureCandidates.Where(File.Exists).ToArray();
        if (existingFixtures.Length == 0)
        {
            return;
        }

        using var am = new AssetsManager();
        am.LoadFiles(existingFixtures);

        var allGameObjects = am.assetsFileList
            .SelectMany(f => f.Objects)
            .OfType<GameObject>()
            .ToList();

        Assert.NotEmpty(allGameObjects);

        var service = new UnityUiReconstructionService();
        var canvasDocs = service.ExtractAllCanvasDocuments(allGameObjects, 1920f, 1080f);

        foreach (var doc in canvasDocs)
        {
            var jsonA = doc.ToDeterministicJson();
            var jsonB = doc.ToDeterministicJson();
            Assert.Equal(jsonA, jsonB);

            var yamlA = UnityUiReconstructionService.BuildUnityYaml(doc);
            var yamlB = UnityUiReconstructionService.BuildUnityYaml(doc);
            Assert.Equal(yamlA, yamlB);
        }

        // Also validate fallback extraction on a real loaded GameObject from the fixture
        var sampleGo = allGameObjects.OrderBy(g => g.m_PathID).First();
        var sampleDoc = service.ExtractCanvasDocument(sampleGo, 1280f, 720f);
        Assert.Equal(1, sampleDoc.SchemaVersion);
        Assert.True(sampleDoc.TotalNodeCount >= 1);
        Assert.Equal(sampleDoc.ToDeterministicJson(), sampleDoc.ToDeterministicJson());
        Assert.Contains("--- !u!224 &", UnityUiReconstructionService.BuildUnityYaml(sampleDoc), StringComparison.Ordinal);
    }

    private static void AssertRectEqual(float expectedX, float expectedY, float expectedW, float expectedH, UiRect actual)
    {
        Assert.Equal(expectedX, actual.X, precision: 2);
        Assert.Equal(expectedY, actual.Y, precision: 2);
        Assert.Equal(expectedW, actual.Width, precision: 2);
        Assert.Equal(expectedH, actual.Height, precision: 2);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = fileName;
        sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>()));
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        lock (am.loadLock)
        {
            am.assetsFileList.Add(sf);
        }
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType type) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        obj.platform = BuildTarget.StandaloneWindows64;
        sf.AddObject(obj);
        sf.ObjectInfoDic[pathId] = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
        return obj;
    }

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
        => new(fileId, pathId, sf);

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive)
    {
        var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = 5;
        go.m_Components = Array.Empty<PPtr<Component>>();
        return go;
    }

    private static RectTransform CreateSyntheticRectTransform(
        SerializedFile sf,
        long pathId,
        GameObject go,
        Transform? father,
        Vector2 anchorMin,
        Vector2 anchorMax,
        Vector2 anchoredPos,
        Vector2 sizeDelta,
        Vector2 pivot)
    {
        var rt = CreateSyntheticObject<RectTransform>(sf, pathId, ClassIDType.RectTransform);
        rt.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        rt.m_LocalPosition = Vector3.Zero;
        rt.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        rt.m_LocalScale = Vector3.One;
        rt.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
        rt.m_Children = Array.Empty<PPtr<Transform>>();
        rt.m_AnchorMin = anchorMin;
        rt.m_AnchorMax = anchorMax;
        rt.m_AnchoredPosition = anchoredPos;
        rt.m_SizeDelta = sizeDelta;
        rt.m_Pivot = pivot;
        return rt;
    }

    private static AssetStudio.Object CreateSyntheticComponent(SerializedFile sf, long pathId, ClassIDType classId, GameObject go)
    {
        return CreateSyntheticObject<AssetStudio.Object>(sf, pathId, classId);
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string ns, string className, string assemblyName)
    {
        var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_Name = className;
        ms.m_Namespace = ns;
        ms.m_ClassName = className;
        ms.m_AssemblyName = assemblyName;
        return ms;
    }

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject go, MonoScript script)
    {
        var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mb.m_Enabled = 1;
        mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
        mb.m_Name = string.Empty;
        return mb;
    }

    private static void AttachComponents(GameObject go, params AssetStudio.Object[] components)
    {
        go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
    }
}
