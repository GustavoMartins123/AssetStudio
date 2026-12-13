#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExportPrecisionAndDiffTests
    {
        // =====================================================================
        // COR-01: Zero silent loss in MonoBehaviour / UI / Particle YAML export
        // =====================================================================

        [Fact]
        public void COR01_MonoBehaviour_PreservesNestedCollectionsTmpFieldsAndRecordsDiagnostics()
        {
            using var temp = new TempDirectory("cor01_mb");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-cor01-mb", "2022.3.40f1");

            var go = CreateSyntheticGameObject(sf, 10, "HudTitleObject", isActive: true, layer: 5);
            var tr = CreateSyntheticTransform(sf, 11, go, null, Vector3.Zero);

            var sharedMat = CreateSyntheticMaterial(sf, 20, "TmpOverlayMat");
            var tex = CreateSolidRgbaTexture2D(sf, 21, "IconAtlas", 255, 200, 40, 255);
            var lateSprite = CreateSyntheticSprite(sf, 22, "BadgeAtIndex265", tex);

            var scriptTmp = CreateSyntheticMonoScript(sf, 30, "TMP_Text", "TMPro", "Unity.TextMeshPro.dll");
            var scriptThrowing = CreateSyntheticMonoScript(sf, 31, "BrokenBehaviour", "Sample.Ui", "Assembly-CSharp.dll");
            var scriptStripped = CreateSyntheticMonoScript(sf, 32, "StrippedBehaviour", "Sample.Ui", "Assembly-CSharp.dll");

            var mbTmp = CreateSyntheticMonoBehaviour(sf, 40, go, scriptTmp, "TitleLabel");
            var mbThrowing = CreateSyntheticMonoBehaviour(sf, 41, go, scriptThrowing, "ThrowingComp");
            var mbStripped = CreateSyntheticMonoBehaviour(sf, 42, go, scriptStripped, "StrippedComp");
            // Give stripped MonoBehaviour a non-zero serialized payload so exporter detects unparsed payload.
            sf.ObjectInfoDic[42].byteSize = 64;

            go.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, tr.m_PathID),
                CreatePPtr<Component>(sf, 0, mbTmp.m_PathID),
                CreatePPtr<Component>(sf, 0, mbThrowing.m_PathID),
                CreatePPtr<Component>(sf, 0, mbStripped.m_PathID)
            };

            // Build >265 entries so we verify asset-reference scanning no longer truncates silently at 256.
            var spriteEntries = new List<object>(270);
            for (int i = 0; i < 270; i++)
            {
                if (i == 265)
                {
                    spriteEntries.Add(new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = lateSprite.m_PathID });
                }
                else
                {
                    spriteEntries.Add(new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L });
                }
            }

            var tmpFields = new OrderedDictionary
            {
                ["m_text"] = "Score: 999",
                ["m_fontSize"] = 42.5f,
                ["m_enableAutoSizing"] = true,
                ["m_alignment"] = SampleTmpAlignment.Center,
                ["m_weight"] = 1.25m,
                ["m_margin"] = new Vector4(1f, 2f, 3f, 4f),
                ["m_colorGradient"] = new Color(0.25f, 0.5f, 0.75f, 1f),
                ["m_sharedMaterial"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = sharedMat.m_PathID },
                ["m_fontAsset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 99999L }, // unresolved!
                ["m_emptyMixedList"] = new List<object>
                {
                    new OrderedDictionary(),
                    new List<object>()
                },
                ["m_iconSlots"] = spriteEntries
            };

            var exporter = new UnityProjectExporterService();
            var result = exporter.ExportSceneToUnityProject(
                new[] { go },
                new UnityProjectExportOptions
                {
                    OutputDirectory = temp.Path,
                    SceneName = "Cor01MonoScene",
                    UnityVersion = "2022.3.40f1",
                    MonoBehaviourFieldProvider = mb =>
                    {
                        if (mb.m_PathID == mbTmp.m_PathID) return tmpFields;
                        if (mb.m_PathID == mbThrowing.m_PathID) throw new InvalidOperationException("Simulated field provider crash");
                        return null;
                    }
                });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Partial, result.Status);
            Assert.True(result.IsPartial);
            Assert.NotNull(result.Report);
            Assert.Equal(ExportOutcomeStatus.Partial, result.Report!.Status);

            var sceneYaml = File.ReadAllText(result.SceneFilePath!);
            Assert.Contains("m_text: \"Score: 999\"", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_fontSize: 42.5", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_alignment: 2", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_weight: 1.25", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_margin: {x: 1, y: 2, z: 3, w: 4}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_colorGradient: {r: 0.25, g: 0.5, b: 0.75, a: 1}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_sharedMaterial: {fileID: 2100000, guid:", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_fontAsset: {fileID: 0}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("- {}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("- []", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("Serialized fields unavailable", sceneYaml, StringComparison.Ordinal);

            // Sprite referenced at index 265 (>256) must be discovered and exported.
            Assert.True(result.Manifest!.Statistics.UniqueSprites >= 1);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(temp.Path, "Assets", "Sprites"), "*.png"));

            // Structured diagnostics must record unresolved PPtr, throwing provider, and stripped TypeTree.
            var diagnostics = result.Report.Diagnostics;
            Assert.Contains(diagnostics, d => d.Code == "UnresolvedPPtrReference"
                && d.PathId == mbTmp.m_PathID
                && d.FieldOrResource == "m_fontAsset"
                && d.Outcome == ExportItemOutcome.Partial);
            Assert.Contains(diagnostics, d => d.Code == "MonoBehaviourFieldProviderError"
                && d.PathId == mbThrowing.m_PathID
                && d.Outcome == ExportItemOutcome.Failed);
            Assert.Contains(diagnostics, d => d.Code == "MonoBehaviourStrippedTypeTree"
                && d.PathId == mbStripped.m_PathID
                && d.Outcome == ExportItemOutcome.Partial);

            // Diagnostics must also be serialized to ExportManifest.json.
            Assert.NotNull(result.ManifestPath);
            var manifestJson = File.ReadAllText(result.ManifestPath!);
            Assert.Contains("UnresolvedPPtrReference", manifestJson, StringComparison.Ordinal);
            Assert.Contains("MonoBehaviourFieldProviderError", manifestJson, StringComparison.Ordinal);
            Assert.Contains("MonoBehaviourStrippedTypeTree", manifestJson, StringComparison.Ordinal);
        }

        [Fact]
        public void COR01_UiComponents_PreserveExtraFieldsRecoverBinaryFallbackAndReportDiagnostics()
        {
            using var temp = new TempDirectory("cor01_ui");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-cor01-ui", "2021.3.30f1");

            var camGo = CreateSyntheticGameObject(sf, 100, "UiCamera", isActive: true, layer: 5);
            var camTr = CreateSyntheticTransform(sf, 101, camGo, null, Vector3.Zero);
            var cam = CreateSyntheticCamera(sf, 102, camGo);
            camGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, camTr.m_PathID),
                CreatePPtr<Component>(sf, 0, cam.m_PathID)
            };

            // Full Canvas with extra field + RectTransform with NaN anchored position + throwing CanvasGroup + extra CanvasRenderer field.
            var fullGo = CreateSyntheticGameObject(sf, 200, "CanvasFull", isActive: true, layer: 5);
            var fullRt = CreateSyntheticRectTransform(sf, 201, fullGo, null);
            fullRt.m_AnchoredPosition = new Vector2(float.NaN, 12f);
            var fullCanvas = CreateSyntheticNativeComponent(sf, 202, ClassIDType.Canvas);
            var throwingCanvasGroup = CreateSyntheticNativeComponent(sf, 203, ClassIDType.CanvasGroup);
            var fullCanvasRenderer = CreateSyntheticNativeComponent(sf, 204, ClassIDType.CanvasRenderer);
            fullGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, fullRt.m_PathID),
                CreatePPtr<Component>(sf, 0, fullCanvas.m_PathID),
                CreatePPtr<Component>(sf, 0, throwingCanvasGroup.m_PathID),
                CreatePPtr<Component>(sf, 0, fullCanvasRenderer.m_PathID)
            };

            // Stripped Canvas + Stripped CanvasRenderer with binary payloads in sf.reader.
            var strippedGo = CreateSyntheticGameObject(sf, 300, "CanvasStripped", isActive: true, layer: 5);
            var strippedRt = CreateSyntheticRectTransform(sf, 301, strippedGo, null);
            var strippedCanvas = CreateSyntheticNativeComponent(sf, 302, ClassIDType.Canvas);
            var strippedCanvasRenderer = CreateSyntheticNativeComponent(sf, 303, ClassIDType.CanvasRenderer);
            strippedGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, strippedRt.m_PathID),
                CreatePPtr<Component>(sf, 0, strippedCanvas.m_PathID),
                CreatePPtr<Component>(sf, 0, strippedCanvasRenderer.m_PathID)
            };

            // Write binary layouts into sf.reader for stripped Canvas (302) and CanvasRenderer (303).
            using (var blobMs = new MemoryStream())
            using (var bw = new BinaryWriter(blobMs, Encoding.UTF8, leaveOpen: true))
            {
                long canvasStart = blobMs.Position;
                bw.Write(0); bw.Write(strippedGo.m_PathID); // m_GameObject
                bw.Write((byte)1); bw.Write(new byte[3]);   // m_Enabled + align
                bw.Write(1);                                // m_RenderMode = ScreenSpaceCamera
                bw.Write(0); bw.Write(cam.m_PathID);        // m_Camera
                bw.Write(55f);                              // m_PlaneDistance
                bw.Write(true);                             // m_PixelPerfect
                bw.Write(true);                             // m_ReceivesEvents
                bw.Write(true);                             // m_OverrideSorting
                bw.Write(false);                            // m_OverridePixelPerfect
                bw.Write(0.5f);                             // m_SortingBucketNormalizedSize
                bw.Write(25);                               // m_AdditionalShaderChannelsFlag (Unity 2021)
                bw.Write(42);                               // m_SortingLayerID
                bw.Write((short)7);                         // m_SortingOrder
                bw.Write((byte)1);                          // m_TargetDisplay
                bw.Write((byte)0);                          // pad to 8 bytes remaining check
                uint canvasSize = (uint)(blobMs.Position - canvasStart);

                long crStart = blobMs.Position;
                bw.Write(0); bw.Write(strippedGo.m_PathID); // m_GameObject
                bw.Write(false);                            // m_CullTransparentMesh = false
                uint crSize = (uint)(blobMs.Position - crStart);
                bw.Flush();

                var rawBytes = blobMs.ToArray();
                sf.reader = new FileReader(sf.fileName, new MemoryStream(rawBytes)) { Endian = EndianType.LittleEndian };
                sf.ObjectInfoDic[strippedCanvas.m_PathID].byteStart = canvasStart;
                sf.ObjectInfoDic[strippedCanvas.m_PathID].byteSize = canvasSize;
                sf.ObjectInfoDic[strippedCanvasRenderer.m_PathID].byteStart = crStart;
                sf.ObjectInfoDic[strippedCanvasRenderer.m_PathID].byteSize = crSize;
            }

            var exporter = new UnityProjectExporterService();
            var result = exporter.ExportSceneToUnityProject(
                new[] { camGo, fullGo, strippedGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = temp.Path,
                    SceneName = "Cor01UiScene",
                    UnityVersion = "2021.3.30f1",
                    NativeObjectFieldProvider = obj =>
                    {
                        if (obj.m_PathID == fullCanvas.m_PathID)
                        {
                            return new OrderedDictionary
                            {
                                ["m_Enabled"] = (byte)1,
                                ["m_RenderMode"] = 1,
                                ["m_Camera"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = cam.m_PathID },
                                ["m_PlaneDistance"] = 75f,
                                ["m_SortingOrder"] = 12,
                                ["m_VertexColorAlwaysGammaSpace"] = 1
                            };
                        }
                        if (obj.m_PathID == throwingCanvasGroup.m_PathID)
                        {
                            throw new InvalidDataException("Simulated native provider error");
                        }
                        if (obj.m_PathID == fullCanvasRenderer.m_PathID)
                        {
                            return new OrderedDictionary
                            {
                                ["m_CullTransparentMesh"] = false,
                                ["m_CustomUiRendererFlag"] = 99
                            };
                        }
                        return null;
                    }
                });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Partial, result.Status);
            Assert.NotNull(result.Report);

            var sceneYaml = File.ReadAllText(result.SceneFilePath!);
            // Extra fields preserved on full Canvas & CanvasRenderer
            Assert.Contains("m_VertexColorAlwaysGammaSpace: 1", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_CustomUiRendererFlag: 99", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_CullTransparentMesh: 0", sceneYaml, StringComparison.Ordinal);
            // Binary fallback recovered fields on stripped Canvas
            Assert.Contains("m_SortingBucketNormalizedSize: 0.5", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_AdditionalShaderChannelsFlag: 25", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_SortingLayerID: 42", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_SortingOrder: 7", sceneYaml, StringComparison.Ordinal);
            // m_Camera rewritten to non-zero local camera fileID
            Assert.DoesNotContain("m_Camera: {fileID: 0}\n  m_PlaneDistance: 75", sceneYaml, StringComparison.Ordinal);

            var diags = result.Report!.Diagnostics;
            Assert.Contains(diags, d => d.Code == "RectTransformNonFiniteField" && d.PathId == fullRt.m_PathID);
            Assert.Contains(diags, d => d.Code == "NativeObjectFieldProviderError" && d.PathId == throwingCanvasGroup.m_PathID && d.Outcome == ExportItemOutcome.Failed);
            Assert.Contains(diags, d => d.Code == "CanvasGroupFieldsUnavailableFallbackDefaults" && d.PathId == throwingCanvasGroup.m_PathID);
            Assert.Contains(diags, d => d.Code == "CanvasStrippedTypeTreeBinaryFallback" && d.PathId == strippedCanvas.m_PathID);
            Assert.Contains(diags, d => d.Code == "CanvasRendererStrippedTypeTreeBinaryFallback" && d.PathId == strippedCanvasRenderer.m_PathID);
        }

        [Fact]
        public void COR01_ParticleSystemAndRenderer_PreservesModulesRendererFieldsAndReportsStrippedFallback()
        {
            using var temp = new TempDirectory("cor01_vfx");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-cor01-vfx", "2022.3.40f1");

            var tex = CreateSolidRgbaTexture2D(sf, 50, "SparkTex", 255, 128, 32, 255);
            var uvSprite = CreateSyntheticSprite(sf, 51, "SparkSheetFrame", tex);
            var altMesh = CreateUnitTriangleMesh(sf, 52, "SecondaryShardMesh");
            var vfxMat = CreateSyntheticMaterial(sf, 53, "SparkAdditiveMat");

            // Full ParticleSystem + ParticleSystemRenderer
            var fullVfxGo = CreateSyntheticGameObject(sf, 60, "FullVfx", isActive: true, layer: 0);
            var fullVfxTr = CreateSyntheticTransform(sf, 61, fullVfxGo, null, Vector3.Zero);
            var fullPs = CreateSyntheticNativeComponent(sf, 62, ClassIDType.ParticleSystem);
            var fullPsr = CreateSyntheticNativeComponent(sf, 63, ClassIDType.ParticleSystemRenderer);
            fullVfxGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, fullVfxTr.m_PathID),
                CreatePPtr<Component>(sf, 0, fullPs.m_PathID),
                CreatePPtr<Component>(sf, 0, fullPsr.m_PathID)
            };

            // Stripped ParticleSystem + ParticleSystemRenderer
            var strippedVfxGo = CreateSyntheticGameObject(sf, 70, "StrippedVfx", isActive: true, layer: 0);
            var strippedVfxTr = CreateSyntheticTransform(sf, 71, strippedVfxGo, null, new Vector3(5f, 0f, 0f));
            var strippedPs = CreateSyntheticNativeComponent(sf, 72, ClassIDType.ParticleSystem);
            var strippedPsr = CreateSyntheticNativeComponent(sf, 73, ClassIDType.ParticleSystemRenderer);
            strippedVfxGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, strippedVfxTr.m_PathID),
                CreatePPtr<Component>(sf, 0, strippedPs.m_PathID),
                CreatePPtr<Component>(sf, 0, strippedPsr.m_PathID)
            };

            var fullPsFields = new OrderedDictionary
            {
                ["lengthInSec"] = 3.5f,
                ["looping"] = true,
                ["EmissionModule"] = new OrderedDictionary
                {
                    ["enabled"] = true,
                    ["m_Bursts"] = new List<object>
                    {
                        new OrderedDictionary
                        {
                            ["time"] = 0.25f,
                            ["countCurve"] = new OrderedDictionary
                            {
                                ["minMaxState"] = (ushort)0,
                                ["scalar"] = 12f
                            }
                        },
                        new OrderedDictionary { ["time"] = 0.5f },
                        new OrderedDictionary { ["time"] = 1.0f } // truncated when MaxYamlCollectionElements = 2
                    }
                },
                ["UVModule"] = new OrderedDictionary
                {
                    ["enabled"] = true,
                    ["sprites"] = new List<object>
                    {
                        new OrderedDictionary
                        {
                            ["sprite"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = uvSprite.m_PathID }
                        }
                    }
                }
            };

            var fullPsrFields = new OrderedDictionary
            {
                ["m_Enabled"] = true,
                ["m_CastShadows"] = (byte)2,
                ["m_DynamicOccludee"] = (byte)0,
                ["m_RenderMode"] = 4,
                ["m_SortingFudge"] = 1.5f,
                ["m_ShadowBias"] = 0.2f,
                ["m_Flip"] = new Vector3(0.25f, 0.5f, 0.75f),
                ["m_UseCustomVertexStreams"] = true,
                ["m_EnableGPUInstancing"] = false,
                ["m_AllowRoll"] = false,
                ["m_Materials"] = new List<object>
                {
                    new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = vfxMat.m_PathID }
                },
                ["m_Mesh1"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = altMesh.m_PathID },
                ["m_MaskInteraction"] = 2
            };

            var exporter = new UnityProjectExporterService();
            var result = exporter.ExportSceneToUnityProject(
                new[] { fullVfxGo, strippedVfxGo },
                new UnityProjectExportOptions
                {
                    OutputDirectory = temp.Path,
                    SceneName = "Cor01VfxScene",
                    UnityVersion = "2022.3.40f1",
                    MaxYamlCollectionElements = 2,
                    NativeObjectFieldProvider = obj =>
                    {
                        if (obj.m_PathID == fullPs.m_PathID) return fullPsFields;
                        if (obj.m_PathID == fullPsr.m_PathID) return fullPsrFields;
                        return null;
                    }
                });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Partial, result.Status);
            Assert.NotNull(result.Report);

            var sceneYaml = File.ReadAllText(result.SceneFilePath!);
            // UVModule sprite discovered and exported
            Assert.True(result.Manifest!.Statistics.UniqueSprites >= 1);
            // Nested MinMaxCurve inside m_Bursts gets serializedVersion: 2 (6-space countCurve -> 8-space serializedVersion)
            Assert.Contains("countCurve:\n        serializedVersion: 2", sceneYaml.Replace("\r\n", "\n"), StringComparison.Ordinal);
            // ParticleSystemRenderer preserves non-default fields, m_Mesh1, and extra m_MaskInteraction
            Assert.Contains("m_Flip: {x: 0.25, y: 0.5, z: 0.75}", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_SortingFudge: 1.5", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_ShadowBias: 0.2", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_UseCustomVertexStreams: 1", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_EnableGPUInstancing: 0", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_AllowRoll: 0", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_MaskInteraction: 2", sceneYaml, StringComparison.Ordinal);
            Assert.Contains("m_Mesh1: {fileID: 4300000, guid:", sceneYaml, StringComparison.Ordinal);

            // ParticleSystem truncation diagnostic must carry AssetType = "ParticleSystem" (NOT "MonoBehaviour")!
            Assert.Contains(result.Report!.Diagnostics, d => d.Code == "Truncation"
                && d.LimitKind == "MaxCollectionElements"
                && d.AssetType == "ParticleSystem"
                && d.PathId == fullPs.m_PathID);
            // Stripped ParticleSystem & ParticleSystemRenderer fallbacks must record explicit diagnostics!
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "ParticleSystemStrippedTypeTreeFallback"
                && d.PathId == strippedPs.m_PathID);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "ParticleSystemRendererFieldsUnavailableFallbackDefaults"
                && d.PathId == strippedPsr.m_PathID);
        }

        // =====================================================================
        // COR-02: Build Diff & Snapshot Comparison content verification
        // =====================================================================

        [Fact]
        public void COR02_BuildDiffFullContent_DetectsSameMetadataDifferentPayloadAcrossMajorAssetClasses()
        {
            using var temp = new TempDirectory("cor02_allclasses");
            var baseDir = Directory.CreateDirectory(Path.Combine(temp.Path, "baseline")).FullName;
            var targetDir = Directory.CreateDirectory(Path.Combine(temp.Path, "target")).FullName;

            var baseEntries = BuildSevenClassEntries(mutated: false);
            var targetEntries = BuildSevenClassEntries(mutated: true);

            var basePath = Path.Combine(baseDir, "sharedassets0.assets");
            var targetPath = Path.Combine(targetDir, "sharedassets0.assets");
            File.WriteAllBytes(basePath, BuildMultiClassSerializedFile("2021.3.16f1", baseEntries));
            File.WriteAllBytes(targetPath, BuildMultiClassSerializedFile("2021.3.16f1", targetEntries));

            var baseSnapshots = BuildDiffSnapshotsFromRawEntries("sharedassets0.assets", basePath, baseEntries);
            var targetSnapshots = BuildDiffSnapshotsFromRawEntries("sharedassets0.assets", targetPath, targetEntries);

            // Metadata-only cannot see same-size payload edits and must explicitly report content not verified.
            var metaReport = BuildDiffService.CompareAssetSnapshots(
                baseDir, baseSnapshots, targetDir, targetSnapshots, null, null, BuildDiffContentCheck.MetadataOnly, CancellationToken.None);

            Assert.Equal(0, metaReport.ModifiedAssets);
            Assert.Equal(8, metaReport.UnchangedAssets);
            Assert.Equal(0, metaReport.ContentVerifiedAssets);
            Assert.Equal(8, metaReport.ContentUnverifiedAssets);
            Assert.All(metaReport.AssetEntries, e => Assert.False(e.ContentVerified));
            Assert.Contains("Content not verified", metaReport.ContentScopeNote, StringComparison.Ordinal);

            // Full-content must detect ALL 7 mutated classes and verify the 1 untouched control asset.
            var fullReport = BuildDiffService.CompareAssetSnapshots(
                baseDir, baseSnapshots, targetDir, targetSnapshots, null, null, BuildDiffContentCheck.FullContent, CancellationToken.None);

            Assert.Equal(7, fullReport.ModifiedAssets);
            Assert.Equal(1, fullReport.UnchangedAssets);
            Assert.Equal(8, fullReport.ContentVerifiedAssets);
            Assert.Equal(0, fullReport.ContentUnverifiedAssets);
            Assert.All(fullReport.AssetEntries, e => Assert.True(e.ContentVerified));
            Assert.Contains("Content verified", fullReport.ContentScopeNote, StringComparison.Ordinal);

            var expectedMutatedClasses = new[]
            {
                ClassIDType.MonoBehaviour,
                ClassIDType.Material,
                ClassIDType.Shader,
                ClassIDType.Sprite,
                ClassIDType.AnimationClip,
                ClassIDType.Font,
                ClassIDType.TextAsset
            };
            foreach (var cls in expectedMutatedClasses)
            {
                Assert.Contains(fullReport.AssetEntries, e =>
                    e.AssetType == cls && e.ChangeKind == BuildDiffChangeKind.Modified && e.ContentVerified);
            }

            // Control TextAsset (PathId = 8) is unchanged and verified.
            var control = Assert.Single(fullReport.AssetEntries, e => e.PathId == 8);
            Assert.Equal(BuildDiffChangeKind.Unchanged, control.ChangeKind);
            Assert.True(control.ContentVerified);
        }

        [Fact]
        public void COR02_BuildDiffFullContent_DetectsCrossFileResSChangeAndMarksMissingResSAndMissingFileUnverified()
        {
            using var temp = new TempDirectory("cor02_ress");
            var baseDir = Directory.CreateDirectory(Path.Combine(temp.Path, "baseline")).FullName;
            var targetDir = Directory.CreateDirectory(Path.Combine(temp.Path, "target")).FullName;

            // level0 references a Texture2D whose pixel bytes stream from sharedassets0.assets.resS (different filename prefix!).
            byte[] baseResS = new byte[64];
            byte[] targetResS = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                baseResS[i] = (byte)(i + 1);
                targetResS[i] = (byte)(i + 1);
            }
            targetResS[20] ^= 0xFF; // flip inside texture's streamed range [16..32)

            var texPayload = BuildStreamedTexture2DBinary("StreamedPoster", 2, 2, TextureFormat.RGBA32, streamOffset: 16, streamSize: 16, streamPath: "sharedassets0.assets.resS");
            var levelBytes = BuildMultiClassSerializedFile(
                "2021.3.16f1",
                new[] { (100L, (int)ClassIDType.Texture2D, texPayload) });

            var baseLevelPath = Path.Combine(baseDir, "level0");
            var targetLevelPath = Path.Combine(targetDir, "level0");
            File.WriteAllBytes(baseLevelPath, levelBytes);
            File.WriteAllBytes(targetLevelPath, levelBytes); // byte-identical level0!
            File.WriteAllBytes(Path.Combine(baseDir, "sharedassets0.assets.resS"), baseResS);
            File.WriteAllBytes(Path.Combine(targetDir, "sharedassets0.assets.resS"), targetResS);

            var baseSnap = new[]
            {
                new BuildDiffAssetSnapshot("level0#100", "level0", baseLevelPath, 100L, "StreamedPoster", ClassIDType.Texture2D, "", 0, texPayload.Length)
            };
            var targetSnap = new[]
            {
                new BuildDiffAssetSnapshot("level0#100", "level0", targetLevelPath, 100L, "StreamedPoster", ClassIDType.Texture2D, "", 0, texPayload.Length)
            };

            // Case A: Cross-file .resS change MUST be detected (must NOT falsely take AreContainersIdentical fast path!).
            var crossResSReport = BuildDiffService.CompareAssetSnapshots(
                baseDir, baseSnap, targetDir, targetSnap, null, null, BuildDiffContentCheck.FullContent, CancellationToken.None);
            var texEntry = Assert.Single(crossResSReport.AssetEntries);
            Assert.Equal(BuildDiffChangeKind.Modified, texEntry.ChangeKind);
            Assert.True(texEntry.ContentVerified);
            Assert.Equal(1, crossResSReport.ContentVerifiedAssets);
            Assert.Equal(0, crossResSReport.ContentUnverifiedAssets);

            // Case B: Missing target .resS MUST mark asset Unverified (never falsely Identical!).
            File.Delete(Path.Combine(targetDir, "sharedassets0.assets.resS"));
            var missingResSReport = BuildDiffService.CompareAssetSnapshots(
                baseDir, baseSnap, targetDir, targetSnap, null, null, BuildDiffContentCheck.FullContent, CancellationToken.None);
            var missingEntry = Assert.Single(missingResSReport.AssetEntries);
            Assert.Equal(BuildDiffChangeKind.Unchanged, missingEntry.ChangeKind);
            Assert.False(missingEntry.ContentVerified);
            Assert.Contains("content not verified", missingEntry.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, missingResSReport.ContentVerifiedAssets);
            Assert.Equal(1, missingResSReport.ContentUnverifiedAssets);

            // Case C: File-level verification when source files no longer exist on disk must NOT falsely report "Content changed".
            var ghostBase = new[] { new ScannedFileInfo(Path.Combine(baseDir, "ghost.bundle"), 4096, ProjectFileKind.UnityBundle, 638000000000000000L, 0xABCDUL) };
            var ghostTarget = new[] { new ScannedFileInfo(Path.Combine(targetDir, "ghost.bundle"), 4096, ProjectFileKind.UnityBundle, 638000000000000000L, 0xABCDUL) };
            var ghostReport = BuildDiffService.CompareAssetSnapshots(
                baseDir, Array.Empty<BuildDiffAssetSnapshot>(), targetDir, Array.Empty<BuildDiffAssetSnapshot>(),
                ghostBase, ghostTarget, BuildDiffContentCheck.FullContent, CancellationToken.None);
            var ghostFileEntry = Assert.Single(ghostReport.FileEntries);
            Assert.Equal(BuildDiffChangeKind.Unchanged, ghostFileEntry.ChangeKind);
            Assert.Contains("file content not verified", ghostFileEntry.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content changed", ghostFileEntry.Detail, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void COR02_SnapshotBuildComparator_LabelsMetadataOnlyPartialAndFullContentWithoutMislabeling()
        {
            using var temp = new TempDirectory("cor02_snapshot");
            var baseDir = Directory.CreateDirectory(Path.Combine(temp.Path, "baseline")).FullName;
            var targetDir = Directory.CreateDirectory(Path.Combine(temp.Path, "target")).FullName;

            var baseResS = Enumerable.Repeat((byte)0x33, 32).ToArray();
            var targetResS = Enumerable.Repeat((byte)0x33, 32).ToArray();
            targetResS[4] = 0x77;

            var streamedTex = BuildStreamedTexture2DBinary("IconStreamed", 2, 2, TextureFormat.RGBA32, streamOffset: 0, streamSize: 16, streamPath: "sharedassets0.assets.resS");
            var baseEntries = BuildSevenClassEntries(mutated: false)
                .Append((9L, (int)ClassIDType.Texture2D, streamedTex))
                .ToArray();
            var targetEntries = BuildSevenClassEntries(mutated: true)
                .Append((9L, (int)ClassIDType.Texture2D, streamedTex))
                .ToArray();

            File.WriteAllBytes(Path.Combine(baseDir, "sharedassets0.assets"), BuildMultiClassSerializedFile("2021.3.16f1", baseEntries));
            File.WriteAllBytes(Path.Combine(targetDir, "sharedassets0.assets"), BuildMultiClassSerializedFile("2021.3.16f1", targetEntries));
            File.WriteAllBytes(Path.Combine(baseDir, "sharedassets0.assets.resS"), baseResS);
            File.WriteAllBytes(Path.Combine(targetDir, "sharedassets0.assets.resS"), targetResS);

            // 1. Full content hashes
            var fullBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baseDir, new PortableSnapshotOptions { IncludeContentHashes = true });
            var fullTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, new PortableSnapshotOptions { IncludeContentHashes = true });
            var fullReport = SnapshotBuildComparator.Compare(fullBase, fullTarget);

            Assert.Equal(8, fullReport.ModifiedCount); // 7 mutated classes + 1 mutated streamed Texture2D
            Assert.Equal(1, fullReport.UnchangedContentVerifiedCount); // untouched control TextAsset
            Assert.Equal(0, fullReport.UnchangedMetadataOnlyCount);
            Assert.Equal(9, fullReport.ContentVerifiedAssetsCount);
            Assert.Equal(0, fullReport.ContentUnverifiedAssetsCount);
            Assert.Equal(2, fullReport.ContentVerifiedFilesCount);
            Assert.Equal(0, fullReport.ContentUnverifiedFilesCount);
            Assert.StartsWith("Content verified:", fullReport.ContentScopeNote, StringComparison.Ordinal);
            Assert.All(fullReport.AssetDiffs, d => Assert.True(d.ContentVerified));

            // 2. Metadata-only snapshots: MUST NEVER claim UnchangedContentVerified or ContentVerified == true!
            var metaBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baseDir, new PortableSnapshotOptions { IncludeContentHashes = false });
            var metaTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, new PortableSnapshotOptions { IncludeContentHashes = false });
            var metaReport = SnapshotBuildComparator.Compare(metaBase, metaTarget);

            Assert.Equal(0, metaReport.UnchangedContentVerifiedCount);
            Assert.Equal(0, metaReport.ContentVerifiedAssetsCount);
            Assert.True(metaReport.ContentUnverifiedAssetsCount >= 9);
            Assert.Equal(0, metaReport.ContentVerifiedFilesCount);
            Assert.Equal(2, metaReport.ContentUnverifiedFilesCount);
            Assert.Contains("Content not verified", metaReport.ContentScopeNote, StringComparison.Ordinal);
            Assert.Contains("identical metadata does not prove identical binary content", metaReport.ContentScopeNote, StringComparison.Ordinal);
            Assert.All(metaReport.AssetDiffs, d => Assert.False(d.ContentVerified));
            Assert.All(metaReport.FileDiffs.Where(f => f.ChangeKind == SnapshotFileChangeKind.Unchanged), f =>
            {
                Assert.False(f.ContentVerified);
                Assert.Contains("file content not verified", f.Reason, StringComparison.OrdinalIgnoreCase);
            });

            // 3. Partial content verification: remove target .resS so streamed Texture2D cannot be verified while other assets can!
            File.Delete(Path.Combine(targetDir, "sharedassets0.assets.resS"));
            var partialTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, new PortableSnapshotOptions { IncludeContentHashes = true });
            var partialReport = SnapshotBuildComparator.Compare(fullBase, partialTarget);

            var streamedDiff = Assert.Single(partialReport.AssetDiffs, d => d.BaselineAsset?.PathId == 9L);
            Assert.Equal(SnapshotAssetChangeKind.UnchangedMetadataOnly, streamedDiff.ChangeKind);
            Assert.False(streamedDiff.ContentVerified);
            Assert.Equal(8, partialReport.ContentVerifiedAssetsCount);
            Assert.Equal(1, partialReport.ContentUnverifiedAssetsCount);
            Assert.StartsWith("Partial content verification:", partialReport.ContentScopeNote, StringComparison.Ordinal);
            var summary = partialReport.ToSummaryString();
            Assert.Contains("verified assets=8, unverified assets=1", summary, StringComparison.Ordinal);
            Assert.Contains("Partial content verification:", summary, StringComparison.Ordinal);
        }

        // =====================================================================
        // EXP-02: Standardized ExportReport across ALL exporters
        // =====================================================================

        [Fact]
        public void EXP02_UnityPackageExporterService_ReportsCompletedPartialFailedAndCancelled()
        {
            using var temp = new TempDirectory("exp02_pkg");
            var projectDir = Path.Combine(temp.Path, "UnityProj");
            var assetsDir = Directory.CreateDirectory(Path.Combine(projectDir, "Assets")).FullName;

            var validFile1 = Path.Combine(assetsDir, "Alpha.txt");
            File.WriteAllText(validFile1, "alpha-content");
            File.WriteAllText(validFile1 + ".meta", "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\n");

            var validFile2 = Path.Combine(assetsDir, "Beta.txt");
            File.WriteAllText(validFile2, "beta-content");
            File.WriteAllText(validFile2 + ".meta", "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\n");

            var strayFile = Path.Combine(assetsDir, "NoMeta.txt");
            File.WriteAllText(strayFile, "stray");

            var service = new UnityPackageExporterService();

            // 1. Completed (with 1 skipped stray file recorded cleanly)
            var completedOut = Path.Combine(temp.Path, "completed.unitypackage");
            var completed = service.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
            {
                SourceProjectOrAssetsDirectory = projectDir,
                OutputPackagePath = completedOut
            });
            Assert.True(completed.Success, completed.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Status);
            Assert.False(completed.IsPartial);
            Assert.NotNull(completed.Report);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Report!.Status);
            Assert.Equal(2, completed.Report.ExportedCount);
            Assert.Equal(1, completed.Report.SkippedCount);
            Assert.Equal(0, completed.Report.FailedCount);
            Assert.Contains(completed.Report.Diagnostics, d => d.Code == "PackageMissingMeta" && d.Outcome == ExportItemOutcome.Skipped);

            // 2. Partial (exclusively lock Beta.txt so Alpha.txt still packs cleanly without corrupting TAR!)
            var partialOut = Path.Combine(temp.Path, "partial.unitypackage");
            UnityPackageExportResult partial;
            using (var exclusiveLock = new FileStream(validFile2, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                partial = service.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = projectDir,
                    OutputPackagePath = partialOut
                });
            }
            Assert.True(partial.Success, partial.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Partial, partial.Status);
            Assert.True(partial.IsPartial);
            Assert.Equal(1, partial.TotalEntriesPacked);
            Assert.Equal(1, partial.FailedEntriesCount);
            Assert.NotNull(partial.Report);
            Assert.Equal(ExportOutcomeStatus.Partial, partial.Report!.Status);
            Assert.Equal(1, partial.Report.ExportedCount);
            Assert.Equal(1, partial.Report.FailedCount);
            Assert.Contains(partial.Report.Diagnostics, d => d.Code == "PackageAssetReadError" && d.Outcome == ExportItemOutcome.Failed);
            var inspected = UnityPackageExporterService.InspectUnityPackage(partialOut);
            Assert.True(inspected.IsValid, inspected.ErrorMessage);
            Assert.Equal(1, inspected.AssetCount);

            // 3. Failed (missing source directory)
            var failed = service.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
            {
                SourceProjectOrAssetsDirectory = Path.Combine(temp.Path, "DoesNotExist"),
                OutputPackagePath = Path.Combine(temp.Path, "failed.unitypackage")
            });
            Assert.False(failed.Success);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Status);
            Assert.NotNull(failed.Report);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Report!.Status);
            Assert.Equal(1, failed.Report.FailedCount);
            Assert.Contains(failed.Report.Diagnostics, d => d.Code == "PackageMissingSourceDirectory" && d.Outcome == ExportItemOutcome.Failed);

            // 4. Cancelled
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelledOut = Path.Combine(temp.Path, "cancelled.unitypackage");
            var cancelled = service.ExportFromUnityProjectDirectory(
                new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = projectDir,
                    OutputPackagePath = cancelledOut
                },
                ct: cts.Token);
            Assert.False(cancelled.Success);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Status);
            Assert.NotNull(cancelled.Report);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Report!.Status);
            Assert.Equal(1, cancelled.Report.CancelledCount);
            Assert.False(File.Exists(cancelledOut));
        }

        [Fact]
        public void EXP02_SceneGlbExporter_ReportsCompletedPartialFailedAndCancelled()
        {
            using var temp = new TempDirectory("exp02_sceneglb");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-exp02-glb", "2022.3.40f1");

            var goodMesh = CreateUnitTriangleMesh(sf, 10, "GoodMesh");
            var goodMat = CreateSyntheticMaterial(sf, 11, "GoodMat");

            var goodGo = CreateSyntheticGameObject(sf, 20, "GoodObject", isActive: true, layer: 0);
            var goodTr = CreateSyntheticTransform(sf, 21, goodGo, null, Vector3.Zero);
            var goodMf = CreateSyntheticMeshFilter(sf, 22, goodGo, 0, goodMesh.m_PathID);
            var goodMr = CreateSyntheticMeshRenderer(sf, 23, goodGo, true, new[] { CreatePPtr<Material>(sf, 0, goodMat.m_PathID) });
            goodGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, goodTr.m_PathID),
                CreatePPtr<Component>(sf, 0, goodMf.m_PathID),
                CreatePPtr<Component>(sf, 0, goodMr.m_PathID)
            };

            var badGo = CreateSyntheticGameObject(sf, 30, "BrokenResolverObject", isActive: true, layer: 0);
            var badTr = CreateSyntheticTransform(sf, 31, badGo, null, new Vector3(3f, 0f, 0f));
            var badMf = CreateSyntheticMeshFilter(sf, 32, badGo, 0, 999999L); // external/missing mesh triggers resolver
            var badMr = CreateSyntheticMeshRenderer(sf, 33, badGo, true, new[] { CreatePPtr<Material>(sf, 0, goodMat.m_PathID) });
            badGo.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, badTr.m_PathID),
                CreatePPtr<Component>(sf, 0, badMf.m_PathID),
                CreatePPtr<Component>(sf, 0, badMr.m_PathID)
            };

            var exporter = new SceneGlbExporter();

            // 1. Completed
            var completedPath = Path.Combine(temp.Path, "completed.glb");
            var completed = exporter.ExportScene(
                new[] { goodGo },
                new SceneGlbExportOptions { OutputPath = completedPath, SceneName = "CleanScene", WriteManifest = true });
            Assert.True(completed.Success, completed.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Status);
            Assert.False(completed.IsPartial);
            Assert.NotNull(completed.Report);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Report!.Status);
            Assert.True(completed.Report.ExportedCount >= 1);
            Assert.Equal(0, completed.Report.FailedCount);
            Assert.Equal(0, completed.Report.PartialCount);
            Assert.NotNull(completed.Manifest);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Manifest!.Status);

            // 2. Partial (per-renderer resolver throws on badGo while goodGo exports cleanly, even with WriteManifest = false!)
            var partialPath = Path.Combine(temp.Path, "partial.glb");
            var partial = exporter.ExportScene(
                new[] { goodGo, badGo },
                new SceneGlbExportOptions { OutputPath = partialPath, SceneName = "PartialScene", WriteManifest = false },
                meshResolver: r =>
                {
                    if (r.m_PathID == badMr.m_PathID)
                    {
                        throw new InvalidOperationException("Simulated corrupt mesh read");
                    }
                    return goodMesh;
                });
            Assert.True(partial.Success, partial.ErrorMessage);
            Assert.True(File.Exists(partialPath));
            Assert.Equal(ExportOutcomeStatus.Partial, partial.Status);
            Assert.True(partial.IsPartial);
            Assert.Null(partial.Manifest);
            Assert.NotNull(partial.Report);
            Assert.Equal(ExportOutcomeStatus.Partial, partial.Report!.Status);
            Assert.True(partial.Report.FailedCount >= 1);
            Assert.Contains(partial.Report.Diagnostics, d => d.Code == "MeshResolverError" && d.Outcome == ExportItemOutcome.Failed);

            // 3. Failed (empty root list)
            var failed = exporter.ExportScene(
                Array.Empty<GameObject>(),
                new SceneGlbExportOptions { OutputPath = Path.Combine(temp.Path, "failed.glb"), SceneName = "EmptyScene" });
            Assert.False(failed.Success);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Status);
            Assert.NotNull(failed.Report);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Report!.Status);
            Assert.Equal(1, failed.Report.FailedCount);
            Assert.Contains(failed.Report.Diagnostics, d => d.Code == "SceneExportNoGameObjects");

            // 4. Cancelled
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelledPath = Path.Combine(temp.Path, "cancelled.glb");
            var cancelled = exporter.ExportScene(
                new[] { goodGo },
                new SceneGlbExportOptions { OutputPath = cancelledPath, SceneName = "CancelledScene" },
                cancellationToken: cts.Token);
            Assert.False(cancelled.Success);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Status);
            Assert.NotNull(cancelled.Report);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Report!.Status);
            Assert.Equal(1, cancelled.Report.CancelledCount);
            Assert.False(File.Exists(cancelledPath));
        }

        [Fact]
        public void EXP02_ObjectExportService_ReportsAllFourOutcomesAndContinuesMultiAssetExports()
        {
            using var temp = new TempDirectory("exp02_obj");
            var filePath = Path.Combine(temp.Path, "sample.assets");
            var bytes = SyntheticSerializedFile.BuildTextAssets(
                new[]
                {
                    (1L, "DocOne", "Hello One"),
                    (2L, "DocTwo", "Hello Two")
                },
                out _);
            File.WriteAllBytes(filePath, bytes);

            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles(filePath);
            var sf = Assert.Single(manager.assetsFileList);

            // 1. Completed single export via both Export and ExportWithReport
            var singleDest = Path.Combine(temp.Path, "single_ok");
            var completedReport = ObjectExportService.Export(
                manager,
                new ExportObjectReference(sf, 1L),
                "raw",
                singleDest,
                new ObjectExportOptions());
            Assert.Equal(ExportOutcomeStatus.Completed, completedReport.Status);
            Assert.Equal(1, completedReport.ExportedCount);
            Assert.Equal(0, completedReport.FailedCount);
            Assert.True(File.Exists(Path.Combine(singleDest, "object.bin")));

            // 2. Partial batch export: middle item has nonexistent PathID; items 1 and 3 MUST still export!
            var batchDest = Path.Combine(temp.Path, "batch_partial");
            var batchReport = ObjectExportService.ExportBatchWithReport(
                manager,
                new[]
                {
                    new ExportObjectReference(sf, 1L),
                    new ExportObjectReference(sf, 99999L),
                    new ExportObjectReference(sf, 2L)
                },
                "raw",
                batchDest);
            Assert.Equal(ExportOutcomeStatus.Partial, batchReport.Status);
            Assert.Equal(2, batchReport.ExportedCount);
            Assert.Equal(1, batchReport.FailedCount);
            Assert.Contains(batchReport.Diagnostics, d => d.PathId == 99999L && d.Outcome == ExportItemOutcome.Failed);
            Assert.Equal(2, Directory.GetFiles(batchDest, "object.bin", SearchOption.AllDirectories).Length);

            // 3. Partial split-glb: 2 roots where root 2 throws during GLB conversion; root 1 MUST still export!
            using var splitManager = new AssetsManager { LazyLoading = false };
            var splitSf = CreateSyntheticSerializedFile(splitManager, "CAB-split-partial", "2022.3.40f1");
            var okMesh = CreateUnitTriangleMesh(splitSf, 500, "OkSplitMesh");
            var okMat = CreateSyntheticMaterial(splitSf, 501, "OkSplitMat");
            var okRoot = CreateSyntheticGameObject(splitSf, 510, "OkRoot", isActive: true, layer: 0);
            var okTr = CreateSyntheticTransform(splitSf, 511, okRoot, null, Vector3.Zero);
            var okMf = CreateSyntheticMeshFilter(splitSf, 512, okRoot, 0, okMesh.m_PathID);
            var okMr = CreateSyntheticMeshRenderer(splitSf, 513, okRoot, true, new[] { CreatePPtr<Material>(splitSf, 0, okMat.m_PathID) });
            okRoot.m_Components = new[]
            {
                CreatePPtr<Component>(splitSf, 0, okTr.m_PathID),
                CreatePPtr<Component>(splitSf, 0, okMf.m_PathID),
                CreatePPtr<Component>(splitSf, 0, okMr.m_PathID)
            };

            // Broken root: Mesh has m_VertexCount > 0 and non-null m_SubMeshes, but m_Vertices is null -> throws inside ModelConverter.
            var corruptMesh = CreateSyntheticObject<Mesh>(splitSf, 520, ClassIDType.Mesh);
            corruptMesh.m_Name = "CorruptMesh";
            corruptMesh.m_VertexCount = 3;
            corruptMesh.m_Vertices = null!;
            corruptMesh.m_Indices = new List<uint> { 0, 1, 2 };
            var corruptSubMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            corruptSubMesh.firstByte = 0;
            corruptSubMesh.indexCount = 3;
            corruptSubMesh.topology = GfxPrimitiveType.Triangles;
            corruptSubMesh.vertexCount = 3;
            corruptMesh.m_SubMeshes = new[] { corruptSubMesh };
            var brokenRoot = CreateSyntheticGameObject(splitSf, 530, "BrokenRoot", isActive: true, layer: 0);
            var brokenTr = CreateSyntheticTransform(splitSf, 531, brokenRoot, null, Vector3.Zero);
            var brokenMf = CreateSyntheticMeshFilter(splitSf, 532, brokenRoot, 0, corruptMesh.m_PathID);
            var brokenMr = CreateSyntheticMeshRenderer(splitSf, 533, brokenRoot, true, new[] { CreatePPtr<Material>(splitSf, 0, okMat.m_PathID) });
            brokenRoot.m_Components = new[]
            {
                CreatePPtr<Component>(splitSf, 0, brokenTr.m_PathID),
                CreatePPtr<Component>(splitSf, 0, brokenMf.m_PathID),
                CreatePPtr<Component>(splitSf, 0, brokenMr.m_PathID)
            };

            var splitDest = Path.Combine(temp.Path, "split_partial");
            var splitReport = ObjectExportService.ExportWithReport(
                splitManager,
                new ExportObjectReference(splitSf, okRoot.m_PathID),
                "split-glb",
                splitDest,
                new ObjectExportOptions
                {
                    Roots = new[] { new ExportObjectReference(splitSf, brokenRoot.m_PathID) }
                });
            Assert.Equal(ExportOutcomeStatus.Partial, splitReport.Status);
            Assert.Equal(1, splitReport.ExportedCount);
            Assert.Equal(1, splitReport.FailedCount);
            Assert.Contains(splitReport.Diagnostics, d =>
                d.Code == "SplitGlbExportError"
                && d.PathId == brokenRoot.m_PathID
                && d.Outcome == ExportItemOutcome.Failed);
            Assert.Single(Directory.GetFiles(splitDest, "*.glb"));

            // 4. Failed (unsupported mode for TextAsset + nonexistent bundle extraction)
            var failDest = Path.Combine(temp.Path, "fail_mode");
            var failedReport = ObjectExportService.ExportWithReport(
                manager,
                new ExportObjectReference(sf, 1L),
                "mipmaps",
                failDest,
                new ObjectExportOptions());
            Assert.Equal(ExportOutcomeStatus.Failed, failedReport.Status);
            Assert.Equal(1, failedReport.FailedCount);
            Assert.False(Directory.Exists(failDest));

            var bundleFailed = ObjectExportService.ExtractBundleWithReport(
                Path.Combine(temp.Path, "missing.bundle"),
                Path.Combine(temp.Path, "bundle_fail_out"));
            Assert.Equal(ExportOutcomeStatus.Failed, bundleFailed.Status);
            Assert.Equal(1, bundleFailed.FailedCount);
            Assert.Contains(bundleFailed.Diagnostics, d => d.Code == "BundleExtractionError");

            // 5. Cancelled
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelledReport = ObjectExportService.ExportWithReport(
                manager,
                new ExportObjectReference(sf, 1L),
                "raw",
                Path.Combine(temp.Path, "cancel_out"),
                new ObjectExportOptions(),
                cts.Token);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelledReport.Status);
            Assert.Equal(1, cancelledReport.CancelledCount);

            var bundleCancelled = ObjectExportService.ExtractBundleWithReport(
                filePath,
                Path.Combine(temp.Path, "bundle_cancel_out"),
                cts.Token);
            Assert.Equal(ExportOutcomeStatus.Cancelled, bundleCancelled.Status);
            Assert.Equal(1, bundleCancelled.CancelledCount);
        }

        [Fact]
        public void EXP02_UnityProjectExporterService_ReportsCompletedPartialFailedAndCancelled()
        {
            using var temp = new TempDirectory("exp02_uproj");
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-exp02-proj", "2022.3.40f1");

            var mesh = CreateUnitTriangleMesh(sf, 10, "PropMesh");
            var mat = CreateSyntheticMaterial(sf, 11, "PropMat");
            var go = CreateSyntheticGameObject(sf, 20, "CleanProp", isActive: true, layer: 0);
            var tr = CreateSyntheticTransform(sf, 21, go, null, Vector3.Zero);
            var mf = CreateSyntheticMeshFilter(sf, 22, go, 0, mesh.m_PathID);
            var mr = CreateSyntheticMeshRenderer(sf, 23, go, true, new[] { CreatePPtr<Material>(sf, 0, mat.m_PathID) });
            go.m_Components = new[]
            {
                CreatePPtr<Component>(sf, 0, tr.m_PathID),
                CreatePPtr<Component>(sf, 0, mf.m_PathID),
                CreatePPtr<Component>(sf, 0, mr.m_PathID)
            };

            var service = new UnityProjectExporterService();

            // 1. Completed
            var completed = service.ExportSceneToUnityProject(
                new[] { go },
                new UnityProjectExportOptions
                {
                    OutputDirectory = Path.Combine(temp.Path, "completed"),
                    SceneName = "CleanProject"
                });
            Assert.True(completed.Success, completed.ErrorMessage);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Status);
            Assert.NotNull(completed.Report);
            Assert.Equal(ExportOutcomeStatus.Completed, completed.Report!.Status);
            Assert.Equal(0, completed.Report.FailedCount);
            Assert.Equal(0, completed.Report.PartialCount);

            // 2. Failed (empty root list)
            var failed = service.ExportSceneToUnityProject(
                Array.Empty<GameObject>(),
                new UnityProjectExportOptions
                {
                    OutputDirectory = Path.Combine(temp.Path, "failed"),
                    SceneName = "EmptyProject"
                });
            Assert.False(failed.Success);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Status);
            Assert.NotNull(failed.Report);
            Assert.Equal(ExportOutcomeStatus.Failed, failed.Report!.Status);
            Assert.Equal(1, failed.Report.FailedCount);

            // 3. Cancelled
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelled = service.ExportSceneToUnityProject(
                new[] { go },
                new UnityProjectExportOptions
                {
                    OutputDirectory = Path.Combine(temp.Path, "cancelled"),
                    SceneName = "CancelledProject"
                },
                cancellationToken: cts.Token);
            Assert.False(cancelled.Success);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Status);
            Assert.NotNull(cancelled.Report);
            Assert.Equal(ExportOutcomeStatus.Cancelled, cancelled.Report!.Status);
            Assert.Equal(1, cancelled.Report.CancelledCount);
            Assert.Contains(cancelled.Report.Diagnostics, d => d.Code == "ExportCancelled");
        }

        // =====================================================================
        // Synthetic Fixture Helpers (no local paths, no external assets)
        // =====================================================================

        private enum SampleTmpAlignment
        {
            Left = 1,
            Center = 2,
            Right = 4
        }

        private sealed class TempDirectory : IDisposable
        {
            public string Path { get; }

            public TempDirectory(string prefix)
            {
                Path = Directory.CreateTempSubdirectory($"assetstudio_{prefix}_").FullName;
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        private static (long PathId, int ClassId, byte[] Data)[] BuildSevenClassEntries(bool mutated)
        {
            byte tag = mutated ? (byte)0x5A : (byte)0x41;
            return new[]
            {
                (1L, (int)ClassIDType.MonoBehaviour, BuildMonoBehaviourBinary("ConfigBehaviour", tag)),
                (2L, (int)ClassIDType.Material, BuildZeroSafeBlob("HeroMaterial", mutated ? 2.5f : 1.0f)),
                (3L, (int)ClassIDType.Shader, BuildZeroSafeBlob("CustomSurfaceShader", mutated ? 2.5f : 1.0f)),
                (4L, (int)ClassIDType.Sprite, BuildZeroSafeBlob("HudIconSprite", mutated ? 2.5f : 1.0f)),
                (5L, (int)ClassIDType.AnimationClip, BuildZeroSafeBlob("RunCycleClip", mutated ? 60.0f : 30.0f)),
                (6L, (int)ClassIDType.Font, BuildFontBinary("UiSansFont", mutated ? 24.0f : 16.0f)),
                (7L, (int)ClassIDType.TextAsset, BuildTextAssetBinary("DialogueTable", mutated ? "payload_v2" : "payload_v1")),
                (8L, (int)ClassIDType.TextAsset, BuildTextAssetBinary("ControlTable", "unchanged!"))
            };
        }

        private static byte[] BuildMultiClassSerializedFile(
            string unityVersion,
            (long PathId, int ClassId, byte[] Data)[] entries)
        {
            const int headerSize = 48;
            var distinctClassIds = entries.Select(static e => e.ClassId).Distinct().ToList();
            var classToTypeIndex = new Dictionary<int, int>(distinctClassIds.Count);
            for (int i = 0; i < distinctClassIds.Count; i++)
            {
                classToTypeIndex[distinctClassIds[i]] = i;
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // enableTypeTree = false
            bw.Write(distinctClassIds.Count);
            foreach (var classId in distinctClassIds)
            {
                bw.Write(classId);
                bw.Write(false); // isStrippedType
                bw.Write((short)-1); // scriptTypeIndex
                if (classId == (int)ClassIDType.MonoBehaviour)
                {
                    bw.Write(new byte[16]); // m_ScriptID
                }
                bw.Write(new byte[16]); // m_OldTypeHash
            }

            bw.Write(entries.Length);
            long start = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                while (ms.Position % 4 != 0) bw.Write((byte)0);
                var (pathId, classId, data) = entries[i];
                bw.Write(pathId);
                bw.Write(start);
                bw.Write((uint)data.Length);
                bw.Write(classToTypeIndex[classId]);
                start += (data.Length + 7) & ~7;
            }

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // user information
            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(entries[i].Data);
                while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            }

            bw.Flush();
            var bytes = ms.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static List<BuildDiffAssetSnapshot> BuildDiffSnapshotsFromRawEntries(
            string serializedFileName,
            string originalPath,
            (long PathId, int ClassId, byte[] Data)[] entries)
        {
            var names = new[]
            {
                "ConfigBehaviour", "HeroMaterial", "CustomSurfaceShader", "HudIconSprite",
                "RunCycleClip", "UiSansFont", "DialogueTable", "ControlTable"
            };
            var list = new List<BuildDiffAssetSnapshot>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                var (pathId, classId, data) = entries[i];
                list.Add(new BuildDiffAssetSnapshot(
                    AssetUniqueId: $"{serializedFileName}#{pathId}",
                    SerializedFileName: serializedFileName,
                    OriginalPath: originalPath,
                    PathId: pathId,
                    Name: names[i],
                    Type: ClassIDTypeHelper.FromClassId(classId),
                    Container: $"assets/synthetic/{names[i].ToLowerInvariant()}",
                    ByteStart: 0,
                    ByteSize: data.Length));
            }
            return list;
        }

        private static byte[] BuildMonoBehaviourBinary(string name, byte tailMarker)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(0); bw.Write(0L); // m_GameObject
            bw.Write((byte)1); bw.Write(new byte[3]); // m_Enabled + align
            bw.Write(0); bw.Write(0L); // m_Script
            WriteAlignedString(bw, name);
            var tail = new byte[16];
            Array.Fill(tail, tailMarker);
            bw.Write(tail);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildFontBinary(string name, float lineSpacing)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            bw.Write(lineSpacing);       // m_LineSpacing
            bw.Write(0); bw.Write(0L);   // m_DefaultMaterial
            bw.Write(16f);               // m_FontSize
            bw.Write(0); bw.Write(0L);   // m_Texture
            bw.Write(0);                 // m_AsciiStartOffset
            bw.Write(1f);                // m_Tracking
            bw.Write(0);                 // m_CharacterSpacing
            bw.Write(0);                 // m_CharacterPadding
            bw.Write(0);                 // m_ConvertCase
            bw.Write(0);                 // m_CharacterRects_size = 0
            bw.Write(0);                 // m_KerningValues_size = 0
            bw.Write(1f);                // m_PixelScale
            bw.Write(0);                 // m_FontData_size = 0
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildZeroSafeBlob(string name, float scalarValue)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            bw.Write(new byte[20]); // zero counts so any parser probing counts never reads huge sizes
            bw.Write(scalarValue);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildTextAssetBinary(string name, string text)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, text);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildStreamedTexture2DBinary(
            string name,
            int width,
            int height,
            TextureFormat format,
            long streamOffset,
            uint streamSize,
            string streamPath)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            bw.Write(0); // m_ForcedFallbackFormat
            bw.Write(false); // m_DownscaleFallback
            bw.Write(false); // m_IsAlphaChannelOptional (2020.2+)
            Align4(bw);
            bw.Write(width);
            bw.Write(height);
            bw.Write((int)streamSize); // m_CompleteImageSize
            bw.Write(0); // m_MipsStripped
            bw.Write((int)format);
            bw.Write(1); // m_MipCount
            bw.Write(true);  // m_IsReadable
            bw.Write(false); // m_IsPreProcessed
            bw.Write(false); // m_IgnoreMasterTextureLimit
            bw.Write(false); // m_StreamingMipmaps
            Align4(bw);
            bw.Write(0); // m_StreamingMipmapsPriority
            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension
            // GLTextureSettings
            bw.Write(1); bw.Write(1); bw.Write(0f); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0); // m_LightmapFormat
            bw.Write(0); // m_ColorSpace
            bw.Write(0); // m_PlatformBlob length
            Align4(bw);
            bw.Write(0); // inline image data length = 0 (streamed from .resS)
            Align4(bw);
            bw.Write(streamOffset);
            bw.Write(streamSize);
            WriteAlignedString(bw, streamPath);
            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            Align4(bw);
        }

        private static void Align4(BinaryWriter bw)
        {
            var mod = bw.BaseStream.Position % 4;
            if (mod != 0)
            {
                for (int i = 0; i < 4 - mod; i++) bw.Write((byte)0);
            }
        }

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.reader = new FileReader(fileName, new MemoryStream(Array.Empty<byte>())) { Endian = EndianType.LittleEndian };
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
            var info = new ObjectInfo { m_PathID = pathId, classID = (int)type, typeID = (int)type };
            sf.ObjectInfoDic[pathId] = info;
            sf.m_Objects.Add(info);
            return obj;
        }

        private static AssetStudio.Object CreateSyntheticNativeComponent(SerializedFile sf, long pathId, ClassIDType type)
            => CreateSyntheticObject<AssetStudio.Object>(sf, pathId, type);

        private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : AssetStudio.Object
            => new PPtr<T>(fileId, pathId, sf);

        private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
        {
            var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
            go.m_Name = name;
            go.m_IsActive = isActive;
            go.m_Layer = layer;
            go.m_Tag = 0;
            go.m_Components = Array.Empty<PPtr<Component>>();
            return go;
        }

        private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go, Transform? father, Vector3 pos)
        {
            var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
            tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            tr.m_LocalPosition = pos;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = Vector3.One;
            tr.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            return tr;
        }

        private static RectTransform CreateSyntheticRectTransform(SerializedFile sf, long pathId, GameObject go, Transform? father)
        {
            var rt = CreateSyntheticObject<RectTransform>(sf, pathId, ClassIDType.RectTransform);
            rt.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            rt.m_LocalPosition = Vector3.Zero;
            rt.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            rt.m_LocalScale = Vector3.One;
            rt.m_Father = father != null ? CreatePPtr<Transform>(sf, 0, father.m_PathID) : CreatePPtr<Transform>(sf, 0, 0);
            rt.m_Children = Array.Empty<PPtr<Transform>>();
            rt.m_AnchorMin = new Vector2(0f, 0f);
            rt.m_AnchorMax = new Vector2(1f, 1f);
            rt.m_AnchoredPosition = Vector2.Zero;
            rt.m_SizeDelta = new Vector2(200f, 100f);
            rt.m_Pivot = new Vector2(0.5f, 0.5f);
            return rt;
        }

        private static Camera CreateSyntheticCamera(SerializedFile sf, long pathId, GameObject go)
        {
            var cam = CreateSyntheticObject<Camera>(sf, pathId, ClassIDType.Camera);
            cam.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            cam.m_Enabled = 1;
            cam.m_FieldOfView = 60f;
            cam.m_NearClipPlane = 0.3f;
            cam.m_FarClipPlane = 1000f;
            cam.m_OrthographicSize = 5f;
            cam.m_BackGroundColor = new Color(0.1f, 0.2f, 0.3f, 1f);
            cam.m_NormalizedViewPortRect = new Vector4(0f, 0f, 1f, 1f);
            return cam;
        }

        private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string className, string ns, string assemblyName)
        {
            var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
            ms.m_Name = className;
            ms.m_ClassName = className;
            ms.m_Namespace = ns;
            ms.m_AssemblyName = assemblyName;
            return ms;
        }

        private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject go, MonoScript script, string name)
        {
            var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
            mb.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mb.m_Enabled = 1;
            mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
            mb.m_Name = name;
            return mb;
        }

        private static MeshFilter CreateSyntheticMeshFilter(SerializedFile sf, long pathId, GameObject go, int fileId, long meshPathId)
        {
            var mf = CreateSyntheticObject<MeshFilter>(sf, pathId, ClassIDType.MeshFilter);
            mf.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mf.m_Mesh = CreatePPtr<Mesh>(sf, fileId, meshPathId);
            return mf;
        }

        private static MeshRenderer CreateSyntheticMeshRenderer(SerializedFile sf, long pathId, GameObject go, bool enabled, PPtr<Material>[] materials)
        {
            var mr = CreateSyntheticObject<MeshRenderer>(sf, pathId, ClassIDType.MeshRenderer);
            mr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
            mr.m_Enabled = enabled;
            mr.m_CastShadows = Renderer.ShadowCastingModeOn;
            mr.m_ReceiveShadows = 1;
            mr.m_Materials = materials;
            mr.m_SubsetIndices = Array.Empty<uint>();
            return mr;
        }

        private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name)
        {
            var mat = CreateSyntheticObject<Material>(sf, pathId, ClassIDType.Material);
            mat.m_Name = name;
            mat.m_Shader = CreatePPtr<Shader>(sf, 0, 0);
            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_TexEnvs = Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
                m_Floats = new[] { new KeyValuePair<string, float>("_Metallic", 0.2f), new KeyValuePair<string, float>("_Glossiness", 0.5f) },
                m_Colors = new[] { new KeyValuePair<string, Color>("_Color", new Color(0.8f, 0.7f, 0.6f, 1f)) }
            };
            return mat;
        }

        private static Mesh CreateUnitTriangleMesh(SerializedFile sf, long pathId, string name)
        {
            var mesh = CreateSyntheticObject<Mesh>(sf, pathId, ClassIDType.Mesh);
            mesh.m_Name = name;
            mesh.m_VertexCount = 3;
            mesh.m_Vertices = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            mesh.m_Normals = new[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_UV0 = new[] { 0f, 0f, 1f, 0f, 0f, 1f };
            mesh.m_Indices = new List<uint> { 0, 1, 2 };
            var sub0 = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            sub0.firstByte = 0;
            sub0.indexCount = 3;
            sub0.topology = GfxPrimitiveType.Triangles;
            sub0.firstVertex = 0;
            sub0.vertexCount = 3;
            mesh.m_SubMeshes = new[] { sub0 };
            typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
            typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
            return mesh;
        }

        private static Texture2D CreateSolidRgbaTexture2D(SerializedFile sf, long pathId, string name, byte r, byte g, byte b, byte a)
        {
            var pixels = new byte[4 * 4 * 4];
            for (int i = 0; i < 16; i++)
            {
                pixels[i * 4 + 0] = r;
                pixels[i * 4 + 1] = g;
                pixels[i * 4 + 2] = b;
                pixels[i * 4 + 3] = a;
            }
            var tex = CreateSyntheticObject<Texture2D>(sf, pathId, ClassIDType.Texture2D);
            tex.m_Name = name;
            tex.m_Width = 4;
            tex.m_Height = 4;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = 1;
            tex.m_TextureSettings = new GLTextureSettings();
            tex.image_data = new ResourceReader(pixels);
            return tex;
        }

        private static Sprite CreateSyntheticSprite(SerializedFile sf, long pathId, string name, Texture2D texture)
        {
            var sprite = CreateSyntheticObject<Sprite>(sf, pathId, ClassIDType.Sprite);
            sprite.m_Name = name;
            var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
            rect.x = 0f;
            rect.y = 0f;
            rect.width = texture.m_Width;
            rect.height = texture.m_Height;
            sprite.m_Rect = rect;
            sprite.m_Pivot = new Vector2(0.5f, 0.5f);
            sprite.m_PixelsToUnits = 100f;

            var rd = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
            rd.texture = CreatePPtr<Texture2D>(sf, 0, texture.m_PathID);
            rd.textureRect = rect;
            rd.settingsRaw = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
            sprite.m_RD = rd;
            return sprite;
        }
    }
}
