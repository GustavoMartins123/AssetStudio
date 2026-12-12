#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

public sealed class BlendShapesAndVisualReferencesTests
{
    [Fact]
    public void InteractiveBlendShapeSession_EvaluatesSingleAndMultiFrameWeightsAndResetsCleanly()
    {
        var sf = CreateSerializedFile("morph_single.assets");
        var mesh = CreateMorphTriangleMesh(sf, pathId: 100, name: "CharacterFace");
        var part = new UnifiedMeshPartInput
        {
            Mesh = mesh,
            WorldMatrix = System.Numerics.Matrix4x4.Identity,
            Name = "CharacterFace",
            SourceFileName = sf.fileName,
            InitialBlendShapeWeights = new[] { 25f, 0f }
        };
        var parts = new[] { part };
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(parts, "CharacterFace");

        var session = MeshPreviewBlendShapeSession.TryCreate(snapshot, parts);
        Assert.NotNull(session);
        Assert.True(session!.HasBlendShapes);
        Assert.Equal(2, session.Channels.Count);
        Assert.Equal("Smile", session.Channels[0].ChannelName);
        Assert.Equal("Blink", session.Channels[1].ChannelName);
        Assert.Equal(25f, session.GetWeight(0), 3);
        Assert.True(session.HasAnyNonZeroWeight);

        // Initial weight 25% of Smile (+2 on Y at 100%) => +0.5 on vertex 0 Y.
        var initialFrame = session.EvaluateFrame();
        var meshFrame0 = Assert.Single(initialFrame.Meshes).Value;
        Assert.NotNull(meshFrame0.UnityPositions);
        Assert.Equal(0.5f, meshFrame0.UnityPositions![1], 3);
        Assert.Equal(0.5f, meshFrame0.Vertices[1], 3);

        // Scrub Smile to 100% and Blink to 50% (Blink has 2 keyframes: 50 -> +0.2 Z, 100 -> +1.0 Z).
        Assert.True(session.SetWeight(0, 100f));
        Assert.True(session.SetWeight(1, 50f));
        var scrubbedFrame = session.EvaluateFrame();
        var meshFrame1 = Assert.Single(scrubbedFrame.Meshes).Value;
        Assert.Equal(2.0f, meshFrame1.UnityPositions![1], 3);
        Assert.Equal(0.2f, meshFrame1.UnityPositions![2], 3);

        // Scrub Blink to 75% => halfway between 50 (+0.2 Z) and 100 (+1.0 Z) = +0.6 Z.
        Assert.True(session.SetWeight(1, 75f));
        var midFrame = session.EvaluateFrame();
        Assert.Equal(0.6f, Assert.Single(midFrame.Meshes).Value.UnityPositions![2], 3);

        // ResetAll clears all weights to 0.
        Assert.True(session.ResetAll());
        Assert.False(session.HasAnyNonZeroWeight);
        var restFrame = session.EvaluateFrame();
        Assert.Equal(0.0f, Assert.Single(restFrame.Meshes).Value.UnityPositions![1], 3);
        Assert.Equal(0.0f, Assert.Single(restFrame.Meshes).Value.UnityPositions![2], 3);
    }

    [Fact]
    public void InteractiveBlendShapeSession_SupportsMultiPartModelGroupWithPrefixedChannelNames()
    {
        var sf = CreateSerializedFile("morph_group.assets");
        var headMesh = CreateMorphTriangleMesh(sf, pathId: 201, name: "Head");
        var bodyMesh = CreateMorphTriangleMesh(sf, pathId: 202, name: "Body");
        var parts = new[]
        {
            new UnifiedMeshPartInput { Mesh = headMesh, Name = "Head", SourceFileName = sf.fileName },
            new UnifiedMeshPartInput { Mesh = bodyMesh, Name = "Body", SourceFileName = sf.fileName }
        };
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(parts, "HeroGroup");

        var session = MeshPreviewBlendShapeSession.TryCreate(snapshot, parts);
        Assert.NotNull(session);
        Assert.Equal(4, session!.Channels.Count);
        Assert.True(session.Channels[0].PrefixMeshName);
        Assert.Equal("Head", session.Channels[0].MeshName);
        Assert.Equal("Body", session.Channels[2].MeshName);

        // Modify only Body channel 0 ("Smile") => Head stays at rest while Body deforms.
        Assert.True(session.SetWeight(2, 100f));
        var frame = session.EvaluateFrame();
        Assert.Equal(2, frame.Meshes.Count);
        Assert.Equal(0f, frame.Meshes[0].UnityPositions![1], 3);
        Assert.Equal(2f, frame.Meshes[1].UnityPositions![1], 3);
    }

    [Fact]
    public void Scene3DBlendShapes_ExtractFromClip_AnimatesStandaloneAvatarMeshWithFloatCurves()
    {
        var sf = CreateSerializedFile("morph_clip.assets");
        var mesh = CreateMorphTriangleMesh(sf, pathId: 300, name: "FaceMesh");

        var clip = CreateUninitialized<AnimationClip>();
        clip.assetsFile = sf;
        clip.m_PathID = 301;
        clip.m_Name = "FacialSmile";
        clip.m_SampleRate = 10f;
        clip.m_FloatCurves = new[]
        {
            CreateBlendShapeFloatCurve("Character/Head", "Smile", (0f, 0f), (1f, 100f))
        };

        // Even without matching renderer path, standalone ExtractFromClip matches by blendShape channel name.
        var blendShapes = Scene3DBlendShapes.ExtractFromClip(mesh, clip);
        Assert.NotNull(blendShapes);
        Assert.True(blendShapes!.HasAnimatedWeights);
        Assert.Equal(1f, blendShapes.EndTime, 3);

        // Prepare animated avatar GL data with pure blendShape animation (no bone skinning required).
        int frameCount = 11; // 0.0s .. 1.0s at 10 fps
        var boneFrames = new global::OpenTK.Mathematics.Vector3[frameCount][];
        var boneMats = new global::OpenTK.Mathematics.Matrix4[frameCount][];
        for (int f = 0; f < frameCount; f++)
        {
            boneFrames[f] = new[] { global::OpenTK.Mathematics.Vector3.Zero };
            boneMats[f] = new[] { global::OpenTK.Mathematics.Matrix4.Identity };
        }

        var glData = MeshPreviewControl.PrepareAnimatedAvatarGLData(
            mesh,
            boneFrames,
            boneMats,
            parentIndices: new[] { -1 },
            fps: 10f,
            boneNames: new[] { "Root" },
            densityPercent: 100f,
            boneScale: 1f,
            blendShapes: blendShapes);

        Assert.NotNull(glData);
        Assert.NotNull(glData!.AnimatedMeshVertices);
        Assert.Equal(frameCount, glData.AnimatedMeshVertices!.Length);
        // Frame 0 (t=0s): weight=0% -> Y=0; Frame 5 (t=0.5s): weight=50% -> Y=1.0; Frame 10 (t=1.0s): weight=100% -> Y=2.0
        Assert.Equal(0f, glData.AnimatedMeshVertices[0][0].Y, 3);
        Assert.Equal(1f, glData.AnimatedMeshVertices[5][0].Y, 3);
        Assert.Equal(2f, glData.AnimatedMeshVertices[10][0].Y, 3);
    }

    [Fact]
    public void MeshPreviewViewModel_SyncsPlaybackSpeedOptionsAndFiltersBlendShapes()
    {
        var vm = new MeshPreviewViewModel();
        Assert.Equal(1.0, vm.PlaybackSpeed);
        Assert.Equal("1x", vm.SelectedPlaybackSpeedOption.Label);

        vm.SelectedPlaybackSpeedOption = vm.PlaybackSpeedOptions.First(o => Math.Abs(o.Speed - 0.5) < 1e-6);
        Assert.Equal(0.5, vm.PlaybackSpeed, 4);

        vm.PlaybackSpeed = 2.0;
        Assert.Equal("2x", vm.SelectedPlaybackSpeedOption.Label);

        var notifications = new List<(int Index, float Weight)>();
        vm.SetBlendShapes(new[]
        {
            new MeshBlendShapeChannelViewModel(0, "Head", "Eye_Blink_L", 0, 0, 100, true, (i, w) => notifications.Add((i, w))),
            new MeshBlendShapeChannelViewModel(1, "Head", "Mouth_Smile", 15, 0, 100, true, (i, w) => notifications.Add((i, w))),
            new MeshBlendShapeChannelViewModel(2, "Body", "Sleeve_Wide", 0, 0, 100, true, (i, w) => notifications.Add((i, w)))
        });

        Assert.True(vm.HasBlendShapes);
        Assert.Equal("BlendShapes (3)", vm.BlendShapesHeaderText);
        Assert.Equal(3, vm.FilteredBlendShapes.Count);

        vm.BlendShapeFilterText = "mouth";
        Assert.Single(vm.FilteredBlendShapes);
        Assert.Equal("Mouth_Smile", vm.FilteredBlendShapes[0].ChannelName);
        Assert.Equal("BlendShapes (1/3)", vm.BlendShapesHeaderText);

        vm.FilteredBlendShapes[0].Weight = 80.0;
        Assert.Single(notifications);
        Assert.Equal((1, 80f), notifications[0]);
        Assert.Equal("80%", vm.FilteredBlendShapes[0].FormattedWeightText);

        vm.ResetAllBlendShapeValuesSilently();
        Assert.Equal(0.0, vm.BlendShapes[1].Weight, 3);
        Assert.Single(notifications); // Silent reset does not double-fire per channel!
    }

    [Fact]
    public void VisualReferencesService_ResolvesTwoHopTexturesAndReverseOutfitDiscovery()
    {
        var sf = CreateSerializedFile("outfit_test.assets");

        // Build Texture2D <- Material <- SkinnedMeshRenderer -> Mesh + GameObject
        var albedoTex = CreateUninitialized<Texture2D>();
        albedoTex.assetsFile = sf;
        albedoTex.m_PathID = 1001;
        albedoTex.m_Name = "T_Dress_Albedo";
        albedoTex.m_Width = 1024;
        albedoTex.m_Height = 1024;
        albedoTex.type = ClassIDType.Texture2D;
        Register(sf, albedoTex);

        var paletteTex = CreateUninitialized<Texture2D>();
        paletteTex.assetsFile = sf;
        paletteTex.m_PathID = 1002;
        paletteTex.m_Name = "T_Dress_Palette";
        paletteTex.m_Width = 512;
        paletteTex.m_Height = 512;
        paletteTex.type = ClassIDType.Texture2D;
        Register(sf, paletteTex);

        var propMain = CreateUninitialized<SerializedProperty>();
        propMain.m_Name = "_mainTexture";
        propMain.m_Description = "MAIN ALBEDO";
        propMain.m_Type = SerializedPropertyType.Texture;

        var propPalette = CreateUninitialized<SerializedProperty>();
        propPalette.m_Name = "_paletteMap";
        propPalette.m_Description = "SECTION PALETTE";
        propPalette.m_Type = SerializedPropertyType.Texture;

        var propInfo = CreateUninitialized<SerializedProperties>();
        propInfo.m_Props = new[] { propMain, propPalette };

        var parsedForm = CreateUninitialized<SerializedShader>();
        parsedForm.m_Name = "Shader Graphs/OutfitShader";
        parsedForm.m_PropInfo = propInfo;

        var shader = CreateUninitialized<Shader>();
        shader.assetsFile = sf;
        shader.m_PathID = 1003;
        shader.m_Name = "Shader Graphs/OutfitShader";
        shader.type = ClassIDType.Shader;
        shader.m_ParsedForm = parsedForm;
        Register(sf, shader);

        var texEnvMain = CreateUninitialized<UnityTexEnv>();
        texEnvMain.m_Texture = new PPtr<Texture>(0, albedoTex.m_PathID, sf);
        var texEnvPalette = CreateUninitialized<UnityTexEnv>();
        texEnvPalette.m_Texture = new PPtr<Texture>(0, paletteTex.m_PathID, sf);

        var propSheet = CreateUninitialized<UnityPropertySheet>();
        propSheet.m_TexEnvs = new[]
        {
            new KeyValuePair<string, UnityTexEnv>("_mainTexture", texEnvMain),
            new KeyValuePair<string, UnityTexEnv>("_paletteMap", texEnvPalette)
        };

        var material = CreateUninitialized<Material>();
        material.assetsFile = sf;
        material.m_PathID = 1004;
        material.m_Name = "M_SummerDress";
        material.type = ClassIDType.Material;
        material.m_Shader = new PPtr<Shader>(0, shader.m_PathID, sf);
        material.m_SavedProperties = propSheet;
        Register(sf, material);

        var mesh = CreateMorphTriangleMesh(sf, pathId: 1005, name: "Dress_Summer_Mesh");

        var go = CreateUninitialized<GameObject>();
        go.assetsFile = sf;
        go.m_PathID = 1006;
        go.m_Name = "Outfit_SummerDress";
        go.type = ClassIDType.GameObject;
        Register(sf, go);

        var smr = CreateUninitialized<SkinnedMeshRenderer>();
        smr.assetsFile = sf;
        smr.m_PathID = 1007;
        smr.type = ClassIDType.SkinnedMeshRenderer;
        smr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        smr.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        smr.m_Materials = new[] { new PPtr<Material>(0, material.m_PathID, sf) };
        Register(sf, smr);
        go.m_Components = new[] { new PPtr<Component>(0, smr.m_PathID, sf) };

        var context = new AssetReferencesQueryContext { LoadedFiles = new[] { sf } };

        // 1) Selecting Mesh -> 2-hop outgoing finds both Texture2D cards with Shader Graph Blackboard slot labels!
        var meshItem = new AssetItem(mesh);
        var meshBaseRefs = AssetReferencesService.BuildReferences(meshItem, mesh, context);
        var meshVisual = AssetVisualReferencesService.BuildVisualSnapshot(meshItem, mesh, meshBaseRefs, context);

        Assert.Equal(2, meshVisual.LinkedTextures.Count);
        Assert.Contains(meshVisual.LinkedTextures, t => t.TextureName == "T_Dress_Albedo" && t.SlotLabel == "MAIN ALBEDO" && t.ResolutionText == "1024×1024");
        Assert.Contains(meshVisual.LinkedTextures, t => t.TextureName == "T_Dress_Palette" && t.SlotLabel == "SECTION PALETTE" && t.OwnerMaterialName == "M_SummerDress");
        Assert.True(meshVisual.ExportableLinkedUniqueIds.Count >= 4); // Mesh + Material + 2 Textures

        // 2) Selecting Texture2D -> 2-hop reverse outfit discovery finds Dress_Summer_Mesh directly!
        var texItem = new AssetItem(albedoTex);
        var texBaseRefs = AssetReferencesService.BuildReferences(texItem, albedoTex, context);
        var texVisual = AssetVisualReferencesService.BuildVisualSnapshot(texItem, albedoTex, texBaseRefs, context);

        var discoveredOutfit = Assert.Single(texVisual.LinkedOutfitTargets);
        Assert.Equal("Dress_Summer_Mesh", discoveredOutfit.DisplayName);
        Assert.Equal("Mesh", discoveredOutfit.BadgeText);
        Assert.Contains("Outfit_SummerDress", discoveredOutfit.Subtitle);
        Assert.Contains("M_SummerDress", discoveredOutfit.Subtitle);
    }

    [Fact]
    public void PreviewSessionViewModel_AppliesReferenceTypeFilterChipsAndCounts()
    {
        var vm = new PreviewSessionViewModel();
        var token = vm.BeginReferencesRequest(out var requestId);
        Assert.False(token.IsCancellationRequested);

        var snapshot = new AssetReferencesSnapshot
        {
            TargetUniqueId = "sf:1",
            TargetName = "HeroMesh",
            TargetType = ClassIDType.Mesh,
            ReferencedBy = new[]
            {
                new AssetReferenceItem { AssetUniqueId = "sf:2", Name = "HeroRenderer", AssetType = ClassIDType.SkinnedMeshRenderer, TypeName = "SkinnedMeshRenderer", PathId = 2 },
                new AssetReferenceItem { AssetUniqueId = "sf:3", Name = "HeroRoot", AssetType = ClassIDType.GameObject, TypeName = "GameObject", PathId = 3 }
            },
            References = new[]
            {
                new AssetReferenceItem { AssetUniqueId = "sf:4", Name = "M_Hero", AssetType = ClassIDType.Material, TypeName = "Material", PathId = 4 },
                new AssetReferenceItem { AssetUniqueId = "sf:5", Name = "T_Hero_Albedo", AssetType = ClassIDType.Texture2D, TypeName = "Texture2D", PathId = 5 },
                new AssetReferenceItem { AssetUniqueId = "sf:6", Name = "IdleClip", AssetType = ClassIDType.AnimationClip, TypeName = "AnimationClip", PathId = 6 }
            }
        };

        Assert.True(vm.CompleteReferencesRequest(requestId, snapshot));
        Assert.Equal("All (5)", vm.RefFilterAllLabel);
        Assert.Equal("Textures (1)", vm.RefFilterTexturesLabel);
        Assert.Equal("Materials (1)", vm.RefFilterMaterialsLabel);
        Assert.Equal("Meshes (1)", vm.RefFilterMeshesLabel);
        Assert.Equal("Animations (1)", vm.RefFilterAnimationsLabel);
        Assert.Equal("Objects (1)", vm.RefFilterObjectsLabel);

        vm.SetReferencesTypeFilter(ReferencesTypeFilter.Textures);
        Assert.True(vm.IsRefFilterTextures);
        Assert.Empty(vm.FilteredReferencedByItems);
        Assert.Equal("T_Hero_Albedo", Assert.Single(vm.FilteredReferencesItems).Name);

        vm.SetReferencesTypeFilter(ReferencesTypeFilter.Meshes);
        Assert.Equal("HeroRenderer", Assert.Single(vm.FilteredReferencedByItems).Name);
        Assert.Empty(vm.FilteredReferencesItems);

        vm.SetReferencesTypeFilter(ReferencesTypeFilter.All);
        Assert.Equal(2, vm.FilteredReferencedByItems.Count);
        Assert.Equal(3, vm.FilteredReferencesItems.Count);
    }

    [Fact]
    public void FrameTimelineClock_SupportsLoopToggleSpeedScalingAndNonLoopCompletion()
    {
        long nowMs = 0;
        var clock = new FrameTimelineClock(() => nowMs, tickFrequency: 1000);
        clock.Configure(totalFrames: 10, fps: 10.0, durationSeconds: 1.0, isLooping: false, playbackSpeed: 2.0);
        clock.Play();

        // At 2.0x speed, 250ms real time = 0.50s timeline time = frame 5.
        nowMs = 250;
        var mid = clock.Advance();
        Assert.Equal(5, mid.CurrentFrame);
        Assert.True(mid.IsPlaying);
        Assert.False(mid.IsCompleted);

        // At 2.0x speed, 600ms real time = 1.20s timeline time -> non-looping completes at last frame and stops playing.
        nowMs = 600;
        var end = clock.Advance();
        Assert.Equal(9, end.CurrentFrame);
        Assert.False(end.IsPlaying);
        Assert.True(end.IsCompleted);

        // Switching to looping and restarting wraps cleanly across duration.
        clock.SetLooping(true);
        clock.SetPlaybackSpeed(1.0);
        nowMs = 0;
        clock.Restart();
        nowMs = 1200;
        var wrapped = clock.Advance();
        Assert.True(wrapped.IsPlaying);
        Assert.False(wrapped.IsCompleted);
        Assert.Equal(2, wrapped.CurrentFrame);
    }

    private static T CreateUninitialized<T>() where T : class =>
        (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static SerializedFile CreateSerializedFile(string fileName)
    {
        var sf = CreateUninitialized<SerializedFile>();
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Externals = new List<FileIdentifier>();
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        return sf;
    }

    private static void Register(SerializedFile sf, Object obj)
    {
        obj.assetsFile = sf;
        sf.Objects.Add(obj);
        sf.ObjectsDic[obj.m_PathID] = obj;
    }

    private static FloatCurve CreateBlendShapeFloatCurve(string path, string channelName, params (float Time, float Value)[] keys)
    {
        var curve = CreateUninitialized<AnimationCurve<float>>();
        curve.m_Curve = keys.Select(k =>
        {
            var kf = CreateUninitialized<Keyframe<float>>();
            kf.time = k.Time;
            kf.value = k.Value;
            kf.inSlope = 100f;
            kf.outSlope = 100f;
            return kf;
        }).ToArray();

        var fc = CreateUninitialized<FloatCurve>();
        fc.path = path;
        fc.attribute = "blendShape." + channelName;
        fc.classID = ClassIDType.SkinnedMeshRenderer;
        fc.curve = curve;
        return fc;
    }

    private static Mesh CreateMorphTriangleMesh(SerializedFile sf, long pathId, string name)
    {
        var mesh = CreateUninitialized<Mesh>();
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.m_Name = name;
        mesh.type = ClassIDType.Mesh;
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = new[]
        {
            0f, 0f, 0f,
            1f, 0f, 0f,
            0f, 1f, 0f
        };
        mesh.m_Normals = new[]
        {
            0f, 0f, 1f,
            0f, 0f, 1f,
            0f, 0f, 1f
        };
        mesh.m_UV0 = new[]
        {
            0f, 0f,
            1f, 0f,
            0f, 1f
        };
        mesh.m_Indices = new List<uint> { 0, 1, 2 };

        var subMesh = CreateUninitialized<SubMesh>();
        subMesh.firstByte = 0;
        subMesh.indexCount = 3;
        subMesh.topology = GfxPrimitiveType.Triangles;
        subMesh.firstVertex = 0;
        subMesh.vertexCount = 3;
        mesh.m_SubMeshes = new[] { subMesh };

        static BlendShapeVertex MakeDelta(uint index, float x, float y, float z)
        {
            var v = CreateUninitialized<BlendShapeVertex>();
            v.index = index;
            v.vertex = new Vector3(x, y, z);
            v.normal = Vector3.Zero;
            v.tangent = Vector3.Zero;
            return v;
        }

        static MeshBlendShape MakeShape(uint first, uint count)
        {
            var s = CreateUninitialized<MeshBlendShape>();
            s.firstVertex = first;
            s.vertexCount = count;
            s.hasNormals = false;
            s.hasTangents = false;
            return s;
        }

        static MeshBlendShapeChannel MakeChannel(string channelName, int frameIndex, int frameCount)
        {
            var c = CreateUninitialized<MeshBlendShapeChannel>();
            c.name = channelName;
            c.frameIndex = frameIndex;
            c.frameCount = frameCount;
            return c;
        }

        var shapes = CreateUninitialized<BlendShapeData>();
        shapes.vertices = new[]
        {
            // Frame 0 (Smile @ 100): vertex 0 moves +2 on Y
            MakeDelta(0, 0f, 2f, 0f),
            // Frame 1 (Blink @ 50): vertex 0 moves +0.2 on Z
            MakeDelta(0, 0f, 0f, 0.2f),
            // Frame 2 (Blink @ 100): vertex 0 moves +1.0 on Z
            MakeDelta(0, 0f, 0f, 1.0f)
        };
        shapes.shapes = new[]
        {
            MakeShape(0, 1),
            MakeShape(1, 1),
            MakeShape(2, 1)
        };
        shapes.channels = new[]
        {
            MakeChannel("Smile", 0, 1),
            MakeChannel("Blink", 1, 2)
        };
        shapes.fullWeights = new[] { 100f, 50f, 100f };
        mesh.m_Shapes = shapes;

        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        Register(sf, mesh);
        return mesh;
    }
}
