#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private sealed class ExportedSpriteAsset
    {
        public required Sprite Sprite { get; init; }
        public required string Guid { get; init; }
        public required string SafeName { get; init; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedFontAsset
    {
        public required Font Font { get; init; }
        public required string Guid { get; init; }
        public required string SafeName { get; init; }
        public required string Extension { get; init; }
        public bool Exported { get; set; }
    }

    private sealed class BinaryParticleSystemRendererReader : Renderer
    {
        public BinaryParticleSystemRendererReader(ObjectReader reader) : base(reader)
        {
        }
    }

    private static readonly HashSet<string> NativeComponentHeaderFields = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags",
        "m_CorrespondingSourceObject",
        "m_PrefabInstance",
        "m_PrefabAsset",
        "m_GameObject",
        "serializedVersion"
    };

    /// <summary>
    /// Official stable Unity package script GUIDs (com.unity.ugui + com.unity.textmeshpro)
    /// used with fileID: 11500000 across Unity 2019.2 - 6000.x.
    /// </summary>
    private static readonly Dictionary<string, (string Guid, bool IsTextMeshPro)> OfficialUnityUiScriptGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        // UnityEngine.UI (com.unity.ugui)
        ["UnityEngine.UI.AspectRatioFitter"] = ("86710e43de46f6f4bac7c8e50813a599", false),
        ["UnityEngine.UI.Button"] = ("4e29b1a8efbd4b44bb3f3716e73f07ff", false),
        ["UnityEngine.UI.CanvasScaler"] = ("0cd44c1031e13a943bb63640046fad76", false),
        ["UnityEngine.UI.ContentSizeFitter"] = ("3245ec927659c4140ac4f8d17403cc18", false),
        ["UnityEngine.UI.Dropdown"] = ("0d0b652f32a2cc243917e4028fa0f046", false),
        ["UnityEngine.UI.GraphicRaycaster"] = ("dc42784cf147c0c48a680349fa168899", false),
        ["UnityEngine.UI.GridLayoutGroup"] = ("8a8695521f0d02e499659fee002a26c2", false),
        ["UnityEngine.UI.HorizontalLayoutGroup"] = ("30649d3a9faa99c48a7b1166b86bf2a0", false),
        ["UnityEngine.UI.Image"] = ("fe87c0e1cc204ed48ad3b37840f39efc", false),
        ["UnityEngine.UI.InputField"] = ("d199490a83bb2b844b9695cbf13b01ef", false),
        ["UnityEngine.UI.LayoutElement"] = ("306cc8c2b49d7114eaa3623786fc2126", false),
        ["UnityEngine.UI.Mask"] = ("31a19414c41e5ae4aae2af33fee712f6", false),
        ["UnityEngine.UI.Outline"] = ("e19747de3f5aca642ab2be37e372fb86", false),
        ["UnityEngine.UI.PositionAsUV1"] = ("020ee4c1798a3d243a4b8cbfee6cac2d", false),
        ["UnityEngine.UI.RawImage"] = ("1344c3c82d62a2a41a3576d8abb8e3ea", false),
        ["UnityEngine.UI.RectMask2D"] = ("3312d7739989d2b4e91e6319e9a96d76", false),
        ["UnityEngine.UI.Scrollbar"] = ("2a4db7a114972834c8e4117be1d82ba3", false),
        ["UnityEngine.UI.ScrollRect"] = ("1aa08ab6e0800fa44ae55d278d1423e3", false),
        ["UnityEngine.UI.Selectable"] = ("7a98125502f715b4b83cfb77b434e436", false),
        ["UnityEngine.UI.Shadow"] = ("cfabb0440166ab443bba8876756fdfa9", false),
        ["UnityEngine.UI.Slider"] = ("67db9e8f0e2ae9c40bc1e2b64352a6b4", false),
        ["UnityEngine.UI.Text"] = ("5f7201a12d95ffc409449d95f23cf332", false),
        ["UnityEngine.UI.Toggle"] = ("9085046f02f69544eb97fd06b6048fe2", false),
        ["UnityEngine.UI.ToggleGroup"] = ("2fafe2cfe61f6974895a912c3755e8f1", false),
        ["UnityEngine.UI.VerticalLayoutGroup"] = ("59f8146938fff824cb5fd77236b75775", false),

        // UnityEngine.EventSystems (com.unity.ugui)
        ["UnityEngine.EventSystems.EventSystem"] = ("76c392e42b5098c458856cdf6ecaaaa1", false),
        ["UnityEngine.EventSystems.EventTrigger"] = ("d0b148fe25e99eb48b9724523833bab1", false),
        ["UnityEngine.EventSystems.Physics2DRaycaster"] = ("56666c5a40171f54783dd416a44f42bf", false),
        ["UnityEngine.EventSystems.PhysicsRaycaster"] = ("c49b4cc203aa6414fae5c798d1d0e7d6", false),
        ["UnityEngine.EventSystems.StandaloneInputModule"] = ("4f231c4fb786f3946a6b90b886c48677", false),
        ["UnityEngine.EventSystems.TouchInputModule"] = ("2d49b7c1bcd2e07499844da127be038d", false),

        // TMPro (com.unity.textmeshpro)
        ["TMPro.TextMeshProUGUI"] = ("f4688fdb7df04437aeb418b961361dc5", true),
        ["TMPro.TextMeshPro"] = ("9541d86e2fd84c1d9990edf0852d74ab", true),
        ["TMPro.TMP_Dropdown"] = ("7b743370ac3e4ec2a1668f5455a8ef8a", true),
        ["TMPro.TMP_InputField"] = ("2da0c512f12947e489f739169773d7ca", true),
        ["TMPro.TMP_SelectionCaret"] = ("ca819640f53b48919bf7774744f7f15e", true),
        ["TMPro.TMP_SubMesh"] = ("07994bfe8b0e4adb97d706de5dea48d5", true),
        ["TMPro.TMP_SubMeshUI"] = ("058cba836c1846c3aa1c5fd2e28aea77", true),
        ["TMPro.TMP_FontAsset"] = ("71c1514a6bd24e1e882cebbe1904ce04", true),
        ["TMPro.TMP_SpriteAsset"] = ("84a92b25f83d49b9bc132d206b370281", true),
        ["TMPro.TMP_ColorGradient"] = ("54d21f6ece3b46479f0c328f8c6007e0", true),
        ["TMPro.TMP_StyleSheet"] = ("ab2114bdc8544297b417dfefe9f1e410", true)
    };

    private static bool TryResolveOfficialUnityPackageScriptGuid(
        MonoScript monoScript,
        out string guid,
        out bool isTextMeshPro)
    {
        guid = string.Empty;
        isTextMeshPro = false;

        var className = monoScript.m_ClassName?.Trim();
        if (string.IsNullOrEmpty(className))
        {
            return false;
        }

        var ns = monoScript.m_Namespace?.Trim();
        if (!string.IsNullOrEmpty(ns))
        {
            var fullName = $"{ns}.{className}";
            if (OfficialUnityUiScriptGuids.TryGetValue(fullName, out var exact))
            {
                guid = exact.Guid;
                isTextMeshPro = exact.IsTextMeshPro;
                return true;
            }
        }

        var asm = monoScript.m_AssemblyName?.Trim() ?? string.Empty;
        if (asm.StartsWith("UnityEngine.UI", StringComparison.OrdinalIgnoreCase))
        {
            if (OfficialUnityUiScriptGuids.TryGetValue($"UnityEngine.UI.{className}", out var uiMatch))
            {
                guid = uiMatch.Guid;
                isTextMeshPro = false;
                return true;
            }
            if (OfficialUnityUiScriptGuids.TryGetValue($"UnityEngine.EventSystems.{className}", out var esMatch))
            {
                guid = esMatch.Guid;
                isTextMeshPro = false;
                return true;
            }
        }
        else if (asm.StartsWith("Unity.TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || asm.StartsWith("TextMeshPro", StringComparison.OrdinalIgnoreCase))
        {
            if (OfficialUnityUiScriptGuids.TryGetValue($"TMPro.{className}", out var tmpMatch))
            {
                guid = tmpMatch.Guid;
                isTextMeshPro = true;
                return true;
            }
        }

        return false;
    }

    private static AssetStudio.Object? ResolveExternalOrLocalObject(
        SerializedFile? ownerFile,
        int fileId,
        long pathId,
        ExportState state)
    {
        if (ownerFile == null || pathId == 0 || fileId < 0)
        {
            return null;
        }

        if (state.Options.ObjectResolver != null)
        {
            try
            {
                var custom = state.Options.ObjectResolver(ownerFile, fileId, pathId);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch
            {
            }
        }

        var ptr = new PPtr<AssetStudio.Object>(fileId, pathId, ownerFile);
        if (ptr.TryGet(out var resolved) && resolved != null)
        {
            return resolved;
        }

        if (fileId == 0 && ownerFile.TryGetObject(pathId, out var localObj) && localObj != null)
        {
            return localObj;
        }

        return null;
    }

    private static OrderedDictionary? ReadNativeObjectFields(
        AssetStudio.Object obj,
        ExportState state,
        bool recordDiagnostics = false,
        string? ownerGameObjectName = null)
    {
        if (obj == null)
        {
            return null;
        }

        string assetType = obj.type.ToString();
        string assetName = !string.IsNullOrWhiteSpace(ownerGameObjectName)
            ? ownerGameObjectName
            : $"{assetType}_{obj.m_PathID}";
        string sourceFile = obj.assetsFile?.fileName ?? string.Empty;

        if (state.Options.NativeObjectFieldProvider != null)
        {
            try
            {
                var custom = state.Options.NativeObjectFieldProvider(obj);
                if (custom != null)
                {
                    return custom;
                }
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    state.RecordAssetFailure(
                        assetType,
                        assetName,
                        sourceFile,
                        obj.m_PathID,
                        "NativeObjectFieldProviderError",
                        "nativeFields",
                        $"Custom native field provider failed for {assetType} '{assetName}': {ex.Message}");
                }
            }
        }

        if (obj.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
        {
            try
            {
                return obj.ToType(obj.serializedType.m_Type);
            }
            catch (Exception ex)
            {
                if (recordDiagnostics)
                {
                    state.RecordAssetFailure(
                        assetType,
                        assetName,
                        sourceFile,
                        obj.m_PathID,
                        "NativeObjectTypeTreeParseError",
                        "nativeFields",
                        $"Failed to parse {assetType} TypeTree for '{assetName}': {ex.Message}");
                }
            }
        }

        return null;
    }

    private static ExportedSpriteAsset RegisterSpriteAsset(Sprite sprite, ExportState state)
    {
        if (state.SpritesByRef.TryGetValue(sprite, out var byRef))
        {
            return byRef;
        }

        var sfName = sprite.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, sprite.m_PathID);
        if (sprite.m_PathID != 0 && state.SpritesByKey.TryGetValue(key, out var existing))
        {
            state.SpritesByRef[sprite] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedSpriteFileNames, sprite.m_Name, "Sprite", sprite.m_PathID);
        var guid = ComputeUnityAssetGuid("sprite", sfName, sprite.m_PathID, safeName);
        var asset = new ExportedSpriteAsset
        {
            Sprite = sprite,
            Guid = guid,
            SafeName = safeName
        };

        state.SpritesByRef[sprite] = asset;
        if (sprite.m_PathID != 0)
        {
            state.SpritesByKey[key] = asset;
        }
        state.SpritesToExport.Add(asset);
        return asset;
    }

    private static ExportedFontAsset? RegisterFontAsset(Font font, ExportState state)
    {
        if (font.m_FontData == null || font.m_FontData.Length < 4)
        {
            state.RecordAssetSkipped(
                "Font",
                string.IsNullOrWhiteSpace(font.m_Name) ? $"Font_{font.m_PathID}" : font.m_Name,
                font.assetsFile?.fileName,
                font.m_PathID,
                "FontDataUnavailable",
                "m_FontData",
                $"Font '{font.m_Name ?? $"Font_{font.m_PathID}"}' has no embedded font payload (m_FontData is empty) and cannot be written as .ttf/.otf.");
            return null;
        }

        if (state.FontsByRef.TryGetValue(font, out var byRef))
        {
            return byRef;
        }

        var sfName = font.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, font.m_PathID);
        if (font.m_PathID != 0 && state.FontsByKey.TryGetValue(key, out var existing))
        {
            state.FontsByRef[font] = existing;
            return existing;
        }

        bool isOtf = font.m_FontData[0] == (byte)'O'
            && font.m_FontData[1] == (byte)'T'
            && font.m_FontData[2] == (byte)'T'
            && font.m_FontData[3] == (byte)'O';
        string ext = isOtf ? ".otf" : ".ttf";

        var safeName = state.AllocateUniqueAssetName(state.UsedFontFileNames, font.m_Name, "Font", font.m_PathID);
        var guid = ComputeUnityAssetGuid("font", sfName, font.m_PathID, safeName);
        var asset = new ExportedFontAsset
        {
            Font = font,
            Guid = guid,
            SafeName = safeName,
            Extension = ext
        };

        state.FontsByRef[font] = asset;
        if (font.m_PathID != 0)
        {
            state.FontsByKey[key] = asset;
        }
        state.FontsToExport.Add(asset);
        return asset;
    }

    /// <summary>
    /// Walks parsed MonoBehaviour fields during Pass 1 to discover and register referenced
    /// Sprites, Textures, Fonts, and Materials (e.g. Image.m_Sprite, RawImage.m_Texture, Text.m_FontData.m_Font).
    /// </summary>
    private static void IndexMonoBehaviourReferencedAssets(MonoBehaviour mb, ExportState state)
    {
        var fields = ReadMonoBehaviourFields(mb, state);
        if (fields == null || fields.Count == 0)
        {
            return;
        }

        ScanDictionaryForReferencedAssets(fields, mb.assetsFile, state, depth: 0);
    }

    private static void ScanDictionaryForReferencedAssets(
        IDictionary dict,
        SerializedFile? ownerFile,
        ExportState state,
        int depth)
    {
        int maxDepth = state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64;
        if (depth > maxDepth || ownerFile == null)
        {
            return;
        }

        if (dict.Count == 2 && dict.Contains("m_FileID") && dict.Contains("m_PathID")
            && TryConvertInt(dict["m_FileID"], out int fileId)
            && TryConvertLong(dict["m_PathID"], out long pathId)
            && pathId != 0
            && fileId >= 0)
        {
            var resolved = ResolveExternalOrLocalObject(ownerFile, fileId, pathId, state);
            RegisterDiscoveredReferencedAsset(resolved, state);
            return;
        }

        foreach (DictionaryEntry entry in dict)
        {
            var key = entry.Key?.ToString();
            if (!string.IsNullOrEmpty(key) && MonoBehaviourHeaderFields.Contains(key))
            {
                continue;
            }

            ScanValueForReferencedAssets(entry.Value, ownerFile, state, depth + 1);
        }
    }

    private static void ScanValueForReferencedAssets(
        object? value,
        SerializedFile ownerFile,
        ExportState state,
        int depth)
    {
        int maxDepth = state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64;
        if (value == null || depth > maxDepth)
        {
            return;
        }

        if (value is IDictionary childDict)
        {
            ScanDictionaryForReferencedAssets(childDict, ownerFile, state, depth);
        }
        else if (value is IEnumerable enumerable && value is not string && value is not byte[])
        {
            int maxElements = Math.Max(0, state.Options.MaxYamlCollectionElements);
            int count = 0;
            foreach (var elem in enumerable)
            {
                if (maxElements > 0 && count >= maxElements)
                {
                    break;
                }
                ScanValueForReferencedAssets(elem, ownerFile, state, depth + 1);
                count++;
            }
        }
    }

    private static void RegisterDiscoveredReferencedAsset(AssetStudio.Object? obj, ExportState state)
    {
        if (obj == null)
        {
            return;
        }

        switch (obj)
        {
            case Sprite sprite when state.Options.ExportTextures:
                RegisterSpriteAsset(sprite, state);
                break;
            case Texture2D tex2d when state.Options.ExportTextures:
                RegisterTextureAsset(tex2d, isNormalMap: false, state);
                break;
            case Font font when state.Options.ExportUiComponents:
                RegisterFontAsset(font, state);
                break;
            case Material mat when state.Options.ExportMaterials:
                RegisterMaterialAsset(mat, state);
                break;
            case Mesh mesh when state.Options.ExportMeshes:
                RegisterMeshAsset(mesh, state);
                break;
            case ComputeShader computeShader when state.Options.ExportComputeShaders:
                RegisterComputeShaderAsset(computeShader, state);
                break;
            case AssetStudio.Object rawObj when rawObj.type == ClassIDType.ComputeShader && state.Options.ExportComputeShaders:
                RegisterComputeShaderAsset(rawObj, state);
                break;
            case MonoBehaviour mb when state.Options.ExportUiComponents && (mb.m_GameObject == null || mb.m_GameObject.IsNull):
                TryRegisterReferencedTmpScriptableAsset(mb, state);
                break;
        }
    }

    private static bool TryRegisterReferencedTmpScriptableAsset(MonoBehaviour mb, ExportState state)
    {
        var ms = ResolveMonoScript(mb, state);
        if (ms == null)
        {
            return false;
        }

        var cls = ms.m_ClassName?.Trim() ?? string.Empty;
        if (!string.Equals(cls, "TMP_FontAsset", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cls, "TMP_SpriteAsset", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cls, "TMP_StyleSheet", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cls, "TMP_ColorGradient", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryResolveOfficialUnityPackageScriptGuid(ms, out var officialScriptGuid, out _))
        {
            officialScriptGuid = ComputeMonoScriptGuid(ms.m_AssemblyName, ms.m_Namespace, ms.m_ClassName);
        }

        state.RequiresUguiPackage = true;
        state.RequiresTextMeshProPackage = true;
        RegisterTmpScriptableAsset(mb, cls, officialScriptGuid, state);
        return true;
    }

    private static bool TryRegisterUiOrParticleComponent(
        GameObject go,
        SceneNodeRecord node,
        AssetStudio.Object compObj,
        ExportState state)
    {
        switch (compObj.type)
        {
            case ClassIDType.Canvas when state.Options.ExportUiComponents:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.CanvasCount++;
                state.RequiresUguiPackage = true;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.Canvas,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.CanvasGroup when state.Options.ExportUiComponents:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.CanvasGroupCount++;
                state.RequiresUguiPackage = true;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.CanvasGroup,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.CanvasRenderer when state.Options.ExportUiComponents:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.CanvasRendererCount++;
                state.RequiresUguiPackage = true;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.CanvasRenderer,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.ParticleSystem when state.Options.ExportParticleSystems:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.ParticleSystemCount++;
                state.RequiresParticleSystemModule = true;

                // Index any Mesh, Texture2D, Sprite, Material, or Font referenced across ALL ParticleSystem modules
                // (ShapeModule, UVModule.m_Sprites, TrailModule, NoiseModule, CollisionModule, etc.).
                var psFields = ReadNativeObjectFields(compObj, state);
                if (psFields != null && compObj.assetsFile != null)
                {
                    ScanDictionaryForReferencedAssets(psFields, compObj.assetsFile, state, depth: 0);
                }

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.ParticleSystem,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.ParticleSystemRenderer when state.Options.ExportParticleSystems:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.ParticleSystemRendererCount++;
                state.RequiresParticleSystemModule = true;

                var (mats, mesh, extraMeshes) = ResolveParticleSystemRendererAssets(compObj, go.m_Name ?? string.Empty, state);

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.ParticleSystemRenderer,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    SourceObject = compObj,
                    ResolvedMesh = mesh,
                    ExtraResolvedMeshes = extraMeshes,
                    ResolvedMaterials = mats
                });
                return true;
            }

            default:
                return false;
        }
    }

    private static (List<ExportedMaterialAsset?> Materials, ExportedMeshAsset? Mesh, ExportedMeshAsset?[]? ExtraMeshes) ResolveParticleSystemRendererAssets(
        AssetStudio.Object rendererObj,
        string ownerName,
        ExportState state)
    {
        var materials = new List<ExportedMaterialAsset?>();
        ExportedMeshAsset? exportedMesh = null;
        ExportedMeshAsset?[]? extraMeshes = null;

        ExportedMeshAsset? ResolveParticleMeshSlot(OrderedDictionary fieldsDict, string fieldName)
        {
            if (!state.Options.ExportMeshes || rendererObj.assetsFile == null)
            {
                return null;
            }

            if (fieldsDict[fieldName] is IDictionary meshDict && TryReadPPtrPair(meshDict, out int mfId, out long mpId) && mpId != 0)
            {
                if (ResolveExternalOrLocalObject(rendererObj.assetsFile, mfId, mpId, state) is Mesh resolvedMesh)
                {
                    return RegisterMeshAsset(resolvedMesh, state);
                }

                state.RecordMissingAsset("Mesh", mpId, ResolvePPtrFileName(rendererObj.assetsFile, mfId), ownerName);
            }

            return null;
        }

        var fields = ReadNativeObjectFields(rendererObj, state);
        if (fields != null && rendererObj.assetsFile != null)
        {
            if (state.Options.ExportMaterials && fields["m_Materials"] is IEnumerable matList)
            {
                foreach (var elem in matList)
                {
                    if (elem is IDictionary d && TryReadPPtrPair(d, out int fId, out long pId))
                    {
                        if (pId != 0 && ResolveExternalOrLocalObject(rendererObj.assetsFile, fId, pId, state) is Material mat)
                        {
                            materials.Add(RegisterMaterialAsset(mat, state));
                        }
                        else
                        {
                            materials.Add(null);
                            if (pId != 0)
                            {
                                state.RecordMissingAsset("Material", pId, ResolvePPtrFileName(rendererObj.assetsFile, fId), ownerName);
                            }
                        }
                    }
                }
            }

            exportedMesh = ResolveParticleMeshSlot(fields, "m_Mesh");
            var m1 = ResolveParticleMeshSlot(fields, "m_Mesh1");
            var m2 = ResolveParticleMeshSlot(fields, "m_Mesh2");
            var m3 = ResolveParticleMeshSlot(fields, "m_Mesh3");
            if (m1 != null || m2 != null || m3 != null)
            {
                extraMeshes = new[] { m1, m2, m3 };
            }

            return (materials, exportedMesh, extraMeshes);
        }

        // Stripped TypeTree fallback: parse base Renderer binary layout to recover m_Materials cleanly.
        if (state.Options.ExportMaterials && TryReadBinaryParticleRenderer(rendererObj, out var binRenderer) && binRenderer?.m_Materials != null)
        {
            for (int i = 0; i < binRenderer.m_Materials.Length; i++)
            {
                var matPtr = binRenderer.m_Materials[i];
                Material? resolvedMat = null;
                if (matPtr != null && !matPtr.IsNull)
                {
                    resolvedMat = ResolveExternalOrLocalObject(rendererObj.assetsFile, matPtr.m_FileID, matPtr.m_PathID, state) as Material;
                    if (resolvedMat == null)
                    {
                        matPtr.TryGet(out resolvedMat);
                    }
                }

                if (resolvedMat != null)
                {
                    materials.Add(RegisterMaterialAsset(resolvedMat, state));
                }
                else
                {
                    materials.Add(null);
                    if (matPtr != null && !matPtr.IsNull)
                    {
                        state.RecordMissingAsset("Material", matPtr.m_PathID, ResolvePPtrFileName(rendererObj.assetsFile, matPtr.m_FileID), ownerName);
                    }
                }
            }
        }

        return (materials, exportedMesh, extraMeshes);
    }

    private static bool TryReadBinaryParticleRenderer(AssetStudio.Object rendererObj, out BinaryParticleSystemRendererReader? parsed)
    {
        parsed = null;
        var sf = rendererObj.assetsFile;
        if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(rendererObj.m_PathID, out var info) || info == null)
        {
            return false;
        }

        try
        {
            using var cloned = sf.reader.Clone();
            var fresh = new ObjectReader(cloned, sf, info);
            parsed = new BinaryParticleSystemRendererReader(fresh);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // Pass 2 Writers: Packages/manifest.json, Sprites (.png + Sprite .meta), Fonts
    // =========================================================================

    private static void WritePackagesManifestJson(string rootDirWithSep, string packagesDir, ExportState state)
    {
        var manifestPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(packagesDir, "manifest.json"));

        var deps = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["com.unity.modules.animation"] = "1.0.0",
            ["com.unity.modules.audio"] = "1.0.0",
            ["com.unity.modules.imageconversion"] = "1.0.0",
            ["com.unity.modules.imgui"] = "1.0.0",
            ["com.unity.modules.jsonserialize"] = "1.0.0",
            ["com.unity.modules.particlesystem"] = "1.0.0",
            ["com.unity.modules.physics"] = "1.0.0",
            ["com.unity.modules.terrain"] = "1.0.0",
            ["com.unity.modules.ui"] = "1.0.0",
            ["com.unity.modules.uielements"] = "1.0.0",
            ["com.unity.ugui"] = "1.0.0"
        };

        // Preserve any already-declared packages when exporting multiple scenes/prefabs into the same project folder.
        if (File.Exists(manifestPath))
        {
            try
            {
                using var existingDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (existingDoc.RootElement.TryGetProperty("dependencies", out var existingDeps)
                    && existingDeps.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var prop in existingDeps.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        {
                            deps[prop.Name] = prop.Value.GetString()!;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (state.RequiresTextMeshProPackage || state.RequiresUguiPackage)
        {
            deps["com.unity.textmeshpro"] = "3.0.7";
        }

        if (state.RequiresUrpPackage)
        {
            deps["com.unity.render-pipelines.universal"] = ResolveSrpPackageVersion(state.UnityVersion);
        }

        if (state.RequiresHdrpPackage)
        {
            deps["com.unity.render-pipelines.high-definition"] = ResolveSrpPackageVersion(state.UnityVersion);
        }

        using var fs = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("{");
        sw.WriteLine("  \"dependencies\": {");
        int idx = 0;
        foreach (var kv in deps)
        {
            idx++;
            sw.Write("    \"");
            sw.Write(kv.Key);
            sw.Write("\": \"");
            sw.Write(kv.Value);
            sw.Write(idx < deps.Count ? "\"," : "\"");
            sw.WriteLine();
        }
        sw.WriteLine("  }");
        sw.WriteLine("}");
    }

    private static void ExportSprites(ExportState state, string assetsDir, CancellationToken cancellationToken)
    {
        int total = state.SpritesToExport.Count;
        if (total == 0)
        {
            return;
        }

        var spritesDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Sprites"));
        WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "Sprites.meta"), "Sprites");

        // Group sprites by parent SpriteAtlas or Texture2D to maximize SpriteHelper LRU atlas cache hits.
        var groupOrder = new Dictionary<(string SourceFile, bool IsAtlas, long PathId), int>();
        var ordered = new (int Group, int Index, ExportedSpriteAsset Asset)[total];
        for (int i = 0; i < total; i++)
        {
            var asset = state.SpritesToExport[i];
            var key = GetSpriteGroupingKey(asset.Sprite);
            if (!groupOrder.TryGetValue(key, out int group))
            {
                group = groupOrder.Count;
                groupOrder.Add(key, group);
            }
            ordered[i] = (group, i, asset);
        }

        if (groupOrder.Count < total)
        {
            Array.Sort(ordered, static (a, b) =>
            {
                int cmp = a.Group.CompareTo(b.Group);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
        }

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = ordered[i].Asset;
            var pngPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(spritesDir, asset.SafeName + ".png"));
            var metaPath = EnsureConfinedPath(state.RootDirWithSep, pngPath + ".meta");

            try
            {
                using var bmp = DecodeSpriteBitmapForUnityExport(asset.Sprite, state);
                if (bmp == null)
                {
                    state.RecordAssetFailure(
                        "Sprite",
                        asset.Sprite.m_Name ?? asset.SafeName,
                        asset.Sprite.assetsFile?.fileName,
                        asset.Sprite.m_PathID,
                        "SpriteDecodeFailed",
                        asset.SafeName + ".png",
                        $"Sprite '{asset.SafeName}' could not be decoded to an image.");
                    continue;
                }

                using (var fs = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize, FileOptions.SequentialScan))
                {
                    bmp.WriteToStream(fs, ImageFormat.Png);
                }

                WriteSpriteMetaFile(metaPath, asset);
                asset.Exported = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"UnityProjectExporter: failed to export sprite '{asset.SafeName}': {ex.Message}");
                state.RecordAssetFailure(
                    "Sprite",
                    asset.Sprite.m_Name ?? asset.SafeName,
                    asset.Sprite.assetsFile?.fileName,
                    asset.Sprite.m_PathID,
                    "SpriteExportError",
                    asset.SafeName + ".png",
                    $"Failed to export sprite '{asset.SafeName}': {ex.Message}");
            }
            finally
            {
                var memInfo = GC.GetGCMemoryInfo();
                if (memInfo.HighMemoryLoadThresholdBytes > 0
                    && memInfo.MemoryLoadBytes >= memInfo.HighMemoryLoadThresholdBytes - (memInfo.HighMemoryLoadThresholdBytes / 10L))
                {
                    SkiaSharp.SKGraphics.PurgeAllCaches();
                }
            }
        }

        SkiaSharp.SKGraphics.PurgeAllCaches();
    }

    private static (string SourceFile, bool IsAtlas, long PathId) GetSpriteGroupingKey(Sprite sprite)
    {
        if (sprite.m_SpriteAtlas != null && !sprite.m_SpriteAtlas.IsNull)
        {
            return (ResolvePPtrFileName(sprite.assetsFile, sprite.m_SpriteAtlas.m_FileID), true, sprite.m_SpriteAtlas.m_PathID);
        }

        if (sprite.m_RD?.texture != null && !sprite.m_RD.texture.IsNull)
        {
            return (ResolvePPtrFileName(sprite.assetsFile, sprite.m_RD.texture.m_FileID), false, sprite.m_RD.texture.m_PathID);
        }

        return (sprite.assetsFile?.fileName ?? string.Empty, false, 0L);
    }

    private static SkiaSharp.SKBitmap? DecodeSpriteBitmapForUnityExport(Sprite sprite, ExportState state)
    {
        // Ensure Sprite's texture or SpriteAtlas is materialized via ObjectResolver if lazy-loaded.
        if (sprite.m_SpriteAtlas != null && !sprite.m_SpriteAtlas.IsNull)
        {
            _ = ResolveExternalOrLocalObject(sprite.assetsFile, sprite.m_SpriteAtlas.m_FileID, sprite.m_SpriteAtlas.m_PathID, state);
        }

        Texture2D? resolvedTexture = null;
        if (sprite.m_RD?.texture != null && !sprite.m_RD.texture.IsNull)
        {
            resolvedTexture = ResolveExternalOrLocalObject(sprite.assetsFile, sprite.m_RD.texture.m_FileID, sprite.m_RD.texture.m_PathID, state) as Texture2D;
        }

        var cropped = sprite.GetImage();
        if (cropped != null)
        {
            return cropped;
        }

        if (resolvedTexture != null)
        {
            return resolvedTexture.ConvertToImage(flip: true);
        }

        return null;
    }

    private static void WriteSpriteMetaFile(string metaPath, ExportedSpriteAsset asset)
    {
        var sprite = asset.Sprite;
        float ppu = float.IsFinite(sprite.m_PixelsToUnits) && sprite.m_PixelsToUnits > 0.001f
            ? sprite.m_PixelsToUnits
            : 100f;
        float pivotX = float.IsFinite(sprite.m_Pivot.X) ? Math.Clamp(sprite.m_Pivot.X, 0f, 1f) : 0.5f;
        float pivotY = float.IsFinite(sprite.m_Pivot.Y) ? Math.Clamp(sprite.m_Pivot.Y, 0f, 1f) : 0.5f;
        var border = sprite.m_Border;

        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(asset.Guid);
        sw.WriteLine("TextureImporter:");
        sw.WriteLine("  internalIDToNameTable: []");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  serializedVersion: 12");
        sw.WriteLine("  mipmaps:");
        sw.WriteLine("    mipMapMode: 0");
        sw.WriteLine("    enableMipMap: 0");
        sw.WriteLine("    sRGBTexture: 1");
        sw.WriteLine("    linearTexture: 0");
        sw.WriteLine("    fadeOut: 0");
        sw.WriteLine("    borderMipMap: 0");
        sw.WriteLine("    mipMapsPreserveCoverage: 0");
        sw.WriteLine("    alphaTestReferenceValue: 0.5");
        sw.WriteLine("    mipMapFadeDistanceStart: 1");
        sw.WriteLine("    mipMapFadeDistanceEnd: 3");
        sw.WriteLine("  bumpmap:");
        sw.WriteLine("    convertToNormalMap: 0");
        sw.WriteLine("    externalNormalMap: 0");
        sw.WriteLine("    heightScale: 0.25");
        sw.WriteLine("    normalMapFilter: 0");
        sw.WriteLine("  isReadable: 0");
        sw.WriteLine("  streamingMipmaps: 0");
        sw.WriteLine("  streamingMipmapsPriority: 0");
        sw.WriteLine("  vTOnly: 0");
        sw.WriteLine("  ignoreMasterTextureLimit: 0");
        sw.WriteLine("  grayScaleToAlpha: 0");
        sw.WriteLine("  generateCubemap: 6");
        sw.WriteLine("  cubemapConvolution: 0");
        sw.WriteLine("  seamlessCubemap: 0");
        sw.WriteLine("  textureFormat: 1");
        sw.WriteLine("  maxTextureSize: 2048");
        sw.WriteLine("  textureSettings:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    filterMode: 1");
        sw.WriteLine("    aniso: 1");
        sw.WriteLine("    mipBias: 0");
        sw.WriteLine("    wrapU: 1");
        sw.WriteLine("    wrapV: 1");
        sw.WriteLine("    wrapW: 1");
        sw.WriteLine("  nPOTScale: 0");
        sw.WriteLine("  lightmap: 0");
        sw.WriteLine("  compressionQuality: 50");
        sw.WriteLine("  spriteMode: 1");
        sw.WriteLine("  spriteExtrude: 1");
        sw.WriteLine("  spriteMeshType: 1");
        sw.WriteLine("  alignment: 9");
        sw.Write("  spritePivot: {x: ");
        WriteFloat(sw, pivotX, 0.5f);
        sw.Write(", y: ");
        WriteFloat(sw, pivotY, 0.5f);
        sw.WriteLine("}");
        sw.Write("  spritePixelsToUnits: ");
        WriteFloat(sw, ppu, 100f);
        sw.WriteLine();
        sw.Write("  spriteBorder: {x: ");
        WriteFloat(sw, border.X);
        sw.Write(", y: ");
        WriteFloat(sw, border.Y);
        sw.Write(", z: ");
        WriteFloat(sw, border.Z);
        sw.Write(", w: ");
        WriteFloat(sw, border.W);
        sw.WriteLine("}");
        sw.WriteLine("  spriteGenerateFallbackPhysicsShape: 1");
        sw.WriteLine("  alphaUsage: 1");
        sw.WriteLine("  alphaIsTransparency: 1");
        sw.WriteLine("  spriteTessellationDetail: -1");
        sw.WriteLine("  textureType: 8");
        sw.WriteLine("  textureShape: 1");
        sw.WriteLine("  singleChannelComponent: 0");
        sw.WriteLine("  flipbookRows: 1");
        sw.WriteLine("  flipbookColumns: 1");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void ExportFonts(ExportState state, string assetsDir, CancellationToken cancellationToken)
    {
        int total = state.FontsToExport.Count;
        if (total == 0)
        {
            return;
        }

        var fontsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Fonts"));
        WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "Fonts.meta"), "Fonts");

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = state.FontsToExport[i];
            if (asset.Font.m_FontData == null || asset.Font.m_FontData.Length == 0)
            {
                state.RecordAssetSkipped(
                    "Font",
                    asset.Font.m_Name ?? asset.SafeName,
                    asset.Font.assetsFile?.fileName,
                    asset.Font.m_PathID,
                    "FontDataEmpty",
                    asset.SafeName + asset.Extension,
                    $"Font '{asset.SafeName}' had no font binary data and was skipped.");
                continue;
            }

            var fontPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(fontsDir, asset.SafeName + asset.Extension));
            var metaPath = EnsureConfinedPath(state.RootDirWithSep, fontPath + ".meta");
            try
            {
                using (var fs = new FileStream(fontPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize, FileOptions.SequentialScan))
                {
                    fs.Write(asset.Font.m_FontData, 0, asset.Font.m_FontData.Length);
                }
                WriteFontMetaFile(metaPath, asset);
                asset.Exported = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"UnityProjectExporter: failed to export font '{asset.SafeName}': {ex.Message}");
                state.RecordAssetFailure(
                    "Font",
                    asset.Font.m_Name ?? asset.SafeName,
                    asset.Font.assetsFile?.fileName,
                    asset.Font.m_PathID,
                    "FontExportError",
                    asset.SafeName + asset.Extension,
                    $"Failed to export font '{asset.SafeName}': {ex.Message}");
            }
        }
    }

    private static void WriteFontMetaFile(string metaPath, ExportedFontAsset asset)
    {
        int fontSize = asset.Font.m_FontSize > 1f ? (int)MathF.Round(asset.Font.m_FontSize) : 16;
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(asset.Guid);
        sw.WriteLine("TrueTypeFontImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  serializedVersion: 4");
        sw.Write("  fontSize: ");
        WriteInvariant(sw, fontSize);
        sw.WriteLine();
        sw.WriteLine("  forceTextureCase: -2");
        sw.WriteLine("  characterSpacing: 0");
        sw.WriteLine("  characterPadding: 1");
        sw.WriteLine("  includeFontData: 1");
        sw.WriteLine("  fontNames: []");
        sw.WriteLine("  fallbackFontReferences: []");
        sw.WriteLine("  customCharacters: ");
        sw.WriteLine("  fontRenderingMode: 0");
        sw.WriteLine("  ascentCalculationMode: 1");
        sw.WriteLine("  useLegacyBoundsCalculation: 0");
        sw.WriteLine("  shouldRoundAdvanceValue: 1");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    // =========================================================================
    // Native Unity YAML 1.1 Writers: Canvas, CanvasGroup, CanvasRenderer, ParticleSystem(Renderer)
    // =========================================================================

    private static readonly HashSet<string> CanvasKnownFields = new(StringComparer.Ordinal)
    {
        "m_Enabled", "m_RenderMode", "m_Camera", "m_PlaneDistance", "m_PixelPerfect",
        "m_ReceivesEvents", "m_OverrideSorting", "m_OverridePixelPerfect",
        "m_SortingBucketNormalizedSize", "m_AdditionalShaderChannelsFlag",
        "m_SortingLayerID", "m_SortingOrder", "m_TargetDisplay"
    };

    private static readonly HashSet<string> CanvasGroupKnownFields = new(StringComparer.Ordinal)
    {
        "m_Enabled", "m_Alpha", "m_Interactable", "m_BlocksRaycasts", "m_IgnoreParentGroups"
    };

    private static readonly HashSet<string> CanvasRendererKnownFields = new(StringComparer.Ordinal)
    {
        "m_CullTransparentMesh"
    };

    private static readonly HashSet<string> ParticleSystemRendererKnownFields = new(StringComparer.Ordinal)
    {
        "m_Enabled", "m_CastShadows", "m_ReceiveShadows", "m_DynamicOccludee",
        "m_StaticShadowCaster", "m_MotionVectors", "m_LightProbeUsage", "m_ReflectionProbeUsage",
        "m_RayTracingMode", "m_RayTraceProcedural", "m_RenderingLayerMask", "m_RendererPriority",
        "m_Materials", "m_StaticBatchInfo", "m_StaticBatchRoot", "m_ProbeAnchor",
        "m_LightProbeVolumeOverride", "m_ScaleInLightmap", "m_ReceiveGI", "m_PreserveUVs",
        "m_IgnoreNormalsForChartDetection", "m_ImportantGI", "m_StitchLightmapSeams",
        "m_SelectedEditorRenderState", "m_MinimumChartSize", "m_AutoUVMaxDistance",
        "m_AutoUVMaxAngle", "m_LightmapParameters", "m_SortingLayerID", "m_SortingLayer",
        "m_SortingOrder", "m_RenderMode", "m_SortMode", "m_MinParticleSize", "m_MaxParticleSize",
        "m_CameraVelocityScale", "m_VelocityScale", "m_LengthScale", "m_SortingFudge",
        "m_NormalDirection", "m_ShadowBias", "m_RenderAlignment", "m_Pivot", "m_Flip",
        "m_UseCustomVertexStreams", "m_EnableGPUInstancing", "m_ApplyActiveColorSpace",
        "m_AllowRoll", "m_FreeformStretching", "m_RotateWithStretchDirection",
        "m_Mesh", "m_Mesh1", "m_Mesh2", "m_Mesh3", "m_MaskInteraction"
    };

    private static void WriteExtraNativeFields(
        StreamWriter sw,
        OrderedDictionary fields,
        HashSet<string> handledFields,
        in YamlSerializationContext ctx)
    {
        foreach (DictionaryEntry entry in fields)
        {
            var key = entry.Key?.ToString();
            if (string.IsNullOrWhiteSpace(key)
                || NativeComponentHeaderFields.Contains(key)
                || handledFields.Contains(key))
            {
                continue;
            }

            int savedLen = ctx.PushRootSegment(key);
            try
            {
                WriteYamlProperty(sw, key, entry.Value, indentSpaces: 2, depth: 0, ctx);
            }
            finally
            {
                ctx.PopSegment(savedLen);
            }
        }
    }

    private static void WriteCanvasYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"Canvas_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);

        bool enabled = true;
        int renderMode = 0;
        float planeDistance = 100f;
        bool pixelPerfect = false;
        bool receivesEvents = true;
        bool overrideSorting = false;
        bool overridePixelPerfect = false;
        float sortingBucketNormalizedSize = 0f;
        int additionalShaderChannelsFlag = 25;
        int sortingLayerId = 0;
        int sortingOrder = 0;
        int targetDisplay = 0;
        int cameraFileId = 0;
        long cameraPathId = 0;
        bool hasCameraPtr = false;

        if (fields != null)
        {
            enabled = ReadBoolField(fields, "m_Enabled", true);
            renderMode = ReadIntField(fields, "m_RenderMode", 0);
            planeDistance = ReadFloatField(fields, "m_PlaneDistance", 100f);
            pixelPerfect = ReadBoolField(fields, "m_PixelPerfect", false);
            receivesEvents = ReadBoolField(fields, "m_ReceivesEvents", true);
            overrideSorting = ReadBoolField(fields, "m_OverrideSorting", false);
            overridePixelPerfect = ReadBoolField(fields, "m_OverridePixelPerfect", false);
            sortingBucketNormalizedSize = ReadFloatField(fields, "m_SortingBucketNormalizedSize", 0f);
            additionalShaderChannelsFlag = ReadIntField(fields, "m_AdditionalShaderChannelsFlag", 25);
            sortingLayerId = ReadIntField(fields, "m_SortingLayerID", 0);
            sortingOrder = ReadIntField(fields, "m_SortingOrder", 0);
            targetDisplay = ReadIntField(fields, "m_TargetDisplay", 0);
            if (fields["m_Camera"] is IDictionary camDict && TryReadPPtrPair(camDict, out cameraFileId, out cameraPathId))
            {
                hasCameraPtr = true;
            }
        }
        else
        {
            bool recoveredBinary = TryReadBinaryCanvasFields(
                obj,
                ref enabled,
                ref renderMode,
                ref cameraFileId,
                ref cameraPathId,
                ref hasCameraPtr,
                ref planeDistance,
                ref pixelPerfect,
                ref receivesEvents,
                ref overrideSorting,
                ref overridePixelPerfect,
                ref sortingBucketNormalizedSize,
                ref additionalShaderChannelsFlag,
                ref sortingLayerId,
                ref sortingOrder,
                ref targetDisplay);

            state.RecordAssetPartial(
                "Canvas",
                assetName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                recoveredBinary ? "CanvasStrippedTypeTreeBinaryFallback" : "CanvasFieldsUnavailableFallbackDefaults",
                "Canvas",
                recoveredBinary
                    ? $"Canvas '{assetName}' TypeTree was stripped; recovered core fields via binary layout fallback."
                    : $"Canvas '{assetName}' fields were unavailable (stripped TypeTree and unreadable binary payload); emitted Unity defaults.");
        }

        state.YamlFieldPathScratch.Clear();
        var ctx = new YamlSerializationContext(
            assetName,
            "Canvas",
            obj.assetsFile?.fileName ?? string.Empty,
            obj.m_PathID,
            obj.assetsFile,
            state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
            Math.Max(0, state.Options.MaxYamlCollectionElements),
            Math.Max(0, state.Options.MaxYamlByteArrayLength),
            injectParticleStructVersions: false,
            state);

        sw.Write("--- !u!223 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Canvas:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 3");
        sw.Write("  m_RenderMode: ");
        WriteInvariant(sw, Math.Clamp(renderMode, 0, 2));
        sw.WriteLine();
        sw.Write("  m_Camera: ");
        if (hasCameraPtr)
        {
            int savedLen = ctx.PushRootSegment("m_Camera");
            try
            {
                WriteRewrittenPPtr(sw, obj.assetsFile, cameraFileId, cameraPathId, state, ctx);
            }
            finally
            {
                ctx.PopSegment(savedLen);
            }
            sw.WriteLine();
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_PlaneDistance: ");
        WriteFloat(sw, planeDistance, 100f);
        sw.WriteLine();
        sw.Write("  m_PixelPerfect: ");
        sw.WriteLine(pixelPerfect ? "1" : "0");
        sw.Write("  m_ReceivesEvents: ");
        sw.WriteLine(receivesEvents ? "1" : "0");
        sw.Write("  m_OverrideSorting: ");
        sw.WriteLine(overrideSorting ? "1" : "0");
        sw.Write("  m_OverridePixelPerfect: ");
        sw.WriteLine(overridePixelPerfect ? "1" : "0");
        sw.Write("  m_SortingBucketNormalizedSize: ");
        WriteFloat(sw, sortingBucketNormalizedSize);
        sw.WriteLine();
        sw.Write("  m_AdditionalShaderChannelsFlag: ");
        WriteInvariant(sw, additionalShaderChannelsFlag);
        sw.WriteLine();
        sw.Write("  m_SortingLayerID: ");
        WriteInvariant(sw, sortingLayerId);
        sw.WriteLine();
        sw.Write("  m_SortingOrder: ");
        WriteInvariant(sw, sortingOrder);
        sw.WriteLine();
        sw.Write("  m_TargetDisplay: ");
        WriteInvariant(sw, Math.Clamp(targetDisplay, 0, 7));
        sw.WriteLine();

        if (fields != null)
        {
            WriteExtraNativeFields(sw, fields, CanvasKnownFields, ctx);
        }
    }

    private static void WriteCanvasGroupYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"CanvasGroup_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);

        bool enabled = true;
        float alpha = 1f;
        bool interactable = true;
        bool blocksRaycasts = true;
        bool ignoreParentGroups = false;

        if (fields != null)
        {
            enabled = ReadBoolField(fields, "m_Enabled", true);
            alpha = Math.Clamp(ReadFloatField(fields, "m_Alpha", 1f), 0f, 1f);
            interactable = ReadBoolField(fields, "m_Interactable", true);
            blocksRaycasts = ReadBoolField(fields, "m_BlocksRaycasts", true);
            ignoreParentGroups = ReadBoolField(fields, "m_IgnoreParentGroups", false);
        }
        else
        {
            bool recoveredBinary = TryReadBinaryCanvasGroupFields(obj, ref enabled, ref alpha, ref interactable, ref blocksRaycasts, ref ignoreParentGroups);
            state.RecordAssetPartial(
                "CanvasGroup",
                assetName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                recoveredBinary ? "CanvasGroupStrippedTypeTreeBinaryFallback" : "CanvasGroupFieldsUnavailableFallbackDefaults",
                "CanvasGroup",
                recoveredBinary
                    ? $"CanvasGroup '{assetName}' TypeTree was stripped; recovered fields via binary layout fallback."
                    : $"CanvasGroup '{assetName}' fields were unavailable; emitted Unity defaults.");
        }

        sw.Write("--- !u!225 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("CanvasGroup:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.Write("  m_Alpha: ");
        WriteFloat(sw, alpha, 1f);
        sw.WriteLine();
        sw.Write("  m_Interactable: ");
        sw.WriteLine(interactable ? "1" : "0");
        sw.Write("  m_BlocksRaycasts: ");
        sw.WriteLine(blocksRaycasts ? "1" : "0");
        sw.Write("  m_IgnoreParentGroups: ");
        sw.WriteLine(ignoreParentGroups ? "1" : "0");

        if (fields != null)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = new YamlSerializationContext(
                assetName,
                "CanvasGroup",
                obj.assetsFile?.fileName ?? string.Empty,
                obj.m_PathID,
                obj.assetsFile,
                state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
                Math.Max(0, state.Options.MaxYamlCollectionElements),
                Math.Max(0, state.Options.MaxYamlByteArrayLength),
                injectParticleStructVersions: false,
                state);
            WriteExtraNativeFields(sw, fields, CanvasGroupKnownFields, ctx);
        }
    }

    private static void WriteCanvasRendererYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"CanvasRenderer_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);
        bool cullTransparentMesh = true;

        if (fields != null)
        {
            cullTransparentMesh = ReadBoolField(fields, "m_CullTransparentMesh", true);
        }
        else
        {
            bool recoveredBinary = TryReadBinaryCanvasRendererFields(obj, ref cullTransparentMesh);
            state.RecordAssetPartial(
                "CanvasRenderer",
                assetName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                recoveredBinary ? "CanvasRendererStrippedTypeTreeBinaryFallback" : "CanvasRendererFieldsUnavailableFallbackDefaults",
                "m_CullTransparentMesh",
                recoveredBinary
                    ? $"CanvasRenderer '{assetName}' TypeTree was stripped; recovered m_CullTransparentMesh via binary layout fallback."
                    : $"CanvasRenderer '{assetName}' fields were unavailable; emitted default m_CullTransparentMesh=1.");
        }

        sw.Write("--- !u!222 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("CanvasRenderer:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_CullTransparentMesh: ");
        sw.WriteLine(cullTransparentMesh ? "1" : "0");

        if (fields != null)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = new YamlSerializationContext(
                assetName,
                "CanvasRenderer",
                obj.assetsFile?.fileName ?? string.Empty,
                obj.m_PathID,
                obj.assetsFile,
                state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
                Math.Max(0, state.Options.MaxYamlCollectionElements),
                Math.Max(0, state.Options.MaxYamlByteArrayLength),
                injectParticleStructVersions: false,
                state);
            WriteExtraNativeFields(sw, fields, CanvasRendererKnownFields, ctx);
        }
    }

    private static void WriteParticleSystemYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"ParticleSystem_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);

        sw.Write("--- !u!198 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("ParticleSystem:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.WriteLine("  serializedVersion: 8");

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = new YamlSerializationContext(
                assetName,
                "ParticleSystem",
                obj.assetsFile?.fileName ?? string.Empty,
                obj.m_PathID,
                obj.assetsFile,
                state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
                Math.Max(0, state.Options.MaxYamlCollectionElements),
                Math.Max(0, state.Options.MaxYamlByteArrayLength),
                injectParticleStructVersions: true,
                state);

            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key))
                {
                    continue;
                }

                int savedLen = ctx.PushRootSegment(key);
                try
                {
                    WriteYamlProperty(sw, key, entry.Value, indentSpaces: 2, depth: 0, ctx);
                }
                finally
                {
                    ctx.PopSegment(savedLen);
                }
            }
            return;
        }

        // Stripped TypeTree fallback: emit a valid Unity 2022.3 ParticleSystem YAML skeleton with recovered lengthInSec
        // and explicitly record a structured Partial diagnostic so stripped modules are never silently lost.
        bool recoveredLength = TryReadBinaryParticleLength(obj, out float lengthInSec);
        if (!recoveredLength)
        {
            lengthInSec = 5f;
        }

        state.RecordAssetPartial(
            "ParticleSystem",
            assetName,
            obj.assetsFile?.fileName,
            obj.m_PathID,
            "ParticleSystemStrippedTypeTreeFallback",
            "modules",
            recoveredLength
                ? $"ParticleSystem '{assetName}' TypeTree was stripped or unavailable; emitted default ParticleSystem skeleton with binary-recovered lengthInSec={lengthInSec.ToString(CultureInfo.InvariantCulture)} (module curves/settings could not be serialized)."
                : $"ParticleSystem '{assetName}' TypeTree and binary header were unavailable; emitted default Unity ParticleSystem skeleton.");

        sw.WriteLine("  # [AssetStudio] Stripped TypeTree fallback: emitted default ParticleSystem module skeleton");
        WriteDefaultParticleSystemBody(sw, lengthInSec);
    }

    private static int? GetUnityParticleStructSerializedVersion(string key, IDictionary dict)
    {
        if (dict.Contains("minMaxState") && dict.Contains("scalar")) return 2; // MinMaxCurve
        if (dict.Contains("minMaxState") && (dict.Contains("maxGradient") || dict.Contains("maxColor"))) return 2; // MinMaxGradient
        if (dict.Contains("m_Curve") && dict.Contains("m_PreInfinity")) return 2; // AnimationCurve
        if (dict.Contains("key0") && dict.Contains("ctime0")) return 2; // Gradient
        if (dict.Count == 1 && dict.Contains("rgba")) return 2; // Color32
        return key switch
        {
            "InitialModule" => 5,
            "ShapeModule" => 6,
            "EmissionModule" => 4,
            "SizeModule" => 2,
            "SizeBySpeedModule" => 2,
            "RotationModule" => 2,
            "RotationBySpeedModule" => 2,
            "ColorModule" => 2,
            "ColorBySpeedModule" => 2,
            "VelocityModule" => 2,
            "InheritVelocityModule" => 2,
            "LifetimeByEmitterSpeedModule" => 2,
            "ForceModule" => 2,
            "ClampVelocityModule" => 2,
            "NoiseModule" => 2,
            "ExternalForcesModule" => 2,
            "CollisionModule" => 4,
            "TriggerModule" => 2,
            "SubModule" => 2,
            "UVModule" => 2,
            "LightsModule" => 2,
            "TrailModule" => 2,
            "CustomDataModule" => 2,
            _ => null
        };
    }

    private static void WriteDefaultParticleSystemBody(StreamWriter sw, float lengthInSec)
    {
        sw.Write("  lengthInSec: ");
        WriteFloat(sw, lengthInSec, 5f);
        sw.WriteLine();
        sw.WriteLine("  simulationSpeed: 1");
        sw.WriteLine("  stopAction: 0");
        sw.WriteLine("  cullingMode: 0");
        sw.WriteLine("  ringBufferMode: 0");
        sw.WriteLine("  ringBufferLoopRange: {x: 0, y: 1}");
        sw.WriteLine("  emitterVelocityMode: 0");
        sw.WriteLine("  looping: 1");
        sw.WriteLine("  prewarm: 0");
        sw.WriteLine("  playOnAwake: 1");
        sw.WriteLine("  useUnscaledTime: 0");
        sw.WriteLine("  autoRandomSeed: 1");
        sw.WriteLine("  useRigidbodyForVelocity: 1");
        sw.WriteLine("  startDelay:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    minMaxState: 0");
        sw.WriteLine("    scalar: 0");
        sw.WriteLine("    minScalar: 0");
        sw.WriteLine("  moveWithTransform: 0");
        sw.WriteLine("  scalingMode: 1");
        sw.WriteLine("  randomSeed: 0");
        sw.WriteLine("  InitialModule:");
        sw.WriteLine("    serializedVersion: 5");
        sw.WriteLine("    enabled: 1");
        sw.WriteLine("    startLifetime:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      scalar: 5");
        sw.WriteLine("      minScalar: 0");
        sw.WriteLine("    startSpeed:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      scalar: 5");
        sw.WriteLine("      minScalar: 0");
        sw.WriteLine("    startColor:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      minColor: {r: 1, g: 1, b: 1, a: 1}");
        sw.WriteLine("      maxColor: {r: 1, g: 1, b: 1, a: 1}");
        sw.WriteLine("    startSize:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      scalar: 1");
        sw.WriteLine("      minScalar: 0");
        sw.WriteLine("    maxNumParticles: 1000");
        sw.WriteLine("  ShapeModule:");
        sw.WriteLine("    serializedVersion: 6");
        sw.WriteLine("    enabled: 1");
        sw.WriteLine("    type: 4");
        sw.WriteLine("    angle: 25");
        sw.WriteLine("    length: 5");
        sw.WriteLine("    radius:");
        sw.WriteLine("      value: 1");
        sw.WriteLine("      mode: 0");
        sw.WriteLine("      spread: 0");
        sw.WriteLine("  EmissionModule:");
        sw.WriteLine("    serializedVersion: 4");
        sw.WriteLine("    enabled: 1");
        sw.WriteLine("    rateOverTime:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      scalar: 10");
        sw.WriteLine("      minScalar: 0");
        sw.WriteLine("    rateOverDistance:");
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      minMaxState: 0");
        sw.WriteLine("      scalar: 0");
        sw.WriteLine("      minScalar: 0");
        sw.WriteLine("    m_BurstCount: 0");
        sw.WriteLine("    m_Bursts: []");
    }

    private static void WriteMaterialsListYaml(StreamWriter sw, List<ExportedMaterialAsset?>? materials)
    {
        if (materials == null || materials.Count == 0)
        {
            sw.WriteLine("  m_Materials: []");
            return;
        }

        sw.WriteLine("  m_Materials:");
        for (int i = 0; i < materials.Count; i++)
        {
            var mat = materials[i];
            if (mat != null && mat.Exported)
            {
                sw.Write("  - {fileID: 2100000, guid: ");
                sw.Write(mat.Guid);
                sw.WriteLine(", type: 2}");
            }
            else
            {
                sw.WriteLine("  - {fileID: 0}");
            }
        }
    }

    private static void WriteParticleMeshRefYaml(StreamWriter sw, string fieldName, ExportedMeshAsset? mesh)
    {
        sw.Write("  ");
        sw.Write(fieldName);
        sw.Write(": ");
        if (mesh != null && mesh.Exported)
        {
            sw.Write("{fileID: 4300000, guid: ");
            sw.Write(mesh.Guid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
    }

    private static void WriteParticleSystemRendererYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"ParticleSystemRenderer_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);

        bool enabled = true;
        int castShadows = 0;
        bool receiveShadows = false;
        int dynamicOccludee = 1;
        int staticShadowCaster = 0;
        int motionVectors = 1;
        int lightProbeUsage = 0;
        int reflectionProbeUsage = 0;
        int rayTracingMode = 0;
        int rayTraceProcedural = 0;
        uint renderingLayerMask = 1u;
        int rendererPriority = 0;
        int sortingLayerId = 0;
        int sortingLayer = 0;
        int sortingOrder = 0;
        int renderMode = 0;
        int sortMode = 0;
        float lengthScale = 2f;
        float velocityScale = 0f;
        float cameraVelocityScale = 0f;
        float sortingFudge = 0f;
        float normalDirection = 1f;
        float shadowBias = 0f;
        float minParticleSize = 0f;
        float maxParticleSize = 0.5f;
        int alignment = 0;
        Vector3 pivot = Vector3.Zero;
        Vector3 flip = Vector3.Zero;
        bool useCustomVertexStreams = false;
        bool enableGpuInstancing = false;
        bool applyActiveColorSpace = true;
        bool allowRoll = true;
        bool freeformStretching = false;
        bool rotateWithStretchDirection = false;
        int maskInteraction = 0;

        if (fields != null)
        {
            enabled = ReadBoolField(fields, "m_Enabled", true);
            castShadows = ReadIntField(fields, "m_CastShadows", 0);
            receiveShadows = ReadBoolField(fields, "m_ReceiveShadows", false);
            dynamicOccludee = ReadIntField(fields, "m_DynamicOccludee", 1);
            staticShadowCaster = ReadIntField(fields, "m_StaticShadowCaster", 0);
            motionVectors = ReadIntField(fields, "m_MotionVectors", 1);
            lightProbeUsage = ReadIntField(fields, "m_LightProbeUsage", 0);
            reflectionProbeUsage = ReadIntField(fields, "m_ReflectionProbeUsage", 0);
            rayTracingMode = ReadIntField(fields, "m_RayTracingMode", 0);
            rayTraceProcedural = ReadIntField(fields, "m_RayTraceProcedural", 0);
            int rawMask = ReadIntField(fields, "m_RenderingLayerMask", 1);
            renderingLayerMask = rawMask == 0 ? 1u : unchecked((uint)rawMask);
            rendererPriority = ReadIntField(fields, "m_RendererPriority", 0);
            sortingLayerId = ReadIntField(fields, "m_SortingLayerID", 0);
            sortingLayer = ReadIntField(fields, "m_SortingLayer", 0);
            sortingOrder = ReadIntField(fields, "m_SortingOrder", 0);
            renderMode = ReadIntField(fields, "m_RenderMode", 0);
            sortMode = ReadIntField(fields, "m_SortMode", 0);
            lengthScale = ReadFloatField(fields, "m_LengthScale", 2f);
            velocityScale = ReadFloatField(fields, "m_VelocityScale", 0f);
            cameraVelocityScale = ReadFloatField(fields, "m_CameraVelocityScale", 0f);
            sortingFudge = ReadFloatField(fields, "m_SortingFudge", 0f);
            normalDirection = ReadFloatField(fields, "m_NormalDirection", 1f);
            shadowBias = ReadFloatField(fields, "m_ShadowBias", 0f);
            minParticleSize = ReadFloatField(fields, "m_MinParticleSize", 0f);
            maxParticleSize = ReadFloatField(fields, "m_MaxParticleSize", 0.5f);
            alignment = ReadIntField(fields, "m_RenderAlignment", 0);
            if (fields["m_Pivot"] is Vector3 pv)
            {
                pivot = pv;
            }
            else if (fields["m_Pivot"] is IDictionary pd)
            {
                pivot = new Vector3(
                    ReadFloatField(pd, "x", 0f),
                    ReadFloatField(pd, "y", 0f),
                    ReadFloatField(pd, "z", 0f));
            }
            if (fields["m_Flip"] is Vector3 fv)
            {
                flip = fv;
            }
            else if (fields["m_Flip"] is IDictionary fd)
            {
                flip = new Vector3(
                    ReadFloatField(fd, "x", 0f),
                    ReadFloatField(fd, "y", 0f),
                    ReadFloatField(fd, "z", 0f));
            }
            useCustomVertexStreams = ReadBoolField(fields, "m_UseCustomVertexStreams", false);
            enableGpuInstancing = ReadBoolField(fields, "m_EnableGPUInstancing", false);
            applyActiveColorSpace = ReadBoolField(fields, "m_ApplyActiveColorSpace", true);
            allowRoll = ReadBoolField(fields, "m_AllowRoll", true);
            freeformStretching = ReadBoolField(fields, "m_FreeformStretching", false);
            rotateWithStretchDirection = ReadBoolField(fields, "m_RotateWithStretchDirection", false);
            maskInteraction = ReadIntField(fields, "m_MaskInteraction", 0);
        }
        else if (TryReadBinaryParticleRenderer(obj, out var bin) && bin != null)
        {
            enabled = bin.m_Enabled;
            castShadows = bin.m_CastShadows;
            receiveShadows = bin.m_ReceiveShadows != 0;
            sortingLayer = bin.m_SortingLayer;
            sortingOrder = bin.m_SortingOrder;
            renderingLayerMask = bin.m_RenderingLayerMask == 0 ? 1u : bin.m_RenderingLayerMask;
            rendererPriority = bin.m_RendererPriority;

            state.RecordAssetPartial(
                "ParticleSystemRenderer",
                assetName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                "ParticleSystemRendererStrippedTypeTreeBinaryFallback",
                "ParticleSystemRenderer",
                $"ParticleSystemRenderer '{assetName}' TypeTree was stripped; recovered base Renderer fields via binary fallback (particle-specific renderer settings defaulted).");
        }
        else
        {
            state.RecordAssetPartial(
                "ParticleSystemRenderer",
                assetName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                "ParticleSystemRendererFieldsUnavailableFallbackDefaults",
                "ParticleSystemRenderer",
                $"ParticleSystemRenderer '{assetName}' fields were unavailable (stripped TypeTree and unreadable binary payload); emitted Unity defaults.");
        }

        sw.Write("--- !u!199 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("ParticleSystemRenderer:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.Write("  m_CastShadows: ");
        WriteInvariant(sw, castShadows);
        sw.WriteLine();
        sw.Write("  m_ReceiveShadows: ");
        sw.WriteLine(receiveShadows ? "1" : "0");
        sw.Write("  m_DynamicOccludee: ");
        WriteInvariant(sw, dynamicOccludee);
        sw.WriteLine();
        sw.Write("  m_StaticShadowCaster: ");
        WriteInvariant(sw, staticShadowCaster);
        sw.WriteLine();
        sw.Write("  m_MotionVectors: ");
        WriteInvariant(sw, motionVectors);
        sw.WriteLine();
        sw.Write("  m_LightProbeUsage: ");
        WriteInvariant(sw, lightProbeUsage);
        sw.WriteLine();
        sw.Write("  m_ReflectionProbeUsage: ");
        WriteInvariant(sw, reflectionProbeUsage);
        sw.WriteLine();
        sw.Write("  m_RayTracingMode: ");
        WriteInvariant(sw, rayTracingMode);
        sw.WriteLine();
        sw.Write("  m_RayTraceProcedural: ");
        WriteInvariant(sw, rayTraceProcedural);
        sw.WriteLine();
        sw.Write("  m_RenderingLayerMask: ");
        WriteInvariant(sw, renderingLayerMask);
        sw.WriteLine();
        sw.Write("  m_RendererPriority: ");
        WriteInvariant(sw, rendererPriority);
        sw.WriteLine();
        WriteMaterialsListYaml(sw, comp.ResolvedMaterials);
        sw.WriteLine("  m_StaticBatchInfo:");
        sw.WriteLine("    firstSubMesh: 0");
        sw.WriteLine("    subMeshCount: 0");
        sw.WriteLine("  m_StaticBatchRoot: {fileID: 0}");
        sw.WriteLine("  m_ProbeAnchor: {fileID: 0}");
        sw.WriteLine("  m_LightProbeVolumeOverride: {fileID: 0}");
        sw.WriteLine("  m_ScaleInLightmap: 1");
        sw.WriteLine("  m_ReceiveGI: 1");
        sw.WriteLine("  m_PreserveUVs: 0");
        sw.WriteLine("  m_IgnoreNormalsForChartDetection: 0");
        sw.WriteLine("  m_ImportantGI: 0");
        sw.WriteLine("  m_StitchLightmapSeams: 1");
        sw.WriteLine("  m_SelectedEditorRenderState: 3");
        sw.WriteLine("  m_MinimumChartSize: 4");
        sw.WriteLine("  m_AutoUVMaxDistance: 0.5");
        sw.WriteLine("  m_AutoUVMaxAngle: 89");
        sw.WriteLine("  m_LightmapParameters: {fileID: 0}");
        sw.Write("  m_SortingLayerID: ");
        WriteInvariant(sw, sortingLayerId);
        sw.WriteLine();
        sw.Write("  m_SortingLayer: ");
        WriteInvariant(sw, sortingLayer);
        sw.WriteLine();
        sw.Write("  m_SortingOrder: ");
        WriteInvariant(sw, sortingOrder);
        sw.WriteLine();
        sw.WriteLine("  serializedVersion: 2");
        sw.Write("  m_RenderMode: ");
        WriteInvariant(sw, renderMode);
        sw.WriteLine();
        sw.Write("  m_SortMode: ");
        WriteInvariant(sw, sortMode);
        sw.WriteLine();
        sw.Write("  m_MinParticleSize: ");
        WriteFloat(sw, minParticleSize);
        sw.WriteLine();
        sw.Write("  m_MaxParticleSize: ");
        WriteFloat(sw, maxParticleSize, 0.5f);
        sw.WriteLine();
        sw.Write("  m_CameraVelocityScale: ");
        WriteFloat(sw, cameraVelocityScale);
        sw.WriteLine();
        sw.Write("  m_VelocityScale: ");
        WriteFloat(sw, velocityScale);
        sw.WriteLine();
        sw.Write("  m_LengthScale: ");
        WriteFloat(sw, lengthScale, 2f);
        sw.WriteLine();
        sw.Write("  m_SortingFudge: ");
        WriteFloat(sw, sortingFudge);
        sw.WriteLine();
        sw.Write("  m_NormalDirection: ");
        WriteFloat(sw, normalDirection, 1f);
        sw.WriteLine();
        sw.Write("  m_ShadowBias: ");
        WriteFloat(sw, shadowBias);
        sw.WriteLine();
        sw.Write("  m_RenderAlignment: ");
        WriteInvariant(sw, alignment);
        sw.WriteLine();
        sw.Write("  m_Pivot: {x: ");
        WriteFloat(sw, pivot.X);
        sw.Write(", y: ");
        WriteFloat(sw, pivot.Y);
        sw.Write(", z: ");
        WriteFloat(sw, pivot.Z);
        sw.WriteLine("}");
        sw.Write("  m_Flip: {x: ");
        WriteFloat(sw, flip.X);
        sw.Write(", y: ");
        WriteFloat(sw, flip.Y);
        sw.Write(", z: ");
        WriteFloat(sw, flip.Z);
        sw.WriteLine("}");
        sw.Write("  m_UseCustomVertexStreams: ");
        sw.WriteLine(useCustomVertexStreams ? "1" : "0");
        sw.Write("  m_EnableGPUInstancing: ");
        sw.WriteLine(enableGpuInstancing ? "1" : "0");
        sw.Write("  m_ApplyActiveColorSpace: ");
        sw.WriteLine(applyActiveColorSpace ? "1" : "0");
        sw.Write("  m_AllowRoll: ");
        sw.WriteLine(allowRoll ? "1" : "0");
        sw.Write("  m_FreeformStretching: ");
        sw.WriteLine(freeformStretching ? "1" : "0");
        sw.Write("  m_RotateWithStretchDirection: ");
        sw.WriteLine(rotateWithStretchDirection ? "1" : "0");
        WriteParticleMeshRefYaml(sw, "m_Mesh", comp.ResolvedMesh);
        WriteParticleMeshRefYaml(sw, "m_Mesh1", comp.ExtraResolvedMeshes is { Length: > 0 } ? comp.ExtraResolvedMeshes[0] : null);
        WriteParticleMeshRefYaml(sw, "m_Mesh2", comp.ExtraResolvedMeshes is { Length: > 1 } ? comp.ExtraResolvedMeshes[1] : null);
        WriteParticleMeshRefYaml(sw, "m_Mesh3", comp.ExtraResolvedMeshes is { Length: > 2 } ? comp.ExtraResolvedMeshes[2] : null);
        sw.Write("  m_MaskInteraction: ");
        WriteInvariant(sw, maskInteraction);
        sw.WriteLine();

        if (fields != null)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = new YamlSerializationContext(
                assetName,
                "ParticleSystemRenderer",
                obj.assetsFile?.fileName ?? string.Empty,
                obj.m_PathID,
                obj.assetsFile,
                state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
                Math.Max(0, state.Options.MaxYamlCollectionElements),
                Math.Max(0, state.Options.MaxYamlByteArrayLength),
                injectParticleStructVersions: false,
                state);
            WriteExtraNativeFields(sw, fields, ParticleSystemRendererKnownFields, ctx);
        }
    }

    // =========================================================================
    // Stripped Binary Fallbacks & Field Extraction Helpers
    // =========================================================================

    private static bool TryReadBinaryCanvasFields(
        AssetStudio.Object obj,
        ref bool enabled,
        ref int renderMode,
        ref int cameraFileId,
        ref long cameraPathId,
        ref bool hasCameraPtr,
        ref float planeDistance,
        ref bool pixelPerfect,
        ref bool receivesEvents,
        ref bool overrideSorting,
        ref bool overridePixelPerfect,
        ref float sortingBucketNormalizedSize,
        ref int additionalShaderChannelsFlag,
        ref int sortingLayerId,
        ref int sortingOrder,
        ref int targetDisplay)
    {
        var sf = obj.assetsFile;
        if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) || info == null || info.byteSize == 0)
        {
            return false;
        }

        try
        {
            using var cloned = sf.reader.Clone();
            var r = new ObjectReader(cloned, sf, info);
            r.Reset();
            if (r.platform == BuildTarget.NoTarget) r.ReadUInt32();
            _ = new PPtr<GameObject>(r); // m_GameObject
            enabled = r.ReadByte() != 0;
            r.AlignStream();
            renderMode = Math.Clamp(r.ReadInt32(), 0, 2);
            var camPtr = new PPtr<Camera>(r);
            if (!camPtr.IsNull)
            {
                cameraFileId = camPtr.m_FileID;
                cameraPathId = camPtr.m_PathID;
                hasCameraPtr = true;
            }
            float pd = r.ReadSingle();
            if (float.IsFinite(pd) && pd >= 0.01f && pd <= 100000f) planeDistance = pd;
            pixelPerfect = r.ReadBoolean();
            receivesEvents = r.ReadBoolean();
            overrideSorting = r.ReadBoolean();
            overridePixelPerfect = r.ReadBoolean();
            float bucket = r.ReadSingle();
            if (float.IsFinite(bucket)) sortingBucketNormalizedSize = bucket;
            if (r.version[0] >= 5 && r.version[0] < 2022)
            {
                additionalShaderChannelsFlag = r.ReadInt32();
            }
            else if (r.version[0] >= 2022)
            {
                int v1 = r.ReadInt32();
                if (r.RemainingBytes >= 12)
                {
                    additionalShaderChannelsFlag = r.ReadInt32();
                }
                else
                {
                    additionalShaderChannelsFlag = v1;
                }
            }
            if (r.RemainingBytes >= 8)
            {
                sortingLayerId = r.ReadInt32();
                int order = r.ReadInt16();
                sortingOrder = order;
                targetDisplay = Math.Clamp((int)r.ReadByte(), 0, 7);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBinaryCanvasGroupFields(
        AssetStudio.Object obj,
        ref bool enabled,
        ref float alpha,
        ref bool interactable,
        ref bool blocksRaycasts,
        ref bool ignoreParentGroups)
    {
        var sf = obj.assetsFile;
        if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) || info == null || info.byteSize == 0)
        {
            return false;
        }

        try
        {
            using var cloned = sf.reader.Clone();
            var r = new ObjectReader(cloned, sf, info);
            r.Reset();
            if (r.platform == BuildTarget.NoTarget) r.ReadUInt32();
            _ = new PPtr<GameObject>(r);
            enabled = r.ReadByte() != 0;
            r.AlignStream();
            float a = r.ReadSingle();
            if (float.IsFinite(a)) alpha = Math.Clamp(a, 0f, 1f);
            interactable = r.ReadBoolean();
            blocksRaycasts = r.ReadBoolean();
            ignoreParentGroups = r.ReadBoolean();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBinaryCanvasRendererFields(
        AssetStudio.Object obj,
        ref bool cullTransparentMesh)
    {
        var sf = obj.assetsFile;
        if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) || info == null || info.byteSize == 0)
        {
            return false;
        }

        try
        {
            using var cloned = sf.reader.Clone();
            var r = new ObjectReader(cloned, sf, info);
            r.Reset();
            if (r.platform == BuildTarget.NoTarget) r.ReadUInt32();
            _ = new PPtr<GameObject>(r);
            if (r.RemainingBytes >= 1)
            {
                cullTransparentMesh = r.ReadBoolean();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBinaryParticleLength(AssetStudio.Object obj, out float lengthInSec)
    {
        lengthInSec = 5f;
        var sf = obj.assetsFile;
        if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) || info == null || info.byteSize == 0)
        {
            return false;
        }

        try
        {
            using var cloned = sf.reader.Clone();
            var r = new ObjectReader(cloned, sf, info);
            r.Reset();
            if (r.platform == BuildTarget.NoTarget) r.ReadUInt32();
            _ = new PPtr<GameObject>(r);
            if (r.RemainingBytes >= 4)
            {
                float len = r.ReadSingle();
                if (float.IsFinite(len) && len >= 0.05f && len <= 600f)
                {
                    lengthInSec = len;
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool TryReadPPtrPair(IDictionary dict, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        return dict.Contains("m_FileID")
            && dict.Contains("m_PathID")
            && TryConvertInt(dict["m_FileID"], out fileId)
            && TryConvertLong(dict["m_PathID"], out pathId);
    }

    private static bool ReadBoolField(IDictionary fields, string key, bool fallback)
    {
        if (!fields.Contains(key)) return fallback;
        var val = fields[key];
        return val switch
        {
            bool b => b,
            byte u8 => u8 != 0,
            int i32 => i32 != 0,
            long i64 => i64 != 0,
            _ => fallback
        };
    }

    private static int ReadIntField(IDictionary fields, string key, int fallback)
    {
        if (!fields.Contains(key)) return fallback;
        return TryConvertInt(fields[key], out int v) ? v : fallback;
    }

    private static float ReadFloatField(IDictionary fields, string key, float fallback)
    {
        if (!fields.Contains(key)) return fallback;
        return TryConvertFloat(fields[key], out float v) && float.IsFinite(v) ? v : fallback;
    }
}
