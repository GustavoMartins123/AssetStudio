using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Modding;
using OpenTK.Mathematics;
using SkiaSharp;
using Xunit;
using Vector2 = AssetStudio.Vector2;

namespace AssetStudio.Tests
{
    public class MeshPreviewMaterialsAndAlphaTests
    {
        [Fact]
        public void Mesh_HasDeclaredVertexData_DistinguishesEmptyPlaceholderStubFromStreamedAndCompressedMeshes()
        {
            // 1. 0-vertex placeholder stub mesh (e.g. *_LODMeshSet container stub)
            var stubMesh = CreateUninitialized<Mesh>();
            stubMesh.m_VertexCount = 0;
            stubMesh.m_VertexData = new VertexData { m_VertexCount = 0 };
            stubMesh.m_StreamData = new StreamingInfo { offset = 0, size = 0, path = string.Empty };
            stubMesh.m_CompressedMesh = CreateCompressedMesh(numVerticesItems: 0);

            Assert.False(stubMesh.HasDeclaredVertexData);
            Assert.True(MainWindow.TryGetEmptyMeshPreviewDiagnostic(stubMesh, out var stubIsError, out var stubMsg));
            Assert.False(stubIsError);
            Assert.Equal(MainWindow.EmptyMeshPlaceholderMessage, stubMsg);

            // 2. Mesh with declared m_VertexCount > 0 (missing .resS stream decompression failure)
            var declaredMesh = CreateUninitialized<Mesh>();
            declaredMesh.m_VertexCount = 661;
            Assert.True(declaredMesh.HasDeclaredVertexData);
            Assert.True(MainWindow.TryGetEmptyMeshPreviewDiagnostic(declaredMesh, out var declaredIsError, out var declaredMsg));
            Assert.True(declaredIsError);
            Assert.Equal(MainWindow.MissingMeshStreamErrorMessage, declaredMsg);

            // 3. Mesh with external m_StreamData referenced
            var streamedMesh = CreateUninitialized<Mesh>();
            streamedMesh.m_VertexCount = 0;
            streamedMesh.m_StreamData = new StreamingInfo
            {
                offset = 4096,
                size = 32768,
                path = "archive:/CAB-0123456789abcdef0123456789abcdef/CAB-0123456789abcdef0123456789abcdef.resS"
            };
            Assert.True(streamedMesh.HasDeclaredVertexData);
            Assert.True(MainWindow.TryGetEmptyMeshPreviewDiagnostic(streamedMesh, out var streamedIsError, out _));
            Assert.True(streamedIsError);

            // 4. Mesh with compressed vertex data
            var compressedMesh = CreateUninitialized<Mesh>();
            compressedMesh.m_VertexCount = 0;
            compressedMesh.m_CompressedMesh = CreateCompressedMesh(numVerticesItems: 300);
            Assert.True(compressedMesh.HasDeclaredVertexData);

            // 5. Mesh with populated vertices does not trigger empty diagnostic
            var validMesh = CreateUninitialized<Mesh>();
            validMesh.m_VertexCount = 1;
            validMesh.m_Vertices = new float[] { 0f, 0f, 0f };
            Assert.True(validMesh.HasDeclaredVertexData);
            Assert.False(MainWindow.TryGetEmptyMeshPreviewDiagnostic(validMesh, out var validIsError, out _));
            Assert.False(validIsError);
        }

        [Fact]
        public void MaterialPreviewBuilder_SelectsBaseEyeIrisMap_OverBaseEyeHighlightMapAndMatcapMap()
        {
            var highlightTex = CreateNamedTexture("Hero_Eye_hi_alb", 101);
            var irisTex = CreateNamedTexture("Hero_Eye_ir_alb", 102);
            var pupilTex = CreateNamedTexture("Hero_Eye_pu_alb", 103);
            var whiteTex = CreateNamedTexture("Hero_Eye_wh_alb", 104);
            var matcapTex = CreateNamedTexture("matcap_eye_alb", 105);

            // Alphabetical order in m_TexEnvs places _BaseEyeHighlightMap at index 0 and _BaseMap = null
            var material = CreateMaterialWithTexEnvs(
                "Hero_Eye_L",
                ("_BaseEyeHighlightMap", 101),
                ("_BaseEyeHighlightMapBackup", 0),
                ("_BaseEyeIrisMap", 102),
                ("_BaseEyePupilMap", 103),
                ("_BaseEyePupilMapBackup", 0),
                ("_BaseEyeWhiteMap", 104),
                ("_BaseMap", 0),
                ("_MatcapMap", 105));

            var slots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BaseEyeHighlightMap"] = highlightTex,
                ["_BaseEyeHighlightMapBackup"] = null,
                ["_BaseEyeIrisMap"] = irisTex,
                ["_BaseEyePupilMap"] = pupilTex,
                ["_BaseEyePupilMapBackup"] = null,
                ["_BaseEyeWhiteMap"] = whiteTex,
                ["_BaseMap"] = null,
                ["_MatcapMap"] = matcapTex
            };

            Assert.Equal("_BaseEyeIrisMap", MaterialPreviewBuilder.SelectMainTextureSlotName(material));
            Assert.Same(irisTex, MaterialPreviewBuilder.SelectMainTexture(material, slots));

            var builder = new MaterialPreviewBuilder(
                new AssetsManager(),
                m => m,
                (_, key) => slots.TryGetValue(key, out var t) ? t : null,
                _ => null);
            var previewData = builder.Build(material);
            Assert.Same(irisTex, previewData.PreviewTexture);
        }

        [Fact]
        public void MaterialPreviewBuilder_SelectsMainTextureAndFaceTex_OverMaskAndNonDiffuseSlots()
        {
            var maskTex = CreateNamedTexture("Stage_Mask", 201);
            var scrollTex = CreateNamedTexture("Stage_Scroll", 202);
            var mainTexture = CreateNamedTexture("Stage_Albedo", 203);

            var stageMaterial = CreateMaterialWithTexEnvs(
                "Stage_Mat",
                ("_MaskTexture", 201),
                ("_MainTexture", 203),
                ("_UVScrollTexture1", 202));

            var stageSlots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_MaskTexture"] = maskTex,
                ["_MainTexture"] = mainTexture,
                ["_UVScrollTexture1"] = scrollTex
            };

            Assert.Equal("_MainTexture", MaterialPreviewBuilder.SelectMainTextureSlotName(stageMaterial));
            Assert.Same(mainTexture, MaterialPreviewBuilder.SelectMainTexture(stageMaterial, stageSlots));

            // Face material with _FaceTex and non-diffuse slots
            var bumpTex = CreateNamedTexture("Face_Normal", 301);
            var weatheringMask = CreateNamedTexture("Face_Weathering", 302);
            var faceTex = CreateNamedTexture("Face_Diffuse", 303);

            var faceMaterial = CreateMaterialWithTexEnvs(
                "Hero_Face",
                ("_BumpMap", 301),
                ("_WeatheringMask", 302),
                ("_FaceTex", 303));

            var faceSlots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BumpMap"] = bumpTex,
                ["_WeatheringMask"] = weatheringMask,
                ["_FaceTex"] = faceTex
            };

            Assert.Equal("_FaceTex", MaterialPreviewBuilder.SelectMainTextureSlotName(faceMaterial));
            Assert.Same(faceTex, MaterialPreviewBuilder.SelectMainTexture(faceMaterial, faceSlots));

            // Fallback slot picking skips NonDiffuseTextureSlots when picking a custom diffuse slot
            var customDiffuse = CreateNamedTexture("Custom_Albedo", 402);
            var customMaterial = CreateMaterialWithTexEnvs(
                "Custom_Mat",
                ("_BaseEyeHighlightMap", 101),
                ("_MaskTexture", 201),
                ("_CustomBodySurface", 402));
            var customSlots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BaseEyeHighlightMap"] = highlightTexOrDummy(201),
                ["_MaskTexture"] = maskTex,
                ["_CustomBodySurface"] = customDiffuse
            };

            Assert.Equal("_CustomBodySurface", MaterialPreviewBuilder.SelectMainTextureSlotName(customMaterial));
            Assert.Same(customDiffuse, MaterialPreviewBuilder.SelectMainTexture(customMaterial, customSlots));
        }

        [Fact]
        public void ConvertPreviewBitmapToRgbaBytes_ForcesOpaqueAlphaForOpaqueMaterials_AndPreservesAlphaForTransparentDecals()
        {
            using var bitmap = new SKBitmap(2, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            // Raw BGRA bytes as produced by Texture2D decoder:
            // Pixel 0: transparent red background in decal texture (B=0, G=0, R=255, A=0)
            // Pixel 1: semi-transparent dark red decal streak (B=20, G=10, R=200, A=96)
            var rawBgra = new byte[] { 0, 0, 255, 0, 20, 10, 200, 96 };
            Marshal.Copy(rawBgra, 0, bitmap.GetPixels(), rawBgra.Length);

            // 1. Opaque material (e.g. eye iris texture with mask in alpha) -> preserveAlpha = false -> forces alpha = 255
            var opaqueMat = CreateMaterialWithTexEnvs("Hero_Eye_L");
            opaqueMat.m_CustomRenderQueue = 2000;
            opaqueMat.stringTagMap = new[]
            {
                new KeyValuePair<string, string>("RenderType", "Opaque")
            };
            Assert.False(MainWindow.ShouldPreserveMaterialTextureAlpha(opaqueMat, "Custom/CharaEyeShader"));

            // 1b. Character AlphaTest / Cutout / *_BLEND material (diffuse alpha stores specular/rim mask, NOT glass translucency) -> must stay opaque
            var cutoutMat = CreateMaterialWithTexEnvs("Hero_Body_BK_BLEND");
            cutoutMat.m_CustomRenderQueue = 2450;
            cutoutMat.m_ValidKeywords = new[] { "_ALPHATEST_ON" };
            cutoutMat.stringTagMap = new[]
            {
                new KeyValuePair<string, string>("RenderType", "TransparentCutout")
            };
            cutoutMat.m_SavedProperties.m_Floats = new[]
            {
                new KeyValuePair<string, float>("_AlphaClip", 1f)
            };
            cutoutMat.m_SavedProperties.m_Colors = new[]
            {
                new KeyValuePair<string, Color>("_BaseColor", new Color(1f, 1f, 1f, 0.5f))
            };
            Assert.False(MainWindow.ShouldPreserveMaterialTextureAlpha(cutoutMat, "Custom/CharaShader"));

            var opaqueRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(bitmap, out var ow, out var oh, preserveAlpha: false);
            Assert.NotNull(opaqueRgba);
            Assert.Equal(2, ow);
            Assert.Equal(1, oh);
            Assert.Equal(new byte[] { 255, 0, 0, 255, 200, 10, 20, 255 }, opaqueRgba);
            Assert.False(MeshPreviewControl.HasTransparentPixels(opaqueRgba));

            // 2. Transparent decal material -> preserveAlpha = true -> keeps original alpha (0 and 96)
            var decalMat = CreateMaterialWithTexEnvs("DefaultCharaDecal");
            decalMat.m_CustomRenderQueue = 3000;
            decalMat.stringTagMap = new[]
            {
                new KeyValuePair<string, string>("RenderType", "Transparent")
            };
            decalMat.m_SavedProperties.m_Floats = new[]
            {
                new KeyValuePair<string, float>("_ZWrite", 0f)
            };
            Assert.True(MainWindow.ShouldPreserveMaterialTextureAlpha(decalMat, "Custom/CharaDecalShader"));

            var decalRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(bitmap, out var dw, out var dh, preserveAlpha: true);
            Assert.NotNull(decalRgba);
            Assert.Equal(2, dw);
            Assert.Equal(1, dh);
            Assert.Equal(new byte[] { 255, 0, 0, 0, 200, 10, 20, 96 }, decalRgba);
            Assert.True(MeshPreviewControl.HasTransparentPixels(decalRgba));

            // 3. All-zero alpha fallback when preserveAlpha = true (maxAlpha == 0 -> falls back to 255)
            using var zeroAlphaBitmap = new SKBitmap(2, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var rawZeroAlphaBgra = new byte[] { 30, 20, 10, 0, 60, 50, 40, 0 };
            Marshal.Copy(rawZeroAlphaBgra, 0, zeroAlphaBitmap.GetPixels(), rawZeroAlphaBgra.Length);

            var fallbackRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(zeroAlphaBitmap, out _, out _, preserveAlpha: true);
            Assert.NotNull(fallbackRgba);
            Assert.Equal(new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 }, fallbackRgba);

            // 4. Multi-layer eye compositing: blends pupil + highlight over opaque iris+sclera without breaking alpha=255
            var eyeBaseRgba = new byte[] { 200, 150, 100, 255, 236, 218, 214, 255 }; // pixel 0 = iris, pixel 1 = sclera
            var pupilOverlayBgra = new byte[] { 20, 40, 60, 255, 100, 100, 100, 0 }; // pixel 0 = opaque dark pupil, pixel 1 = transparent
            MainWindow.CompositeBgraOverlayOntoRgbaInPlace(eyeBaseRgba, 2, 1, pupilOverlayBgra, 2, 1);
            Assert.Equal(new byte[] { 60, 40, 20, 255, 236, 218, 214, 255 }, eyeBaseRgba);
        }

        [Fact]
        public void MultiLayerEyeCompositing_CompositesIrisOverSclera_EliminatingDarkAndPremultipliedBlackBorderPixels()
        {
            // Case 1: Unpremultiplied iris texture whose alpha=0 outer sclera region contains dark RGB (31, 31, 51, 0)
            // Pixel 0: outer sclera region with dark hidden RGB and alpha=0
            // Pixel 1: semi-transparent iris rim (100, 160, 220, 128)
            // Pixel 2: opaque iris center (80, 140, 240, 255)
            using var darkBgIrisBitmap = new SKBitmap(3, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var darkBgIrisBgra = new byte[]
            {
                51, 31, 31, 0,
                220, 160, 100, 128,
                240, 140, 80, 255
            };
            Marshal.Copy(darkBgIrisBgra, 0, darkBgIrisBitmap.GetPixels(), darkBgIrisBgra.Length);

            var irisRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(darkBgIrisBitmap, out var iw, out var ih, preserveAlpha: true);
            Assert.NotNull(irisRgba);
            Assert.Equal(3, iw);
            Assert.Equal(1, ih);

            // 1x1 off-white sclera texture (BGRA: B=198, G=207, R=231, A=255)
            var scleraBgra = new byte[] { 198, 207, 231, 255 };
            MainWindow.CompositeEyeIrisOverScleraInPlace(irisRgba!, iw, ih, scleraBgra, 1, 1);

            // Pixel 0 must take sclera color (231, 207, 198, 255) instead of dark (31, 31, 51, 255)
            Assert.Equal(231, irisRgba![0]);
            Assert.Equal(207, irisRgba[1]);
            Assert.Equal(198, irisRgba[2]);
            Assert.Equal(255, irisRgba[3]);

            // Pixel 1 must blend iris rim over sclera with alpha=255
            Assert.InRange(irisRgba[4], 160, 170);
            Assert.InRange(irisRgba[5], 180, 190);
            Assert.InRange(irisRgba[6], 205, 215);
            Assert.Equal(255, irisRgba[7]);

            // Pixel 2 must preserve opaque iris center (80, 140, 240, 255)
            Assert.Equal(80, irisRgba[8]);
            Assert.Equal(140, irisRgba[9]);
            Assert.Equal(240, irisRgba[10]);
            Assert.Equal(255, irisRgba[11]);
            Assert.False(MeshPreviewControl.HasTransparentPixels(irisRgba));

            // Case 2: PNG-cached SKAlphaType.Premul round-trip (alpha=0 pixels have RGB zeroed to (0,0,0,0),
            // and semi-transparent pixels have RGB premultiplied by alpha/255)
            using var pngData = SKImage.FromBitmap(darkBgIrisBitmap).Encode(SKEncodedImageFormat.Png, 90);
            using var decodedPremulBitmap = SKBitmap.Decode(pngData);
            Assert.NotNull(decodedPremulBitmap);
            Assert.Equal(SKAlphaType.Premul, decodedPremulBitmap!.AlphaType);

            var cachedIrisRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(decodedPremulBitmap, out var cw, out var ch, preserveAlpha: true);
            Assert.NotNull(cachedIrisRgba);
            // Unpremultiplying restores straight RGB on semi-transparent pixel 1 instead of darkening it
            Assert.InRange(cachedIrisRgba![4], 96, 104);
            Assert.InRange(cachedIrisRgba[5], 156, 164);
            Assert.InRange(cachedIrisRgba[6], 216, 224);
            Assert.Equal(128, cachedIrisRgba[7]);

            // Compositing over fallback sclera (null scleraBgra) removes black (0,0,0) outer pixels cleanly
            MainWindow.CompositeEyeIrisOverScleraInPlace(cachedIrisRgba, cw, ch);
            Assert.Equal(236, cachedIrisRgba[0]);
            Assert.Equal(218, cachedIrisRgba[1]);
            Assert.Equal(214, cachedIrisRgba[2]);
            Assert.Equal(255, cachedIrisRgba[3]);

            // Premultiplied highlight overlay must not double-multiply alpha
            var premulHighlightBgra = new byte[]
            {
                0, 0, 0, 0,
                128, 128, 128, 128, // premultiplied 50% white -> straight (255,255,255,128)
                255, 255, 255, 255
            };
            MainWindow.CompositeBgraOverlayOntoRgbaInPlace(cachedIrisRgba, cw, ch, premulHighlightBgra, 3, 1, overlayIsPremul: true);
            // Pixel 1 should brighten toward white (~210+), not darken toward ~140
            Assert.True(cachedIrisRgba[4] >= 200);
            Assert.True(cachedIrisRgba[5] >= 210);
            Assert.True(cachedIrisRgba[6] >= 225);
            // Pixel 2 becomes pure specular white
            Assert.Equal(255, cachedIrisRgba[8]);
            Assert.Equal(255, cachedIrisRgba[9]);
            Assert.Equal(255, cachedIrisRgba[10]);
        }

        [Fact]
        public void SelectRepresentativeModelGroupMesh_PrefersMainBodyMeshOverLargerDecalMesh_AndPartitionsDrawOrder()
        {
            var decalPartFirst = new ModelGroupMeshInfo(
                groupId: "modelgroup:animator:monster",
                meshAssetId: "bundle#decal",
                rendererAssetId: "bundle#smr_decal",
                rendererType: "SkinnedMeshRenderer",
                gameObjectAssetId: "bundle#go_decal",
                gameObjectName: "combined_Decal",
                slotIndex: 0,
                confidence: 100,
                confidenceReason: "Animator descendant",
                transformMatrix: null,
                meshName: "Monster_Green_Combined_DecalMesh",
                meshPathId: 200,
                meshByteSize: 1_823_336,
                meshType: (int)ClassIDType.Mesh);

            var bodyPartSecond = new ModelGroupMeshInfo(
                groupId: "modelgroup:animator:monster",
                meshAssetId: "bundle#body",
                rendererAssetId: "bundle#smr_body",
                rendererType: "SkinnedMeshRenderer",
                gameObjectAssetId: "bundle#go_body",
                gameObjectName: "combined",
                slotIndex: 1,
                confidence: 100,
                confidenceReason: "Animator descendant",
                transformMatrix: null,
                meshName: "Monster_Green_Combined",
                meshPathId: 100,
                meshByteSize: 1_243_752,
                meshType: (int)ClassIDType.Mesh);

            // Even when *_DecalMesh is larger in byte size and at SlotIndex 0, representative mesh must be main body mesh
            var rep1 = MainWindow.SelectRepresentativeModelGroupMesh(new[] { decalPartFirst, bodyPartSecond });
            Assert.NotNull(rep1);
            Assert.Equal("Monster_Green_Combined", rep1!.MeshName);

            var rep2 = MainWindow.SelectRepresentativeModelGroupMesh(new[] { bodyPartSecond, decalPartFirst });
            Assert.NotNull(rep2);
            Assert.Equal("Monster_Green_Combined", rep2!.MeshName);

            // Two-pass submesh draw order puts opaque body first and transparent decal last regardless of slot order
            var subMeshTextureMap = new[] { 0, 1 };
            var textureHasAlpha = new[] { true, false }; // submesh 0 = decal (has alpha), submesh 1 = body (opaque)
            MeshPreviewControl.PartitionSubMeshDrawOrder(
                2,
                idx => MeshPreviewControl.IsSubMeshTransparent(idx, subMeshTextureMap, textureHasAlpha, global::OpenTK.Mathematics.Vector4.One),
                out var opaqueOrder,
                out var transparentOrder);

            Assert.Equal(new[] { 1 }, opaqueOrder);
            Assert.Equal(new[] { 0 }, transparentOrder);
        }

        [Fact]
        public void MeshPreviewSolidRanges_MergesAdjacentCompatibleSubmeshes_AndPreservesPassOrder()
        {
            var opaque = new List<MeshPreviewControl.SolidDrawRange>();
            var transparent = new List<MeshPreviewControl.SolidDrawRange>();
            var tint = new global::OpenTK.Mathematics.Vector4(0.4f, 0.6f, 0.8f, 1f);

            MeshPreviewControl.BuildSolidDrawRanges(
                indexLength: 24,
                counts: new[] { 6, 6, 6, 6 },
                tints: new[] { tint, tint, global::OpenTK.Mathematics.Vector4.One, global::OpenTK.Mathematics.Vector4.One },
                textures: new[] { 4, 4, 5, 5 },
                textureMap: null,
                hasAlpha: new[] { false, false, false, true },
                opaque,
                transparent);

            Assert.Equal(
                new[]
                {
                    new MeshPreviewControl.SolidDrawRange(0, 12, 4, tint),
                    new MeshPreviewControl.SolidDrawRange(12, 6, 5, global::OpenTK.Mathematics.Vector4.One)
                },
                opaque);
            Assert.Equal(
                new[]
                {
                    new MeshPreviewControl.SolidDrawRange(18, 6, 5, global::OpenTK.Mathematics.Vector4.One)
                },
                transparent);
        }

        [Fact]
        public void MaterialPbrApproximationResolver_PrioritizesDeclaredMainTextureFlag_AndPreservesFallbackDiffuseAndFoliageSlots()
        {
            // 1) Shader declaring [MainTexture] (0x200) on _CustomAlbedo overrides _MainTex/_BaseMap
            var sf = CreateUninitialized<SerializedFile>();
            sf.Objects = new List<AssetStudio.Object>();
            sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(sf, new object());

            var shader = CreateUninitialized<Shader>();
            shader.assetsFile = sf;
            shader.m_PathID = 501;
            shader.m_Name = "Custom/MultiSlotShader";
            shader.m_ParsedForm = CreateUninitialized<SerializedShader>();
            shader.m_ParsedForm.m_Name = "Custom/MultiSlotShader";
            shader.m_ParsedForm.m_PropInfo = CreateUninitialized<SerializedProperties>();
            var baseMapProp = CreateUninitialized<SerializedProperty>();
            baseMapProp.m_Name = "_BaseMap";
            baseMapProp.m_Type = SerializedPropertyType.Texture;
            baseMapProp.m_Flags = 0u;

            var customPrimaryProp = CreateUninitialized<SerializedProperty>();
            customPrimaryProp.m_Name = "_CustomPrimaryTex";
            customPrimaryProp.m_Type = SerializedPropertyType.Texture;
            customPrimaryProp.m_Flags = 0x200u; // [MainTexture]

            shader.m_ParsedForm.m_PropInfo.m_Props = new[] { baseMapProp, customPrimaryProp };
            sf.Objects.Add(shader);
            sf.ObjectsDic[shader.m_PathID] = shader;

            var baseTex = CreateNamedTexture("Secondary_Base", 601);
            var primaryTex = CreateNamedTexture("Declared_Main", 602);
            var mat = CreateMaterialWithTexEnvs(
                "DeclaredMainTexMat",
                ("_BaseMap", 601),
                ("_CustomPrimaryTex", 602));
            mat.assetsFile = sf;
            mat.m_Shader = new PPtr<Shader>(0, shader.m_PathID, sf);
            var slots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BaseMap"] = baseTex,
                ["_CustomPrimaryTex"] = primaryTex
            };

            Assert.Equal("_CustomPrimaryTex", MaterialPbrApproximationResolver.GetDeclaredMainTexture(shader));
            var resolved = MaterialPbrApproximationResolver.Resolve(mat, resolvedTextures: slots);
            Assert.NotNull(resolved.BaseColorSlot);
            Assert.Equal("_CustomPrimaryTex", resolved.BaseColorSlot!.PropertyName);
            Assert.Equal("Declared_Main", resolved.BaseColorSlot.TextureName);

            // 2) When no [MainTexture] is declared and only a custom non-auxiliary slot exists, fallback diffuse scan still succeeds
            var fallbackTex = CreateNamedTexture("CustomSurface_Albedo", 603);
            var fallbackMat = CreateMaterialWithTexEnvs(
                "FallbackDiffuseMat",
                ("_BumpMap", 604),
                ("_StylizedSurfaceMap", 603));
            var fallbackSlots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BumpMap"] = CreateNamedTexture("Surface_Normal", 604),
                ["_StylizedSurfaceMap"] = fallbackTex
            };
            var fallbackResolved = MaterialPbrApproximationResolver.Resolve(fallbackMat, "Shader Graphs/CustomProp", fallbackSlots);
            Assert.NotNull(fallbackResolved.BaseColorSlot);
            Assert.Equal("_StylizedSurfaceMap", fallbackResolved.BaseColorSlot!.PropertyName);

            // 3) Foliage and bark texture slots (_LeafTex / _LeavesMap / _FoliageTex / _BarkTex / _AlbedoMap) resolve cleanly
            foreach (var foliageSlot in new[] { "_LeafTex", "_LeavesMap", "_FoliageTex", "_BarkTex", "_AlbedoMap" })
            {
                var tex = CreateNamedTexture($"Tex_{foliageSlot}", 700);
                var fMat = CreateMaterialWithTexEnvs($"Mat_{foliageSlot}", (foliageSlot, 700));
                var fResolved = MaterialPbrApproximationResolver.Resolve(
                    fMat,
                    "Universal Render Pipeline/Lit",
                    new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase) { [foliageSlot] = tex });
                Assert.NotNull(fResolved.BaseColorSlot);
                Assert.Equal(foliageSlot, fResolved.BaseColorSlot!.PropertyName);
            }
        }

        [Fact]
        public void Scene3DBaseMapRgbaConversion_PreservesLeafAlphaPixels_AndForceNormalMapUnpackDecodesBc5()
        {
            // 1) Scene 3D BaseMap conversion preserves real leaf alpha pixels even when preserveAlpha flag is false
            using var leafBitmap = new SKBitmap(2, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            // Pixel 0: transparent cutout pixel (B=0, G=120, R=20, A=0)
            // Pixel 1: opaque green leaf pixel (B=30, G=180, R=40, A=255)
            var rawLeafBgra = new byte[] { 0, 120, 20, 0, 30, 180, 40, 255 };
            Marshal.Copy(rawLeafBgra, 0, leafBitmap.GetPixels(), rawLeafBgra.Length);

            var sceneRgba = MainWindow.ConvertScene3DPreviewBitmapToRgbaBytes(leafBitmap, out var sw, out var sh, preserveAlpha: false);
            Assert.NotNull(sceneRgba);
            Assert.Equal(2, sw);
            Assert.Equal(1, sh);
            Assert.Equal(new byte[] { 20, 120, 0, 0, 40, 180, 30, 255 }, sceneRgba);
            Assert.True(MeshPreviewControl.HasTransparentPixels(sceneRgba));

            // Legacy single-mesh opaque conversion (preserveAlpha: false, preserveRawAlpha: false) still forces alpha=255
            var legacyOpaqueRgba = MainWindow.ConvertPreviewBitmapToRgbaBytes(leafBitmap, out _, out _, preserveAlpha: false);
            Assert.NotNull(legacyOpaqueRgba);
            Assert.Equal(255, legacyOpaqueRgba![3]);
            Assert.Equal(255, legacyOpaqueRgba[7]);

            // 2) ProjectLoadingService.LoadTexturePreviewThumbnail supports forceNormalMapUnpack parameter and distinct cache parameters
            var rgbaTex = CreateUninitialized<Texture2D>();
            rgbaTex.m_Name = "Surface_Normal_RGBA32";
            rgbaTex.m_Width = 2;
            rgbaTex.m_Height = 1;
            rgbaTex.m_MipCount = 1;
            rgbaTex.m_TextureFormat = TextureFormat.RGBA32;
            rgbaTex.image_data = new ResourceReader(new byte[] { 128, 128, 255, 255, 128, 128, 255, 255 });

            using var rgbaUnpacked = ProjectLoadingService.LoadTexturePreviewThumbnail(
                sqliteCache: null!,
                folderPath: string.Empty,
                currentScanResult: null,
                texture: rgbaTex,
                maxDimension: 64,
                algorithmVersion: 1,
                limitPreviewImage: null!,
                forceNormalMapUnpack: true);
            Assert.NotNull(rgbaUnpacked?.Image);
            Assert.Equal(255, rgbaUnpacked!.Image.GetPixel(0, 0).Blue);

            // Cache parameters distinguish normal-unpacked thumbnails from standard thumbnails
            var stdParams = ProjectLoadingService.BuildTexturePreviewCacheParameters(rgbaTex, 512, forceNormalMapUnpack: false);
            var normParams = ProjectLoadingService.BuildTexturePreviewCacheParameters(rgbaTex, 512, forceNormalMapUnpack: true);
            Assert.DoesNotContain("normalUnpack=1", stdParams, StringComparison.Ordinal);
            Assert.Contains("normalUnpack=1", normParams, StringComparison.Ordinal);

            // Verify BC5 Z-channel unpack activates strictly when forceUnpack is true (managed buffer + native decode when available)
            var bc5Bgra = new byte[] { 0, 128, 128, 255 }; // B=0 (missing Z), G=128 (ny=0), R=128 (nx=0), A=255
            Assert.False(Texture2DConverter.UnpackNormalMapBgra32(bc5Bgra, TextureFormat.BC5, forceUnpack: false));
            Assert.Equal((byte)0, bc5Bgra[0]);
            Assert.True(Texture2DConverter.UnpackNormalMapBgra32(bc5Bgra, TextureFormat.BC5, forceUnpack: true));
            Assert.InRange(bc5Bgra[0], (byte)252, (byte)255); // Reconstructed unit normal Z = +1.0 -> 255

            if (IsNativeTextureDecoderAvailable())
            {
                var bc5Data = new byte[16];
                bc5Data[0] = 128; bc5Data[1] = 128;
                bc5Data[8] = 128; bc5Data[9] = 128;

                var bc5Tex = CreateUninitialized<Texture2D>();
                bc5Tex.m_Name = "Surface_Normal_BC5";
                bc5Tex.m_Width = 4;
                bc5Tex.m_Height = 4;
                bc5Tex.m_MipCount = 1;
                bc5Tex.m_TextureFormat = TextureFormat.BC5;
                bc5Tex.image_data = new ResourceReader(bc5Data);

                using var rawResult = ProjectLoadingService.LoadTexturePreviewThumbnail(
                    sqliteCache: null!,
                    folderPath: string.Empty,
                    currentScanResult: null,
                    texture: bc5Tex,
                    maxDimension: 64,
                    algorithmVersion: 1,
                    limitPreviewImage: null!,
                    forceNormalMapUnpack: false);
                Assert.NotNull(rawResult?.Image);
                Assert.Equal(0, rawResult!.Image.GetPixel(0, 0).Blue);

                using var unpackedResult = ProjectLoadingService.LoadTexturePreviewThumbnail(
                    sqliteCache: null!,
                    folderPath: string.Empty,
                    currentScanResult: null,
                    texture: bc5Tex,
                    maxDimension: 64,
                    algorithmVersion: 1,
                    limitPreviewImage: null!,
                    forceNormalMapUnpack: true);
                Assert.NotNull(unpackedResult?.Image);
                var unpackedPixel = unpackedResult!.Image.GetPixel(0, 0);
                Assert.InRange(unpackedPixel.Red, 125, 131);
                Assert.InRange(unpackedPixel.Green, 125, 131);
                Assert.InRange(unpackedPixel.Blue, 252, 255);
                Assert.Equal(255, unpackedPixel.Alpha);
            }
        }

        [Fact]
        public void MergeTexEnvWithAncestor_PreservesAncestorStWhenChildHasDefaultSt_AndHonorsExplicitChildSt()
        {
            var ancestorPtr = new PPtr<Texture>(0, 9001L, null!);
            var nullPtr = new PPtr<Texture>(0, 0L, null!);
            var ancestorEnv = new UnityTexEnv(ancestorPtr, new Vector2(4f, 6f), new Vector2(0.25f, 0.5f));

            // 1. Child with null texture + default (1,1)/(0,0) ST MUST inherit ancestor's texture AND explicit ST.
            var defaultChildEnv = new UnityTexEnv(nullPtr, new Vector2(1f, 1f), new Vector2(0f, 0f));
            var mergedDefault = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(defaultChildEnv, ancestorEnv);
            Assert.Equal(9001L, mergedDefault.m_Texture.m_PathID);
            Assert.Equal(4f, mergedDefault.m_Scale.X, 4);
            Assert.Equal(6f, mergedDefault.m_Scale.Y, 4);
            Assert.Equal(0.25f, mergedDefault.m_Offset.X, 4);
            Assert.Equal(0.5f, mergedDefault.m_Offset.Y, 4);

            // 2. Child with null texture + explicit non-default ST MUST inherit ancestor's texture while preserving child ST.
            var customChildEnv = new UnityTexEnv(nullPtr, new Vector2(2f, 3f), new Vector2(0.1f, 0.2f));
            var mergedCustom = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(customChildEnv, ancestorEnv);
            Assert.Equal(9001L, mergedCustom.m_Texture.m_PathID);
            Assert.Equal(2f, mergedCustom.m_Scale.X, 4);
            Assert.Equal(3f, mergedCustom.m_Scale.Y, 4);
            Assert.Equal(0.1f, mergedCustom.m_Offset.X, 4);
            Assert.Equal(0.2f, mergedCustom.m_Offset.Y, 4);
        }

        private static bool IsNativeTextureDecoderAvailable()
        {
            string baseDir = AppContext.BaseDirectory;
            string archDir = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                Architecture.Arm64 => "arm64",
                _ => "x64"
            };
            string fileName = OperatingSystem.IsWindows()
                ? "Texture2DDecoderNative.dll"
                : OperatingSystem.IsLinux()
                    ? "libTexture2DDecoderNative.so"
                    : "libTexture2DDecoderNative.dylib";
            return File.Exists(Path.Combine(baseDir, archDir, fileName));
        }

        private static Texture2D CreateNamedTexture(string name, long pathId)
        {
            var tex = CreateUninitialized<Texture2D>();
            tex.m_Name = name;
            tex.m_PathID = pathId;
            tex.m_Width = 512;
            tex.m_Height = 512;
            tex.m_TextureFormat = TextureFormat.BC7;
            return tex;
        }

        private static Texture2D highlightTexOrDummy(long pathId) => CreateNamedTexture("Dummy_Highlight", pathId);

        private static Material CreateMaterialWithTexEnvs(string name, params (string Slot, long PathId)[] slots)
        {
            var mat = CreateUninitialized<Material>();
            mat.m_Name = name;
            mat.m_CustomRenderQueue = -1;
            mat.m_ValidKeywords = Array.Empty<string>();
            mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();
            var texEnvs = new KeyValuePair<string, UnityTexEnv>[slots.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                var ptr = new PPtr<Texture>(0, slots[i].PathId, null!);
                texEnvs[i] = new KeyValuePair<string, UnityTexEnv>(
                    slots[i].Slot,
                    new UnityTexEnv(ptr, new Vector2(1f, 1f), new Vector2(0f, 0f)));
            }

            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs = texEnvs,
                m_Ints = Array.Empty<KeyValuePair<string, int>>(),
                m_Floats = Array.Empty<KeyValuePair<string, float>>(),
                m_Colors = Array.Empty<KeyValuePair<string, Color>>()
            };
            return mat;
        }

        private static CompressedMesh CreateCompressedMesh(int numVerticesItems)
        {
            var cm = CreateUninitialized<CompressedMesh>();
            var vertices = CreateUninitialized<PackedFloatVector>();
            vertices.m_NumItems = (uint)numVerticesItems;
            cm.m_Vertices = vertices;
            return cm;
        }

        private static T CreateUninitialized<T>() where T : class
        {
            return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        }
    }
}
