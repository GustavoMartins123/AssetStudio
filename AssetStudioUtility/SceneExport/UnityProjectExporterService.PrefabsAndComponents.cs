#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio;

// =========================================================================
// Public Descriptors & Manifest Models for Prefabs, Variants, Additive Scenes
// =========================================================================

public sealed class UnityPrefabPropertyModification
{
    public long TargetFileId { get; init; }
    public string TargetGuid { get; init; } = string.Empty;
    public int TargetType { get; init; } = 3;
    public required string PropertyPath { get; init; }
    public string Value { get; init; } = string.Empty;
    public long ObjectReferenceFileId { get; init; }
    public string ObjectReferenceGuid { get; init; } = string.Empty;
    public int ObjectReferenceType { get; init; } = 2;
}

public sealed class UnityPrefabObjectRef
{
    public long FileId { get; init; }
    public string Guid { get; init; } = string.Empty;
    public int Type { get; init; } = 3;
}

public sealed class UnityPrefabInstanceDescriptor
{
    public string Name { get; init; } = string.Empty;
    public string SourcePrefabGuid { get; init; } = string.Empty;
    public long SourcePrefabRootFileId { get; init; } = 100100000L;
    public GameObject? SourcePrefabRoot { get; init; }
    public GameObject? InstanceRootGameObject { get; init; }
    public Transform? ParentTransform { get; init; }
    public long? OverrideParentTransformFileId { get; init; }
    public List<UnityPrefabPropertyModification> Modifications { get; init; } = new();
    public List<UnityPrefabObjectRef> RemovedComponents { get; init; } = new();
    public List<UnityPrefabObjectRef> RemovedGameObjects { get; init; } = new();
    public List<GameObject> AddedGameObjects { get; init; } = new();
}

public sealed class UnityPrefabVariantSource
{
    public required string BasePrefabName { get; init; }
    public string BasePrefabGuid { get; init; } = string.Empty;
    public GameObject? BasePrefabRoot { get; init; }
    public List<UnityPrefabPropertyModification> Modifications { get; init; } = new();
    public List<UnityPrefabObjectRef> RemovedComponents { get; init; } = new();
    public List<UnityPrefabObjectRef> RemovedGameObjects { get; init; } = new();
}

public sealed class UnityAdditiveSceneDescriptor
{
    public required string SceneName { get; init; }
    public string ScenePath { get; init; } = string.Empty;
    public required IReadOnlyList<GameObject> RootGameObjects { get; init; }
    public bool IsPrimary { get; init; }
    public bool EnabledInBuildSettings { get; init; } = true;
    public string? ChunkId { get; init; }
    public Vector3? ChunkOrigin { get; init; }
    public IReadOnlyList<UnityPrefabInstanceDescriptor>? PrefabInstances { get; init; }
}

public sealed class UnityAdditiveSceneManifestEntry
{
    public string SceneName { get; init; } = string.Empty;
    public string AssetPath { get; init; } = string.Empty;
    public string Guid { get; init; } = string.Empty;
    public int BuildIndex { get; init; }
    public bool IsPrimary { get; init; }
    public bool EnabledInBuildSettings { get; init; } = true;
    public string? ChunkId { get; init; }
    public float? ChunkOriginX { get; init; }
    public float? ChunkOriginY { get; init; }
    public float? ChunkOriginZ { get; init; }
    public int GameObjects { get; init; }
    public List<string> SharedAssetGuids { get; init; } = new();
}

public sealed partial class UnityProjectExporterService
{
    internal const long NavMeshDataMainObjectFileId = 23800000L;
    internal const long VisualEffectAssetMainObjectFileId = 8926484042661614526L;
    internal const long VisualTreeAssetMainObjectFileId = 9197481963319205126L;
    internal const long StyleSheetMainObjectFileId = 7433441132597879392L;
    internal const long PanelSettingsMainObjectFileId = 11400000L;
    internal const long BuiltInUiDocumentScriptFileId = 19102L;

    private sealed class ExportedPrefabInstanceRecord
    {
        public required long FileId { get; init; }
        public required string SourcePrefabGuid { get; init; }
        public long SourcePrefabRootFileId { get; init; } = 100100000L;
        public long TransformParentFileId { get; set; }
        public Transform? ParentTransform { get; init; }
        public long RootGameObjectFileId { get; set; }
        public GameObject? RootGameObject { get; init; }
        public AssetStudio.Object? SourceObject { get; init; }
        public List<UnityPrefabPropertyModification> Modifications { get; } = new();
        public List<UnityPrefabObjectRef> RemovedComponents { get; } = new();
        public List<UnityPrefabObjectRef> RemovedGameObjects { get; } = new();
        public List<long> AddedGameObjectFileIds { get; } = new();
    }

    private sealed class ExportedNavMeshDataAsset
    {
        public required AssetStudio.Object SourceObject { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedVfxAsset
    {
        public required AssetStudio.Object SourceObject { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public bool Exported { get; set; }
    }

    private enum UiToolkitAssetKind
    {
        PanelSettings,
        VisualTreeAsset,
        StyleSheet
    }

    private sealed class ExportedUiToolkitAsset
    {
        public required UiToolkitAssetKind Kind { get; init; }
        public required AssetStudio.Object SourceObject { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public bool Exported { get; set; }
    }

    // =========================================================================
    // Prefab Header Helper (Zero Overhead / Bit-Exact When Node Has No Prefab Link)
    // =========================================================================

    private static void WritePrefabHeaderFields(StreamWriter sw, SceneNodeRecord? node, AssetStudio.Object? componentSource = null)
    {
        if (node == null || !node.PrefabInstanceFileId.HasValue || node.PrefabInstanceFileId.Value <= 0)
        {
            sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
            sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
            return;
        }

        long sourceFileId = componentSource != null
            ? (componentSource.m_PathID != 0 ? Math.Abs(componentSource.m_PathID) : 0L)
            : node.CorrespondingSourceFileId;

        if (!string.IsNullOrEmpty(node.CorrespondingSourceGuid) && sourceFileId > 0)
        {
            sw.Write("  m_CorrespondingSourceObject: {fileID: ");
            WriteInvariant(sw, sourceFileId);
            sw.Write(", guid: ");
            sw.Write(node.CorrespondingSourceGuid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        }

        sw.Write("  m_PrefabInstance: {fileID: ");
        WriteInvariant(sw, node.PrefabInstanceFileId.Value);
        sw.WriteLine("}");

        if (!string.IsNullOrEmpty(node.PrefabAssetGuid))
        {
            sw.Write("  m_PrefabAsset: {fileID: 100100000, guid: ");
            sw.Write(node.PrefabAssetGuid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        }
    }

    // =========================================================================
    // Pass 1 Registration: Remaining Components (Physics, NavMesh, VFX, UI Toolkit, TerrainCollider)
    // =========================================================================

    private static bool TryRegisterExtendedUnityComponent(
        GameObject go,
        SceneNodeRecord node,
        AssetStudio.Object compObj,
        ExportState state)
    {
        switch (compObj.type)
        {
            case ClassIDType.TerrainCollider when state.Options.ExportColliders || state.Options.ExportTerrains:
            {
                if (state.Options.TerrainExportMode != UnityTerrainExportMode.NativeTerrainData && !state.Options.ExportPhysicsComponents)
                {
                    return false;
                }

                // Preserve byte-exact compatibility with legacy ConvertedMesh roundtrip scenes unless TerrainCollider is present.
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.ColliderCount++;

                ExportedNativeTerrainAsset? linkedNativeTerrain = null;
                for (int i = 0; i < node.Components.Count; i++)
                {
                    if (node.Components[i].ResolvedNativeTerrain != null)
                    {
                        linkedNativeTerrain = node.Components[i].ResolvedNativeTerrain;
                        break;
                    }
                }

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.TerrainCollider,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = compObj,
                    ResolvedNativeTerrain = linkedNativeTerrain
                });
                return true;
            }

            case ClassIDType.Rigidbody when state.Options.ExportPhysicsComponents:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.RigidbodyCount++;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.Rigidbody,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.FixedJoint when state.Options.ExportPhysicsComponents:
            case ClassIDType.HingeJoint when state.Options.ExportPhysicsComponents:
            case ClassIDType.SpringJoint when state.Options.ExportPhysicsComponents:
            case ClassIDType.CharacterJoint when state.Options.ExportPhysicsComponents:
            case ClassIDType.ConfigurableJoint when state.Options.ExportPhysicsComponents:
            {
                var kind = compObj.type switch
                {
                    ClassIDType.FixedJoint => ExportedComponentKind.FixedJoint,
                    ClassIDType.HingeJoint => ExportedComponentKind.HingeJoint,
                    ClassIDType.SpringJoint => ExportedComponentKind.SpringJoint,
                    ClassIDType.CharacterJoint => ExportedComponentKind.CharacterJoint,
                    _ => ExportedComponentKind.ConfigurableJoint
                };
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.JointCount++;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = kind,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.NavMeshAgent when state.Options.ExportNavigationComponents:
            case ClassIDType.NavMeshObstacle when state.Options.ExportNavigationComponents:
            case ClassIDType.OffMeshLink when state.Options.ExportNavigationComponents:
            {
                var kind = compObj.type switch
                {
                    ClassIDType.NavMeshAgent => ExportedComponentKind.NavMeshAgent,
                    ClassIDType.NavMeshObstacle => ExportedComponentKind.NavMeshObstacle,
                    _ => ExportedComponentKind.OffMeshLink
                };
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.NavMeshComponentCount++;
                state.RequiresAiNavigationPackage = true;
                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = kind,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = compObj
                });
                return true;
            }

            case ClassIDType.VisualEffect when state.Options.ExportVfxGraphComponents:
            {
                var compId = state.AllocateFileId();
                state.RegisterLocalObject(compObj, compId);
                state.VisualEffectCount++;
                state.RequiresVfxGraphPackage = true;

                ExportedVfxAsset? vfxAsset = null;
                var fields = ReadNativeObjectFields(compObj, state);
                if (fields != null && compObj.assetsFile != null)
                {
                    if (fields["m_Asset"] is IDictionary assetDict && TryReadPPtrPair(assetDict, out int fId, out long pId) && pId != 0)
                    {
                        var resolved = ResolveExternalOrLocalObject(compObj.assetsFile, fId, pId, state);
                        if (resolved != null)
                        {
                            vfxAsset = RegisterVfxAsset(resolved, state);
                        }
                        else
                        {
                            state.RecordMissingAsset("VisualEffectAsset", pId, ResolvePPtrFileName(compObj.assetsFile, fId), go.m_Name ?? string.Empty);
                        }
                    }

                    // Index textures/meshes/materials inside m_PropertySheet.m_NamedObject
                    ScanDictionaryForReferencedAssets(fields, compObj.assetsFile, state, depth: 0);
                }

                node.Components.Add(new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.VisualEffect,
                    FileId = compId,
                    OwnerGameObjectFileId = node.GameObjectFileId,
                    OwnerGameObjectName = go.m_Name ?? string.Empty,
                    OwnerNode = node,
                    SourceObject = compObj,
                    ResolvedVfxAsset = vfxAsset
                });
                return true;
            }

            default:
                return false;
        }
    }

    // =========================================================================
    // Pass 1 Discovery: NavMeshData, PrefabInstances, UI Toolkit Assets
    // =========================================================================

    private static void DiscoverSceneLevelExtendedAssets(
        IReadOnlyList<GameObject> rootGameObjects,
        ExportState state,
        CancellationToken cancellationToken)
    {
        var touchedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rootGameObjects.Count; i++)
        {
            if (rootGameObjects[i]?.assetsFile != null)
            {
                touchedFiles.Add(rootGameObjects[i].assetsFile);
            }
        }

        // 1) Discover NavMeshData in touched serialized files (or explicit options.NavMeshDataObjects).
        if (state.Options.ExportNavigationComponents)
        {
            if (state.Options.NavMeshDataObjects != null)
            {
                for (int i = 0; i < state.Options.NavMeshDataObjects.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var navObj = state.Options.NavMeshDataObjects[i];
                    if (navObj != null)
                    {
                        var registered = RegisterNavMeshDataAsset(navObj, state);
                        state.PrimaryNavMeshData ??= registered;
                    }
                }
            }

            foreach (var sf in touchedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < sf.Objects.Count; i++)
                {
                    var obj = sf.Objects[i];
                    if (obj != null && obj.type == ClassIDType.NavMeshData)
                    {
                        var registered = RegisterNavMeshDataAsset(obj, state);
                        state.PrimaryNavMeshData ??= registered;
                    }
                }
            }
        }

        // 2) Discover serialized PrefabInstance (ClassID 1001) objects in touched files + explicit descriptors.
        if (state.Options.ExportPrefabInstances)
        {
            foreach (var sf in touchedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < sf.Objects.Count; i++)
                {
                    var obj = sf.Objects[i];
                    if (obj != null && obj.type == ClassIDType.PrefabInstance)
                    {
                        RegisterSerializedPrefabInstance(obj, state);
                    }
                }
            }

            if (state.Options.PrefabInstances is { Count: > 0 } descriptors)
            {
                for (int i = 0; i < descriptors.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RegisterDescriptorPrefabInstance(descriptors[i], state);
                }
            }

            if (state.PrefabRootObject != null && state.Options.PrefabVariantSource != null)
            {
                RegisterPrefabVariantRoot(state.PrefabRootObject, state.Options.PrefabVariantSource, state);
            }
        }

        // 3) Discover standalone UI Toolkit ScriptableObject MonoBehaviours (PanelSettings, VisualTreeAsset, StyleSheet) in touched files.
        if (state.Options.ExportUiToolkitComponents)
        {
            foreach (var sf in touchedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < sf.Objects.Count; i++)
                {
                    if (sf.Objects[i] is MonoBehaviour mb && (mb.m_GameObject == null || mb.m_GameObject.IsNull))
                    {
                        TryRegisterDiscoveredUiToolkitMonoBehaviourAsset(mb, state);
                    }
                }
            }
        }
    }

    private static bool TryIndexUiToolkitMonoBehaviour(
        MonoBehaviour mb,
        MonoScript? monoScript,
        ExportState state,
        out bool isBuiltInUiDocument)
    {
        isBuiltInUiDocument = false;
        if (!state.Options.ExportUiToolkitComponents)
        {
            return false;
        }

        string className = monoScript?.m_ClassName?.Trim() ?? string.Empty;
        string ns = monoScript?.m_Namespace?.Trim() ?? string.Empty;
        bool isUiDocument = string.Equals(className, "UIDocument", StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(ns) || string.Equals(ns, "UnityEngine.UIElements", StringComparison.OrdinalIgnoreCase));

        if (!isUiDocument)
        {
            return false;
        }

        isBuiltInUiDocument = true;
        state.UiDocumentCount++;
        state.RequiresUiToolkitPackage = true;

        var fields = ReadMonoBehaviourFields(mb, state);
        if (fields == null || mb.assetsFile == null)
        {
            return true;
        }

        TryRegisterUiToolkitFieldAsset(fields, "m_PanelSettings", UiToolkitAssetKind.PanelSettings, mb.assetsFile, state);
        TryRegisterUiToolkitFieldAsset(fields, "sourceAsset", UiToolkitAssetKind.VisualTreeAsset, mb.assetsFile, state);
        TryRegisterUiToolkitFieldAsset(fields, "m_SourceAsset", UiToolkitAssetKind.VisualTreeAsset, mb.assetsFile, state);
        return true;
    }

    private static void TryRegisterUiToolkitFieldAsset(
        IDictionary fields,
        string fieldName,
        UiToolkitAssetKind kind,
        SerializedFile ownerFile,
        ExportState state)
    {
        if (!fields.Contains(fieldName) || fields[fieldName] is not IDictionary pptrDict
            || !TryReadPPtrPair(pptrDict, out int fId, out long pId) || pId == 0)
        {
            return;
        }

        var resolved = ResolveExternalOrLocalObject(ownerFile, fId, pId, state);
        if (resolved != null)
        {
            RegisterUiToolkitAsset(resolved, kind, state);
        }
    }

    private static ExportedNavMeshDataAsset RegisterNavMeshDataAsset(AssetStudio.Object navObj, ExportState state)
    {
        if (state.NavMeshDataByRef.TryGetValue(navObj, out var byRef))
        {
            return byRef;
        }

        var sfName = navObj.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, navObj.m_PathID);
        if (navObj.m_PathID != 0 && state.NavMeshDataByKey.TryGetValue(key, out var existing))
        {
            state.NavMeshDataByRef[navObj] = existing;
            return existing;
        }

        var rawName = navObj is NamedObject no && !string.IsNullOrWhiteSpace(no.m_Name)
            ? no.m_Name
            : $"NavMeshData_{navObj.m_PathID}";
        var safeName = state.AllocateUniqueAssetName(state.UsedNavMeshFileNames, rawName, "NavMeshData", navObj.m_PathID);
        var guid = ComputeUnityAssetGuid("navmeshdata", sfName, navObj.m_PathID, safeName);
        var asset = new ExportedNavMeshDataAsset
        {
            SourceObject = navObj,
            SafeName = safeName,
            Guid = guid
        };

        state.NavMeshDataByRef[navObj] = asset;
        if (navObj.m_PathID != 0)
        {
            state.NavMeshDataByKey[key] = asset;
        }
        state.NavMeshDataToExport.Add(asset);
        state.RequiresAiNavigationPackage = true;
        return asset;
    }

    private static ExportedVfxAsset RegisterVfxAsset(AssetStudio.Object vfxObj, ExportState state)
    {
        if (state.VfxAssetsByRef.TryGetValue(vfxObj, out var byRef))
        {
            return byRef;
        }

        var sfName = vfxObj.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, vfxObj.m_PathID);
        if (vfxObj.m_PathID != 0 && state.VfxAssetsByKey.TryGetValue(key, out var existing))
        {
            state.VfxAssetsByRef[vfxObj] = existing;
            return existing;
        }

        var rawName = vfxObj is NamedObject no && !string.IsNullOrWhiteSpace(no.m_Name)
            ? no.m_Name
            : $"VisualEffect_{vfxObj.m_PathID}";
        var safeName = state.AllocateUniqueAssetName(state.UsedVfxFileNames, rawName, "VFX", vfxObj.m_PathID);
        var guid = ComputeUnityAssetGuid("vfx-asset", sfName, vfxObj.m_PathID, safeName);
        var asset = new ExportedVfxAsset
        {
            SourceObject = vfxObj,
            SafeName = safeName,
            Guid = guid
        };

        state.VfxAssetsByRef[vfxObj] = asset;
        if (vfxObj.m_PathID != 0)
        {
            state.VfxAssetsByKey[key] = asset;
        }
        state.VfxAssetsToExport.Add(asset);
        state.RequiresVfxGraphPackage = true;
        return asset;
    }

    private static ExportedUiToolkitAsset RegisterUiToolkitAsset(
        AssetStudio.Object uiObj,
        UiToolkitAssetKind kind,
        ExportState state)
    {
        if (state.UiToolkitAssetsByRef.TryGetValue(uiObj, out var byRef))
        {
            return byRef;
        }

        var sfName = uiObj.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, uiObj.m_PathID);
        if (uiObj.m_PathID != 0 && state.UiToolkitAssetsByKey.TryGetValue(key, out var existing))
        {
            state.UiToolkitAssetsByRef[uiObj] = existing;
            return existing;
        }

        string fallbackPrefix = kind switch
        {
            UiToolkitAssetKind.VisualTreeAsset => "Document",
            UiToolkitAssetKind.StyleSheet => "Style",
            _ => "PanelSettings"
        };
        string rawName = uiObj is NamedObject no && !string.IsNullOrWhiteSpace(no.m_Name)
            ? no.m_Name
            : (uiObj is MonoBehaviour mb && !string.IsNullOrWhiteSpace(mb.m_Name) ? mb.m_Name : $"{fallbackPrefix}_{uiObj.m_PathID}");
        var safeName = state.AllocateUniqueAssetName(state.UsedUiToolkitFileNames, rawName, fallbackPrefix, uiObj.m_PathID);
        var guid = ComputeUnityAssetGuid("uitoolkit-" + kind.ToString().ToLowerInvariant(), sfName, uiObj.m_PathID, safeName);

        var asset = new ExportedUiToolkitAsset
        {
            Kind = kind,
            SourceObject = uiObj,
            SafeName = safeName,
            Guid = guid
        };

        state.UiToolkitAssetsByRef[uiObj] = asset;
        if (uiObj.m_PathID != 0)
        {
            state.UiToolkitAssetsByKey[key] = asset;
        }
        state.UiToolkitAssetsToExport.Add(asset);
        state.RequiresUiToolkitPackage = true;

        // Discover nested StyleSheets referenced inside VisualTreeAsset or PanelSettings!
        var fields = uiObj is MonoBehaviour mbObj
            ? ReadMonoBehaviourFields(mbObj, state)
            : ReadNativeObjectFields(uiObj, state);
        if (fields != null && uiObj.assetsFile != null)
        {
            if (kind == UiToolkitAssetKind.PanelSettings)
            {
                TryRegisterUiToolkitFieldAsset(fields, "themeStyleSheet", UiToolkitAssetKind.StyleSheet, uiObj.assetsFile, state);
                TryRegisterUiToolkitFieldAsset(fields, "m_ThemeStyleSheet", UiToolkitAssetKind.StyleSheet, uiObj.assetsFile, state);
            }
            else if (kind == UiToolkitAssetKind.VisualTreeAsset && fields["stylesheets"] is IEnumerable sheets)
            {
                foreach (var item in sheets)
                {
                    if (item is IDictionary sd && TryReadPPtrPair(sd, out int sfId, out long spId) && spId != 0)
                    {
                        var sheetObj = ResolveExternalOrLocalObject(uiObj.assetsFile, sfId, spId, state);
                        if (sheetObj != null)
                        {
                            RegisterUiToolkitAsset(sheetObj, UiToolkitAssetKind.StyleSheet, state);
                        }
                    }
                }
            }
        }

        return asset;
    }

    private static bool TryRegisterDiscoveredUiToolkitMonoBehaviourAsset(MonoBehaviour mb, ExportState state)
    {
        if (!state.Options.ExportUiToolkitComponents)
        {
            return false;
        }

        var ms = ResolveMonoScript(mb, state);
        var cls = ms?.m_ClassName?.Trim() ?? string.Empty;
        if (string.Equals(cls, "PanelSettings", StringComparison.OrdinalIgnoreCase))
        {
            RegisterUiToolkitAsset(mb, UiToolkitAssetKind.PanelSettings, state);
            return true;
        }
        if (string.Equals(cls, "VisualTreeAsset", StringComparison.OrdinalIgnoreCase))
        {
            RegisterUiToolkitAsset(mb, UiToolkitAssetKind.VisualTreeAsset, state);
            return true;
        }
        if (string.Equals(cls, "StyleSheet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cls, "ThemeStyleSheet", StringComparison.OrdinalIgnoreCase))
        {
            RegisterUiToolkitAsset(mb, UiToolkitAssetKind.StyleSheet, state);
            return true;
        }

        return false;
    }

    // =========================================================================
    // PrefabInstance Registration & Automatic Override Diffing
    // =========================================================================

    private static void RegisterSerializedPrefabInstance(AssetStudio.Object prefabInstObj, ExportState state)
    {
        var fields = ReadNativeObjectFields(prefabInstObj, state);
        if (fields == null)
        {
            return;
        }

        string sourceGuid = string.Empty;
        if (fields["m_SourcePrefab"] is IDictionary srcDict && TryReadPPtrPair(srcDict, out int srcFileId, out long srcPathId) && srcPathId != 0)
        {
            var srcSfName = ResolvePPtrFileName(prefabInstObj.assetsFile, srcFileId);
            if (state.PrefabAssetGuidsByKey.TryGetValue((srcSfName, srcPathId), out var existingGuid))
            {
                sourceGuid = existingGuid;
            }
            else
            {
                sourceGuid = ComputeUnityAssetGuid("prefab", srcSfName, srcPathId, $"Prefab_{srcPathId}");
                state.PrefabAssetGuidsByKey[(srcSfName, srcPathId)] = sourceGuid;
            }
        }
        if (string.IsNullOrEmpty(sourceGuid))
        {
            sourceGuid = ComputeUnityAssetGuid("prefab-source", prefabInstObj.assetsFile?.fileName, prefabInstObj.m_PathID, $"Prefab_{prefabInstObj.m_PathID}");
        }

        long fileId = state.AllocateFileId();
        state.RegisterLocalObject(prefabInstObj, fileId);

        long parentTrId = 0;
        var record = new ExportedPrefabInstanceRecord
        {
            FileId = fileId,
            SourcePrefabGuid = sourceGuid,
            SourceObject = prefabInstObj
        };

        if (fields["m_Modification"] is IDictionary modDict)
        {
            if (modDict["m_TransformParent"] is IDictionary parentDict
                && TryReadPPtrPair(parentDict, out int pFileId, out long pPathId) && pPathId != 0)
            {
                TryLookupLocalFileId(prefabInstObj.assetsFile, pFileId, pPathId, state, out parentTrId);
            }

            if (modDict["m_Modifications"] is IEnumerable mods)
            {
                foreach (var item in mods)
                {
                    if (item is not IDictionary m) continue;
                    string propPath = m["propertyPath"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(propPath)) continue;

                    long targetFileId = 0;
                    string targetGuid = sourceGuid;
                    if (m["target"] is IDictionary tDict && TryReadPPtrPair(tDict, out int tfId, out long tpId) && tpId != 0)
                    {
                        targetFileId = Math.Abs(tpId);
                        if (TryLookupLocalFileId(prefabInstObj.assetsFile, tfId, tpId, state, out long localTargetId))
                        {
                            targetFileId = localTargetId;
                        }
                    }

                    long objRefFileId = 0;
                    string objRefGuid = string.Empty;
                    int objRefType = 2;
                    if (m["objectReference"] is IDictionary refDict && TryReadPPtrPair(refDict, out int rfId, out long rpId) && rpId != 0)
                    {
                        ResolveExternalAssetFileIdAndGuid(prefabInstObj.assetsFile, rfId, rpId, state, out objRefFileId, out objRefGuid, out objRefType);
                    }

                    record.Modifications.Add(new UnityPrefabPropertyModification
                    {
                        TargetFileId = targetFileId,
                        TargetGuid = targetGuid,
                        PropertyPath = propPath,
                        Value = m["value"]?.ToString() ?? string.Empty,
                        ObjectReferenceFileId = objRefFileId,
                        ObjectReferenceGuid = objRefGuid,
                        ObjectReferenceType = objRefType
                    });
                }
            }

            if (modDict["m_RemovedComponents"] is IEnumerable remComps)
            {
                foreach (var item in remComps)
                {
                    if (item is IDictionary d && TryReadPPtrPair(d, out _, out long pId) && pId != 0)
                    {
                        record.RemovedComponents.Add(new UnityPrefabObjectRef { FileId = Math.Abs(pId), Guid = sourceGuid, Type = 3 });
                    }
                }
            }

            if (modDict["m_RemovedGameObjects"] is IEnumerable remGos)
            {
                foreach (var item in remGos)
                {
                    if (item is IDictionary d && TryReadPPtrPair(d, out _, out long pId) && pId != 0)
                    {
                        record.RemovedGameObjects.Add(new UnityPrefabObjectRef { FileId = Math.Abs(pId), Guid = sourceGuid, Type = 3 });
                    }
                }
            }
        }

        if (fields["m_RootGameObject"] is IDictionary rootDict && TryReadPPtrPair(rootDict, out int rFileId, out long rPathId) && rPathId != 0)
        {
            if (TryLookupLocalFileId(prefabInstObj.assetsFile, rFileId, rPathId, state, out long rootGoFileId))
            {
                record.RootGameObjectFileId = rootGoFileId;
                LinkSceneNodeSubtreeToPrefabInstance(rootGoFileId, fileId, sourceGuid, state);
            }
        }

        record.TransformParentFileId = parentTrId;
        state.PrefabInstances.Add(record);
        state.PrefabInstanceCount++;
    }

    private static void RegisterDescriptorPrefabInstance(UnityPrefabInstanceDescriptor desc, ExportState state)
    {
        if (desc == null)
        {
            return;
        }

        string sourceGuid = desc.SourcePrefabGuid;
        if (string.IsNullOrWhiteSpace(sourceGuid))
        {
            var srcGo = desc.SourcePrefabRoot;
            var fallbackName = !string.IsNullOrWhiteSpace(desc.Name)
                ? desc.Name
                : (!string.IsNullOrWhiteSpace(srcGo?.m_Name) ? srcGo.m_Name : "NestedPrefab");
            sourceGuid = ComputeUnityAssetGuid("prefab", srcGo?.assetsFile?.fileName, srcGo?.m_PathID ?? 0, SanitizeFileName(fallbackName, "Prefab"));
        }

        if (desc.SourcePrefabRoot != null)
        {
            var sfName = desc.SourcePrefabRoot.assetsFile?.fileName ?? string.Empty;
            state.PrefabAssetGuidsByKey[(sfName, desc.SourcePrefabRoot.m_PathID)] = sourceGuid;
            if (!state.NestedBasePrefabsToExport.Any(p => ReferenceEquals(p.Root, desc.SourcePrefabRoot)))
            {
                state.NestedBasePrefabsToExport.Add((desc.SourcePrefabRoot, sourceGuid, SanitizeFileName(desc.SourcePrefabRoot.m_Name, "Prefab")));
            }
        }

        long fileId = state.AllocateFileId();
        long parentTrId = desc.OverrideParentTransformFileId ?? 0;
        if (parentTrId == 0 && desc.ParentTransform != null)
        {
            state.LocalFileIdByObject.TryGetValue(desc.ParentTransform, out parentTrId);
        }

        long rootGoFileId = 0;
        if (desc.InstanceRootGameObject != null)
        {
            state.LocalFileIdByObject.TryGetValue(desc.InstanceRootGameObject, out rootGoFileId);
        }

        var record = new ExportedPrefabInstanceRecord
        {
            FileId = fileId,
            SourcePrefabGuid = sourceGuid,
            SourcePrefabRootFileId = desc.SourcePrefabRootFileId > 0 ? desc.SourcePrefabRootFileId : 100100000L,
            TransformParentFileId = parentTrId,
            ParentTransform = desc.ParentTransform,
            RootGameObjectFileId = rootGoFileId,
            RootGameObject = desc.InstanceRootGameObject
        };

        foreach (var mod in desc.Modifications)
        {
            record.Modifications.Add(new UnityPrefabPropertyModification
            {
                TargetFileId = mod.TargetFileId,
                TargetGuid = string.IsNullOrWhiteSpace(mod.TargetGuid) ? sourceGuid : mod.TargetGuid,
                TargetType = mod.TargetType > 0 ? mod.TargetType : 3,
                PropertyPath = mod.PropertyPath,
                Value = mod.Value,
                ObjectReferenceFileId = mod.ObjectReferenceFileId,
                ObjectReferenceGuid = mod.ObjectReferenceGuid,
                ObjectReferenceType = mod.ObjectReferenceType
            });
        }

        // Automatic override delta calculation when both SourcePrefabRoot and InstanceRootGameObject are provided!
        if (desc.SourcePrefabRoot != null && desc.InstanceRootGameObject != null && record.Modifications.Count == 0)
        {
            ComputePrefabPropertyDeltas(desc.SourcePrefabRoot, desc.InstanceRootGameObject, sourceGuid, state, record.Modifications);
        }

        foreach (var rc in desc.RemovedComponents)
        {
            record.RemovedComponents.Add(new UnityPrefabObjectRef
            {
                FileId = rc.FileId,
                Guid = string.IsNullOrWhiteSpace(rc.Guid) ? sourceGuid : rc.Guid,
                Type = rc.Type > 0 ? rc.Type : 3
            });
        }

        foreach (var rgo in desc.RemovedGameObjects)
        {
            record.RemovedGameObjects.Add(new UnityPrefabObjectRef
            {
                FileId = rgo.FileId,
                Guid = string.IsNullOrWhiteSpace(rgo.Guid) ? sourceGuid : rgo.Guid,
                Type = rgo.Type > 0 ? rgo.Type : 3
            });
        }

        foreach (var addedGo in desc.AddedGameObjects)
        {
            if (addedGo != null && state.LocalFileIdByObject.TryGetValue(addedGo, out long addedId))
            {
                record.AddedGameObjectFileIds.Add(addedId);
            }
        }

        if (rootGoFileId > 0)
        {
            var addedSet = record.AddedGameObjectFileIds.Count > 0 ? new HashSet<long>(record.AddedGameObjectFileIds) : null;
            LinkSceneNodeSubtreeToPrefabInstance(rootGoFileId, fileId, sourceGuid, state, addedSet);
        }

        state.PrefabInstances.Add(record);
        state.PrefabInstanceCount++;
    }

    private static void RegisterPrefabVariantRoot(
        GameObject variantRoot,
        UnityPrefabVariantSource variantSource,
        ExportState state)
    {
        var baseName = SanitizeFileName(variantSource.BasePrefabName, "BasePrefab");
        var baseGuid = !string.IsNullOrWhiteSpace(variantSource.BasePrefabGuid)
            ? variantSource.BasePrefabGuid
            : ComputeUnityAssetGuid("prefab", variantSource.BasePrefabRoot?.assetsFile?.fileName, variantSource.BasePrefabRoot?.m_PathID ?? 0, baseName);

        if (variantSource.BasePrefabRoot != null)
        {
            var sfName = variantSource.BasePrefabRoot.assetsFile?.fileName ?? string.Empty;
            state.PrefabAssetGuidsByKey[(sfName, variantSource.BasePrefabRoot.m_PathID)] = baseGuid;
            if (!state.NestedBasePrefabsToExport.Any(p => ReferenceEquals(p.Root, variantSource.BasePrefabRoot)))
            {
                state.NestedBasePrefabsToExport.Add((variantSource.BasePrefabRoot, baseGuid, baseName));
            }
        }

        long fileId = state.AllocateFileId();
        state.LocalFileIdByObject.TryGetValue(variantRoot, out long rootGoFileId);

        var record = new ExportedPrefabInstanceRecord
        {
            FileId = fileId,
            SourcePrefabGuid = baseGuid,
            SourcePrefabRootFileId = 100100000L,
            TransformParentFileId = 0,
            RootGameObjectFileId = rootGoFileId,
            RootGameObject = variantRoot
        };

        foreach (var mod in variantSource.Modifications)
        {
            record.Modifications.Add(new UnityPrefabPropertyModification
            {
                TargetFileId = mod.TargetFileId,
                TargetGuid = string.IsNullOrWhiteSpace(mod.TargetGuid) ? baseGuid : mod.TargetGuid,
                TargetType = mod.TargetType > 0 ? mod.TargetType : 3,
                PropertyPath = mod.PropertyPath,
                Value = mod.Value,
                ObjectReferenceFileId = mod.ObjectReferenceFileId,
                ObjectReferenceGuid = mod.ObjectReferenceGuid,
                ObjectReferenceType = mod.ObjectReferenceType
            });
        }

        if (variantSource.BasePrefabRoot != null && record.Modifications.Count == 0)
        {
            ComputePrefabPropertyDeltas(variantSource.BasePrefabRoot, variantRoot, baseGuid, state, record.Modifications);
        }

        foreach (var rc in variantSource.RemovedComponents)
        {
            record.RemovedComponents.Add(new UnityPrefabObjectRef
            {
                FileId = rc.FileId,
                Guid = string.IsNullOrWhiteSpace(rc.Guid) ? baseGuid : rc.Guid,
                Type = rc.Type > 0 ? rc.Type : 3
            });
        }

        foreach (var rgo in variantSource.RemovedGameObjects)
        {
            record.RemovedGameObjects.Add(new UnityPrefabObjectRef
            {
                FileId = rgo.FileId,
                Guid = string.IsNullOrWhiteSpace(rgo.Guid) ? baseGuid : rgo.Guid,
                Type = rgo.Type > 0 ? rgo.Type : 3
            });
        }

        if (rootGoFileId > 0)
        {
            LinkSceneNodeSubtreeToPrefabInstance(rootGoFileId, fileId, baseGuid, state);
        }

        state.PrefabInstances.Add(record);
        state.PrefabInstanceCount++;
        state.PrefabVariantCount++;
    }

    private static void ComputePrefabPropertyDeltas(
        GameObject sourceGo,
        GameObject instanceGo,
        string sourceGuid,
        ExportState state,
        List<UnityPrefabPropertyModification> output)
    {
        long goTargetId = sourceGo.m_PathID != 0 ? Math.Abs(sourceGo.m_PathID) : 1000L;
        long trTargetId = sourceGo.m_Transform != null && sourceGo.m_Transform.m_PathID != 0 ? Math.Abs(sourceGo.m_Transform.m_PathID) : 1001L;

        if (!string.Equals(sourceGo.m_Name, instanceGo.m_Name, StringComparison.Ordinal))
        {
            output.Add(new UnityPrefabPropertyModification
            {
                TargetFileId = goTargetId,
                TargetGuid = sourceGuid,
                PropertyPath = "m_Name",
                Value = instanceGo.m_Name ?? string.Empty
            });
        }

        if (sourceGo.m_IsActive != instanceGo.m_IsActive)
        {
            output.Add(new UnityPrefabPropertyModification
            {
                TargetFileId = goTargetId,
                TargetGuid = sourceGuid,
                PropertyPath = "m_IsActive",
                Value = instanceGo.m_IsActive ? "1" : "0"
            });
        }

        var srcTr = sourceGo.m_Transform;
        var dstTr = instanceGo.m_Transform;
        if (srcTr != null && dstTr != null)
        {
            void AddFloatDelta(string prop, float a, float b)
            {
                if (MathF.Abs(a - b) > 1e-5f)
                {
                    output.Add(new UnityPrefabPropertyModification
                    {
                        TargetFileId = trTargetId,
                        TargetGuid = sourceGuid,
                        PropertyPath = prop,
                        Value = b.ToString(CultureInfo.InvariantCulture)
                    });
                }
            }

            AddFloatDelta("m_LocalPosition.x", srcTr.m_LocalPosition.X, dstTr.m_LocalPosition.X);
            AddFloatDelta("m_LocalPosition.y", srcTr.m_LocalPosition.Y, dstTr.m_LocalPosition.Y);
            AddFloatDelta("m_LocalPosition.z", srcTr.m_LocalPosition.Z, dstTr.m_LocalPosition.Z);
            AddFloatDelta("m_LocalRotation.x", srcTr.m_LocalRotation.X, dstTr.m_LocalRotation.X);
            AddFloatDelta("m_LocalRotation.y", srcTr.m_LocalRotation.Y, dstTr.m_LocalRotation.Y);
            AddFloatDelta("m_LocalRotation.z", srcTr.m_LocalRotation.Z, dstTr.m_LocalRotation.Z);
            AddFloatDelta("m_LocalRotation.w", srcTr.m_LocalRotation.W, dstTr.m_LocalRotation.W);
            AddFloatDelta("m_LocalScale.x", srcTr.m_LocalScale.X, dstTr.m_LocalScale.X);
            AddFloatDelta("m_LocalScale.y", srcTr.m_LocalScale.Y, dstTr.m_LocalScale.Y);
            AddFloatDelta("m_LocalScale.z", srcTr.m_LocalScale.Z, dstTr.m_LocalScale.Z);
        }

        // Material slot overrides on MeshRenderer
        var srcMr = sourceGo.m_MeshRenderer;
        var dstMr = instanceGo.m_MeshRenderer;
        if (srcMr?.m_Materials != null && dstMr?.m_Materials != null)
        {
            long mrTargetId = srcMr.m_PathID != 0 ? Math.Abs(srcMr.m_PathID) : 1002L;
            int len = Math.Min(srcMr.m_Materials.Length, dstMr.m_Materials.Length);
            for (int i = 0; i < len; i++)
            {
                var sp = srcMr.m_Materials[i];
                var dp = dstMr.m_Materials[i];
                if (sp != null && dp != null && (sp.m_PathID != dp.m_PathID || sp.m_FileID != dp.m_FileID))
                {
                    if (!ResolveExternalAssetFileIdAndGuid(dstMr.assetsFile, dp.m_FileID, dp.m_PathID, state, out long matFileId, out string matGuid, out int matType))
                    {
                        if (dp.TryGet<Material>(out var overrideMat) && overrideMat != null)
                        {
                            RegisterMaterialAsset(overrideMat, state);
                            ResolveExternalAssetFileIdAndGuid(dstMr.assetsFile, dp.m_FileID, dp.m_PathID, state, out matFileId, out matGuid, out matType);
                        }
                    }

                    if (!string.IsNullOrEmpty(matGuid) && matFileId > 0)
                    {
                        output.Add(new UnityPrefabPropertyModification
                        {
                            TargetFileId = mrTargetId,
                            TargetGuid = sourceGuid,
                            PropertyPath = $"m_Materials.Array.data[{i}]",
                            ObjectReferenceFileId = matFileId,
                            ObjectReferenceGuid = matGuid,
                            ObjectReferenceType = matType
                        });
                    }
                }
            }
        }
    }

    private static void LinkSceneNodeSubtreeToPrefabInstance(
        long rootGoFileId,
        long prefabInstanceFileId,
        string sourcePrefabGuid,
        ExportState state,
        HashSet<long>? excludedAddedGameObjectFileIds = null)
    {
        SceneNodeRecord? rootNode = null;
        var nodeByTransformFileId = new Dictionary<long, SceneNodeRecord>(state.SceneNodes.Count);
        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            var node = state.SceneNodes[i];
            if (node.GameObjectFileId == rootGoFileId)
            {
                rootNode = node;
            }
            if (node.TransformFileId > 0)
            {
                nodeByTransformFileId[node.TransformFileId] = node;
            }
        }

        if (rootNode == null)
        {
            return;
        }

        var stack = new Stack<SceneNodeRecord>();
        var visited = new HashSet<long>();
        stack.Push(rootNode);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current.GameObjectFileId))
            {
                continue;
            }
            if (current.GameObjectFileId != rootGoFileId
                && excludedAddedGameObjectFileIds != null
                && excludedAddedGameObjectFileIds.Contains(current.GameObjectFileId))
            {
                continue;
            }

            current.PrefabInstanceFileId = prefabInstanceFileId;
            current.PrefabAssetGuid = sourcePrefabGuid;
            current.CorrespondingSourceGuid = sourcePrefabGuid;
            current.CorrespondingSourceFileId = current.GameObject.m_PathID != 0 ? Math.Abs(current.GameObject.m_PathID) : 1000L;

            var tr = current.Transform;
            if (tr?.m_Children != null)
            {
                for (int c = 0; c < tr.m_Children.Length; c++)
                {
                    var childPtr = tr.m_Children[c];
                    if (childPtr != null && !childPtr.IsNull
                        && TryLookupLocalFileId(tr.assetsFile, childPtr.m_FileID, childPtr.m_PathID, state, out long childTrFileId)
                        && nodeByTransformFileId.TryGetValue(childTrFileId, out var childNode))
                    {
                        stack.Push(childNode);
                    }
                }
            }
        }
    }

    private static bool ResolveExternalAssetFileIdAndGuid(
        SerializedFile? ownerFile,
        int fileId,
        long pathId,
        ExportState state,
        out long unityFileId,
        out string guid,
        out int assetType)
    {
        unityFileId = 0;
        guid = string.Empty;
        assetType = 2;

        if (pathId == 0 || fileId < 0)
        {
            return false;
        }

        var sfName = ResolvePPtrFileName(ownerFile, fileId);
        var key = (sfName, pathId);

        if (state.MaterialsByKey.TryGetValue(key, out var matAsset))
        {
            unityFileId = 2100000L;
            guid = matAsset.Guid;
            assetType = 2;
            return true;
        }
        if (state.MeshesByKey.TryGetValue(key, out var meshAsset))
        {
            unityFileId = 4300000L;
            guid = meshAsset.Guid;
            assetType = 3;
            return true;
        }
        if (state.TexturesByKey.TryGetValue(key, out var texAsset))
        {
            unityFileId = 2800000L;
            guid = texAsset.Guid;
            assetType = 3;
            return true;
        }
        if (state.NativeTerrainsByKey.TryGetValue(key, out var tdAsset))
        {
            unityFileId = TerrainDataMainObjectFileId;
            guid = tdAsset.TerrainDataGuid;
            assetType = 2;
            return true;
        }
        if (state.NavMeshDataByKey.TryGetValue(key, out var navAsset))
        {
            unityFileId = NavMeshDataMainObjectFileId;
            guid = navAsset.Guid;
            assetType = 2;
            return true;
        }
        if (state.VfxAssetsByKey.TryGetValue(key, out var vfxAsset))
        {
            unityFileId = VisualEffectAssetMainObjectFileId;
            guid = vfxAsset.Guid;
            assetType = 3;
            return true;
        }
        if (state.UiToolkitAssetsByKey.TryGetValue(key, out var uiAsset))
        {
            unityFileId = GetUiToolkitMainObjectFileId(uiAsset.Kind);
            guid = uiAsset.Guid;
            assetType = uiAsset.Kind == UiToolkitAssetKind.PanelSettings ? 2 : 3;
            return true;
        }

        return false;
    }

    private static long GetUiToolkitMainObjectFileId(UiToolkitAssetKind kind) => kind switch
    {
        UiToolkitAssetKind.VisualTreeAsset => VisualTreeAssetMainObjectFileId,
        UiToolkitAssetKind.StyleSheet => StyleSheetMainObjectFileId,
        _ => PanelSettingsMainObjectFileId
    };

    // =========================================================================
    // Pass 2 Streaming Asset Writers: Nested Base Prefabs, NavMeshData, VFX, UI Toolkit
    // =========================================================================

    private static void ExportExtendedUnityAssets(
        ExportState state,
        string assetsDir,
        string texturesDir,
        string meshesDir,
        string materialsDir,
        CancellationToken cancellationToken)
    {
        // 1) Nested/Base Prefabs referenced by PrefabInstances or Variants
        if (state.NestedBasePrefabsToExport.Count > 0)
        {
            var prefabsDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Prefabs"));
            var prefabsMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Prefabs.meta"));
            if (!File.Exists(prefabsMeta))
            {
                WriteFolderMeta(state.RootDirWithSep, prefabsMeta, "Prefabs");
            }

            for (int i = 0; i < state.NestedBasePrefabsToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (baseRoot, baseGuid, baseSafeName) = state.NestedBasePrefabsToExport[i];
                var basePrefabPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(prefabsDir, baseSafeName + ".prefab"));
                if (File.Exists(basePrefabPath))
                {
                    continue;
                }

                // Stream base prefab directly using an isolated sub-state pre-seeded with state's exported asset maps
                // so shared assets reuse exact GUIDs/SafeNames AND base-only materials/textures/meshes are exported cleanly!
                var subState = new ExportState(state.RootDirWithSep, new UnityProjectExportOptions
                {
                    OutputDirectory = state.Options.OutputDirectory,
                    SceneName = baseSafeName,
                    IncludeInactive = state.Options.IncludeInactive,
                    ExportMeshes = state.Options.ExportMeshes,
                    ExportMaterials = state.Options.ExportMaterials,
                    ExportTextures = state.Options.ExportTextures,
                    ExportMonoBehaviours = state.Options.ExportMonoBehaviours,
                    ExportColliders = state.Options.ExportColliders,
                    ExportUiComponents = state.Options.ExportUiComponents,
                    ExportParticleSystems = state.Options.ExportParticleSystems,
                    ExportPhysicsComponents = state.Options.ExportPhysicsComponents,
                    ExportNavigationComponents = state.Options.ExportNavigationComponents,
                    ExportVfxGraphComponents = state.Options.ExportVfxGraphComponents,
                    ExportUiToolkitComponents = state.Options.ExportUiToolkitComponents,
                    ExportPrefabInstances = false,
                    TargetRenderPipeline = state.EffectiveRenderPipeline,
                    WriteManifest = false,
                    MeshResolver = state.Options.MeshResolver,
                    MaterialResolver = state.Options.MaterialResolver,
                    TextureResolver = state.Options.TextureResolver,
                    MonoBehaviourFieldProvider = state.Options.MonoBehaviourFieldProvider,
                    ColliderFieldProvider = state.Options.ColliderFieldProvider,
                    NativeObjectFieldProvider = state.Options.NativeObjectFieldProvider,
                    ObjectResolver = state.Options.ObjectResolver
                }, prefabRootObject: baseRoot);
                subState.EffectiveRenderPipeline = state.EffectiveRenderPipeline;
                subState.UnityVersion = state.UnityVersion;

                // Pre-seed shared asset registries and used file names from parent ExportState.
                foreach (var n in state.UsedTextureFileNames) subState.UsedTextureFileNames.Add(n);
                foreach (var n in state.UsedSpriteFileNames) subState.UsedSpriteFileNames.Add(n);
                foreach (var n in state.UsedFontFileNames) subState.UsedFontFileNames.Add(n);
                foreach (var n in state.UsedMeshFileNames) subState.UsedMeshFileNames.Add(n);
                foreach (var n in state.UsedMaterialFileNames) subState.UsedMaterialFileNames.Add(n);
                foreach (var kv in state.TexturesByRef) subState.TexturesByRef[kv.Key] = kv.Value;
                foreach (var kv in state.TexturesByKey) subState.TexturesByKey[kv.Key] = kv.Value;
                foreach (var kv in state.SpritesByRef) subState.SpritesByRef[kv.Key] = kv.Value;
                foreach (var kv in state.SpritesByKey) subState.SpritesByKey[kv.Key] = kv.Value;
                foreach (var kv in state.FontsByRef) subState.FontsByRef[kv.Key] = kv.Value;
                foreach (var kv in state.FontsByKey) subState.FontsByKey[kv.Key] = kv.Value;
                foreach (var kv in state.MeshesByRef) subState.MeshesByRef[kv.Key] = kv.Value;
                foreach (var kv in state.MeshesByKey) subState.MeshesByKey[kv.Key] = kv.Value;
                foreach (var kv in state.MaterialsByRef) subState.MaterialsByRef[kv.Key] = kv.Value;
                foreach (var kv in state.MaterialsByKey) subState.MaterialsByKey[kv.Key] = kv.Value;
                foreach (var kv in state.NativeTerrainsByKey) subState.NativeTerrainsByKey[kv.Key] = kv.Value;
                foreach (var kv in state.NativeTerrainsByRef) subState.NativeTerrainsByRef[kv.Key] = kv.Value;
                foreach (var kv in state.TerrainLayersByKey) subState.TerrainLayersByKey[kv.Key] = kv.Value;
                foreach (var kv in state.TerrainLayersByRef) subState.TerrainLayersByRef[kv.Key] = kv.Value;
                foreach (var kv in state.NavMeshDataByKey) subState.NavMeshDataByKey[kv.Key] = kv.Value;
                foreach (var kv in state.NavMeshDataByRef) subState.NavMeshDataByRef[kv.Key] = kv.Value;
                foreach (var kv in state.VfxAssetsByKey) subState.VfxAssetsByKey[kv.Key] = kv.Value;
                foreach (var kv in state.VfxAssetsByRef) subState.VfxAssetsByRef[kv.Key] = kv.Value;
                foreach (var kv in state.UiToolkitAssetsByKey) subState.UiToolkitAssetsByKey[kv.Key] = kv.Value;
                foreach (var kv in state.UiToolkitAssetsByRef) subState.UiToolkitAssetsByRef[kv.Key] = kv.Value;

                CollectSceneGraph(new[] { baseRoot }, subState, cancellationToken);

                // Export any base-prefab-only dependencies (e.g., base materials/textures/meshes overridden in scene).
                if (subState.Options.ExportTextures && subState.TexturesToExport.Count > 0)
                {
                    ExportTextures(subState, texturesDir, cancellationToken);
                    foreach (var t in subState.TexturesToExport)
                    {
                        state.UsedTextureFileNames.Add(t.SafeName);
                        state.TexturesByRef[t.Texture] = t;
                        if (t.Texture.m_PathID != 0) state.TexturesByKey[(t.Texture.assetsFile?.fileName ?? string.Empty, t.Texture.m_PathID)] = t;
                        state.TexturesToExport.Add(t);
                    }
                }
                if (subState.Options.ExportTextures && subState.SpritesToExport.Count > 0)
                {
                    ExportSprites(subState, assetsDir, cancellationToken);
                    foreach (var s in subState.SpritesToExport)
                    {
                        state.UsedSpriteFileNames.Add(s.SafeName);
                        state.SpritesByRef[s.Sprite] = s;
                        if (s.Sprite.m_PathID != 0) state.SpritesByKey[(s.Sprite.assetsFile?.fileName ?? string.Empty, s.Sprite.m_PathID)] = s;
                        state.SpritesToExport.Add(s);
                    }
                }
                if (subState.Options.ExportUiComponents && subState.FontsToExport.Count > 0)
                {
                    ExportFonts(subState, assetsDir, cancellationToken);
                    foreach (var f in subState.FontsToExport)
                    {
                        state.UsedFontFileNames.Add(f.SafeName);
                        state.FontsByRef[f.Font] = f;
                        if (f.Font.m_PathID != 0) state.FontsByKey[(f.Font.assetsFile?.fileName ?? string.Empty, f.Font.m_PathID)] = f;
                        state.FontsToExport.Add(f);
                    }
                }
                if (subState.Options.ExportMeshes && subState.MeshesToExport.Count > 0)
                {
                    ExportMeshes(subState, meshesDir, cancellationToken);
                    foreach (var m in subState.MeshesToExport)
                    {
                        state.UsedMeshFileNames.Add(m.SafeName);
                        state.MeshesByRef[m.Mesh] = m;
                        if (m.Mesh.m_PathID != 0) state.MeshesByKey[(m.Mesh.assetsFile?.fileName ?? string.Empty, m.Mesh.m_PathID)] = m;
                        state.MeshesToExport.Add(m);
                    }
                }
                if (subState.Options.ExportMaterials && subState.MaterialsToExport.Count > 0)
                {
                    ExportMaterials(subState, materialsDir, cancellationToken);
                    foreach (var mat in subState.MaterialsToExport)
                    {
                        state.UsedMaterialFileNames.Add(mat.SafeName);
                        state.MaterialsByRef[mat.Material] = mat;
                        if (mat.Material.m_PathID != 0) state.MaterialsByKey[(mat.Material.assetsFile?.fileName ?? string.Empty, mat.Material.m_PathID)] = mat;
                        state.MaterialsToExport.Add(mat);
                    }
                }

                WriteUnityPrefabFile(basePrefabPath, subState, cancellationToken);
                WritePrefabMetaFile(EnsureConfinedPath(state.RootDirWithSep, basePrefabPath + ".meta"), baseGuid);
            }
        }

        // 2) NavMeshData (.asset + .asset.meta)
        if (state.NavMeshDataToExport.Count > 0)
        {
            var navDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "NavMesh"));
            WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "NavMesh.meta"), "NavMesh");

            for (int i = 0; i < state.NavMeshDataToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var navAsset = state.NavMeshDataToExport[i];
                var navPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(navDir, navAsset.SafeName + ".asset"));
                var navMeta = EnsureConfinedPath(state.RootDirWithSep, navPath + ".meta");
                WriteNavMeshDataAssetStreaming(navPath, navAsset, state);
                WriteNativeAssetMetaFile(navMeta, navAsset.Guid, NavMeshDataMainObjectFileId);
                navAsset.Exported = true;
            }
        }

        // 3) VisualEffectAsset (.vfx + .vfx.meta)
        if (state.VfxAssetsToExport.Count > 0)
        {
            var vfxDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "VFX"));
            WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "VFX.meta"), "VFX");

            for (int i = 0; i < state.VfxAssetsToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vfxAsset = state.VfxAssetsToExport[i];
                var vfxPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(vfxDir, vfxAsset.SafeName + ".vfx"));
                var vfxMeta = EnsureConfinedPath(state.RootDirWithSep, vfxPath + ".meta");
                WriteVisualEffectAssetStreaming(vfxPath, vfxAsset, state);
                WriteVisualEffectAssetMetaFile(vfxMeta, vfxAsset.Guid);
                vfxAsset.Exported = true;
            }
        }

        // 4) UI Toolkit (PanelSettings .asset, VisualTreeAsset .uxml, StyleSheet .uss)
        if (state.UiToolkitAssetsToExport.Count > 0)
        {
            var uiDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "UI"));
            WriteFolderMeta(state.RootDirWithSep, Path.Combine(assetsDir, "UI.meta"), "UI");

            for (int i = 0; i < state.UiToolkitAssetsToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var uiAsset = state.UiToolkitAssetsToExport[i];
                switch (uiAsset.Kind)
                {
                    case UiToolkitAssetKind.PanelSettings:
                    {
                        var path = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(uiDir, uiAsset.SafeName + ".asset"));
                        WritePanelSettingsAssetStreaming(path, uiAsset, state);
                        WriteNativeAssetMetaFile(EnsureConfinedPath(state.RootDirWithSep, path + ".meta"), uiAsset.Guid, PanelSettingsMainObjectFileId);
                        uiAsset.Exported = true;
                        break;
                    }
                    case UiToolkitAssetKind.VisualTreeAsset:
                    {
                        var path = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(uiDir, uiAsset.SafeName + ".uxml"));
                        WriteVisualTreeAssetUxmlStreaming(path, uiAsset, state);
                        WriteUiToolkitImporterMetaFile(EnsureConfinedPath(state.RootDirWithSep, path + ".meta"), uiAsset.Guid, "UIElementsViewImporter");
                        uiAsset.Exported = true;
                        break;
                    }
                    case UiToolkitAssetKind.StyleSheet:
                    {
                        var path = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(uiDir, uiAsset.SafeName + ".uss"));
                        WriteStyleSheetUssStreaming(path, uiAsset, state);
                        WriteUiToolkitImporterMetaFile(EnsureConfinedPath(state.RootDirWithSep, path + ".meta"), uiAsset.Guid, "StyleSheetImporter");
                        uiAsset.Exported = true;
                        break;
                    }
                }
            }
        }
    }

    private static void WriteNavMeshDataAssetStreaming(string assetPath, ExportedNavMeshDataAsset asset, ExportState state)
    {
        var obj = asset.SourceObject;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName);

        using var fs = new FileStream(assetPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!238 &");
        WriteInvariant(sw, NavMeshDataMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("NavMeshData:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, asset.SafeName);
        sw.WriteLine();
        sw.WriteLine("  serializedVersion: 2");

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(asset.SafeName, "NavMeshData", obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key) || string.Equals(key, "m_Name", StringComparison.Ordinal))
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
        else
        {
            sw.WriteLine("  m_NavMeshTiles: []");
            sw.WriteLine("  m_NavMeshParams:");
            sw.WriteLine("    tileSize: 42.666668");
            sw.WriteLine("    walkableHeight: 2");
            sw.WriteLine("    walkableRadius: 0.5");
            sw.WriteLine("    walkableClimb: 0.4");
            sw.WriteLine("    cellSize: 0.16666667");
            sw.WriteLine("  m_NavMeshBuildSettings:");
            sw.WriteLine("    serializedVersion: 3");
            sw.WriteLine("    agentTypeID: 0");
            sw.WriteLine("    agentRadius: 0.5");
            sw.WriteLine("    agentHeight: 2");
            sw.WriteLine("    agentSlope: 45");
            sw.WriteLine("    agentClimb: 0.4");
            sw.WriteLine("    ledgeDropHeight: 0");
            sw.WriteLine("    maxJumpAcrossDistance: 0");
            sw.WriteLine("  m_HeightMeshes: []");
            sw.WriteLine("  m_OffMeshLinks: []");
            sw.WriteLine("  m_SourceBounds:");
            sw.WriteLine("    m_Center: {x: 0, y: 0, z: 0}");
            sw.WriteLine("    m_Extent: {x: 0, y: 0, z: 0}");
            sw.WriteLine("  m_Rotation: {x: 0, y: 0, z: 0, w: 1}");
            sw.WriteLine("  m_Position: {x: 0, y: 0, z: 0}");
            sw.WriteLine("  m_AgentTypeID: 0");
        }
    }

    private static void WriteVisualEffectAssetStreaming(string vfxPath, ExportedVfxAsset asset, ExportState state)
    {
        var obj = asset.SourceObject;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName);

        using var fs = new FileStream(vfxPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!2058629509 &");
        WriteInvariant(sw, VisualEffectAssetMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("VisualEffectAsset:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, asset.SafeName);
        sw.WriteLine();

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(asset.SafeName, "VisualEffectAsset", obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key) || string.Equals(key, "m_Name", StringComparison.Ordinal))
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
        else
        {
            sw.WriteLine("  m_Infos:");
            sw.WriteLine("    m_RendererSettings:");
            sw.WriteLine("      motionVectorGenerationMode: 0");
            sw.WriteLine("      shadowCastingMode: 0");
            sw.WriteLine("      receiveShadows: 0");
            sw.WriteLine("      reflectionProbeUsage: 0");
            sw.WriteLine("      lightProbeUsage: 0");
            sw.WriteLine("    m_CullingFlags: 3");
            sw.WriteLine("    m_UpdateMode: 0");
            sw.WriteLine("    m_PreWarmDeltaTime: 0.05");
            sw.WriteLine("    m_PreWarmStepCount: 0");
            sw.WriteLine("    m_InitialEventName: OnPlay");
            sw.WriteLine("    m_PropertySheet:");
            sw.WriteLine("      m_Float: {m_Array: []}");
            sw.WriteLine("      m_Vector2f: {m_Array: []}");
            sw.WriteLine("      m_Vector3f: {m_Array: []}");
            sw.WriteLine("      m_Vector4f: {m_Array: []}");
            sw.WriteLine("      m_Uint: {m_Array: []}");
            sw.WriteLine("      m_Int: {m_Array: []}");
            sw.WriteLine("      m_Matrix4x4f: {m_Array: []}");
            sw.WriteLine("      m_AnimationCurve: {m_Array: []}");
            sw.WriteLine("      m_Gradient: {m_Array: []}");
            sw.WriteLine("      m_NamedObject: {m_Array: []}");
            sw.WriteLine("      m_Bool: {m_Array: []}");
        }
    }

    private static void WriteVisualEffectAssetMetaFile(string metaPath, string guid)
    {
        WriteNativeAssetMetaFile(metaPath, guid, VisualEffectAssetMainObjectFileId);
    }

    private static void WritePanelSettingsAssetStreaming(string assetPath, ExportedUiToolkitAsset asset, ExportState state)
    {
        var obj = asset.SourceObject;
        var fields = obj is MonoBehaviour mb
            ? ReadMonoBehaviourFields(mb, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName)
            : ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName);

        using var fs = new FileStream(assetPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!114 &");
        WriteInvariant(sw, PanelSettingsMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.WriteLine("  m_Script: {fileID: 19101, guid: 0000000000000000e000000000000000, type: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, asset.SafeName);
        sw.WriteLine();
        sw.WriteLine("  m_EditorClassIdentifier: ");

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(asset.SafeName, "PanelSettings", obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || MonoBehaviourHeaderFields.Contains(key))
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
        else
        {
            sw.WriteLine("  themeStyleSheet: {fileID: 0}");
            sw.WriteLine("  m_TargetTexture: {fileID: 0}");
            sw.WriteLine("  m_ScaleMode: 0");
            sw.WriteLine("  m_ReferenceSpritePixelsPerUnit: 100");
            sw.WriteLine("  m_Scale: 1");
            sw.WriteLine("  m_ReferenceDpi: 96");
            sw.WriteLine("  m_FallbackDpi: 96");
            sw.WriteLine("  m_ReferenceResolution: {x: 1920, y: 1080}");
            sw.WriteLine("  m_ScreenMatchMode: 0");
            sw.WriteLine("  m_Match: 0");
            sw.WriteLine("  m_SortingOrder: 0");
            sw.WriteLine("  m_TargetDisplay: 0");
            sw.WriteLine("  m_ClearDepthStencil: 1");
            sw.WriteLine("  m_ClearColor: 0");
            sw.WriteLine("  m_ColorClearValue: {r: 0, g: 0, b: 0, a: 0}");
        }
    }

    private static void WriteVisualTreeAssetUxmlStreaming(string uxmlPath, ExportedUiToolkitAsset asset, ExportState state)
    {
        var obj = asset.SourceObject;
        var fields = obj is MonoBehaviour mb
            ? ReadMonoBehaviourFields(mb, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName)
            : ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName);

        using var fs = new FileStream(uxmlPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:uie=\"UnityEditor.UIElements\" editor-extension-mode=\"False\">");

        // Emit <Style src="..." /> references from stylesheets or m_VisualElementAssets stylesheet paths.
        var emittedStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (fields != null && fields["stylesheets"] is IEnumerable sheets && obj.assetsFile != null)
        {
            foreach (var item in sheets)
            {
                if (item is IDictionary sd && TryReadPPtrPair(sd, out int fId, out long pId) && pId != 0)
                {
                    var key = (ResolvePPtrFileName(obj.assetsFile, fId), pId);
                    if (state.UiToolkitAssetsByKey.TryGetValue(key, out var styleAsset))
                    {
                        var src = $"project://database/Assets/UI/{styleAsset.SafeName}.uss?fileID={StyleSheetMainObjectFileId}&guid={styleAsset.Guid}&type=3#{styleAsset.SafeName}";
                        if (emittedStyles.Add(src))
                        {
                            sw.Write("    <Style src=\"");
                            WriteXmlAttributeEscaped(sw, src);
                            sw.WriteLine("\" />");
                        }
                    }
                }
            }
        }

        // Parse m_VisualElementAssets tree (m_Id, m_ParentId, m_OrderInDocument, m_FullTypeName, m_Classes, m_Properties)
        var elements = new List<(int Id, int ParentId, int Order, string FullTypeName, List<string> Classes, List<(string Key, string Value)> Properties)>();
        if (fields != null && fields["m_VisualElementAssets"] is IEnumerable rawElements)
        {
            int fallbackOrder = 0;
            foreach (var item in rawElements)
            {
                if (item is not IDictionary ed) continue;
                int id = ReadIntField(ed, "m_Id", fallbackOrder + 1);
                int parentId = ReadIntField(ed, "m_ParentId", 0);
                int order = ReadIntField(ed, "m_OrderInDocument", fallbackOrder++);
                string fullType = ed["m_FullTypeName"]?.ToString() ?? "UnityEngine.UIElements.VisualElement";

                var classes = new List<string>();
                if (ed["m_Classes"] is IEnumerable rawClasses)
                {
                    foreach (var c in rawClasses)
                    {
                        var cs = c?.ToString();
                        if (!string.IsNullOrWhiteSpace(cs)) classes.Add(cs);
                    }
                }

                var props = new List<(string Key, string Value)>();
                if (ed["m_Properties"] is IEnumerable rawProps)
                {
                    // Unity VisualElementAsset stores m_Properties as flat alternating [key0, val0, key1, val1, ...]
                    string? pendingKey = null;
                    foreach (var p in rawProps)
                    {
                        var s = p?.ToString() ?? string.Empty;
                        if (pendingKey == null)
                        {
                            pendingKey = s;
                        }
                        else
                        {
                            props.Add((pendingKey, s));
                            pendingKey = null;
                        }
                    }
                }

                if (ed["m_StylesheetPaths"] is IEnumerable stylePaths)
                {
                    foreach (var sp in stylePaths)
                    {
                        var pathStr = sp?.ToString();
                        if (!string.IsNullOrWhiteSpace(pathStr) && emittedStyles.Add(pathStr))
                        {
                            sw.Write("    <Style src=\"");
                            WriteXmlAttributeEscaped(sw, pathStr);
                            sw.WriteLine("\" />");
                        }
                    }
                }

                elements.Add((id, parentId, order, fullType, classes, props));
            }
        }

        if (elements.Count == 0)
        {
            sw.Write("    <ui:VisualElement name=\"");
            WriteXmlAttributeEscaped(sw, asset.SafeName);
            sw.WriteLine("\" />");
        }
        else
        {
            var byParent = new Dictionary<int, List<int>>();
            var knownIds = new HashSet<int>();
            for (int i = 0; i < elements.Count; i++) knownIds.Add(elements[i].Id);

            for (int i = 0; i < elements.Count; i++)
            {
                int parentKey = elements[i].ParentId != 0 && knownIds.Contains(elements[i].ParentId) ? elements[i].ParentId : 0;
                if (!byParent.TryGetValue(parentKey, out var list))
                {
                    list = new List<int>();
                    byParent[parentKey] = list;
                }
                list.Add(i);
            }

            foreach (var list in byParent.Values)
            {
                list.Sort((a, b) => elements[a].Order.CompareTo(elements[b].Order));
            }

            void WriteElementRecursive(int idx, int indentLevel, int depth)
            {
                if (depth > 64) return;
                var el = elements[idx];
                string tagName = FormatUxmlTagName(el.FullTypeName);
                WriteIndent(sw, indentLevel * 4);
                sw.Write('<');
                sw.Write(tagName);

                if (el.Classes.Count > 0)
                {
                    sw.Write(" class=\"");
                    for (int c = 0; c < el.Classes.Count; c++)
                    {
                        if (c > 0) sw.Write(' ');
                        WriteXmlAttributeEscaped(sw, el.Classes[c]);
                    }
                    sw.Write('"');
                }

                for (int p = 0; p < el.Properties.Count; p++)
                {
                    var (k, v) = el.Properties[p];
                    if (string.IsNullOrWhiteSpace(k)) continue;
                    sw.Write(' ');
                    sw.Write(SanitizeXmlAttributeName(k));
                    sw.Write("=\"");
                    WriteXmlAttributeEscaped(sw, v);
                    sw.Write('"');
                }

                if (byParent.TryGetValue(el.Id, out var children) && children.Count > 0)
                {
                    sw.WriteLine(">");
                    for (int c = 0; c < children.Count; c++)
                    {
                        WriteElementRecursive(children[c], indentLevel + 1, depth + 1);
                    }
                    WriteIndent(sw, indentLevel * 4);
                    sw.Write("</");
                    sw.Write(tagName);
                    sw.WriteLine(">");
                }
                else
                {
                    sw.WriteLine(" />");
                }
            }

            if (byParent.TryGetValue(0, out var roots))
            {
                for (int r = 0; r < roots.Count; r++)
                {
                    WriteElementRecursive(roots[r], indentLevel: 1, depth: 0);
                }
            }
        }

        sw.WriteLine("</ui:UXML>");
    }

    private static string FormatUxmlTagName(string fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return "ui:VisualElement";
        }

        string trimmed = fullTypeName.Trim();
        if (trimmed.StartsWith("UnityEngine.UIElements.", StringComparison.Ordinal))
        {
            return "ui:" + trimmed["UnityEngine.UIElements.".Length..];
        }
        if (trimmed.StartsWith("UnityEditor.UIElements.", StringComparison.Ordinal))
        {
            return "uie:" + trimmed["UnityEditor.UIElements.".Length..];
        }
        int lastDot = trimmed.LastIndexOf('.');
        string leaf = lastDot >= 0 && lastDot + 1 < trimmed.Length ? trimmed[(lastDot + 1)..] : trimmed;
        return "ui:" + leaf;
    }

    private static string SanitizeXmlAttributeName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == ':')
            {
                sb.Append(c);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "attr";
    }

    private static void WriteXmlAttributeEscaped(StreamWriter sw, string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '&': sw.Write("&amp;"); break;
                case '"': sw.Write("&quot;"); break;
                case '<': sw.Write("&lt;"); break;
                case '>': sw.Write("&gt;"); break;
                default: sw.Write(c); break;
            }
        }
    }

    private static void WriteStyleSheetUssStreaming(string ussPath, ExportedUiToolkitAsset asset, ExportState state)
    {
        var obj = asset.SourceObject;
        var fields = obj is MonoBehaviour mb
            ? ReadMonoBehaviourFields(mb, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName)
            : ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: asset.SafeName);

        using var fs = new FileStream(ussPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        if (fields == null)
        {
            sw.Write("/* Reconstructed USS StyleSheet: ");
            sw.Write(asset.SafeName);
            sw.WriteLine(" */");
            return;
        }

        // Extract Unity StyleSheet value pools
        var floats = ReadFloatPool(fields["floats"]);
        var strings = ReadStringPool(fields["strings"]);
        var colors = ReadColorPool(fields["colors"]);
        var dimensions = ReadDimensionPool(fields["dimensions"]);

        var rules = new List<IDictionary>();
        if (fields["m_Rules"] is IEnumerable rawRules)
        {
            foreach (var r in rawRules)
            {
                if (r is IDictionary rd) rules.Add(rd);
            }
        }

        int emittedRules = 0;
        if (fields["m_ComplexSelectors"] is IEnumerable rawSelectors)
        {
            foreach (var csObj in rawSelectors)
            {
                if (csObj is not IDictionary cs) continue;
                int ruleIndex = ReadIntField(cs, "ruleIndex", -1);
                if (ruleIndex < 0 || ruleIndex >= rules.Count) continue;

                // Build USS selector string
                bool wroteSelector = false;
                if (cs["m_Selectors"] is IEnumerable selList)
                {
                    foreach (var selObj in selList)
                    {
                        if (selObj is not IDictionary sel) continue;
                        int prevRel = ReadIntField(sel, "m_PreviousRelationship", 0);
                        if (wroteSelector)
                        {
                            sw.Write(prevRel == 2 ? " > " : " ");
                        }
                        if (sel["m_Parts"] is IEnumerable parts)
                        {
                            foreach (var partObj in parts)
                            {
                                if (partObj is not IDictionary part) continue;
                                int pType = ReadIntField(part, "m_Type", 0);
                                string val = part["m_Value"]?.ToString() ?? string.Empty;
                                switch (pType)
                                {
                                    case 1: sw.Write('*'); break;
                                    case 2: sw.Write(val); break; // Type
                                    case 3: sw.Write('.'); sw.Write(val); break; // Class
                                    case 4: sw.Write(':'); sw.Write(val); break; // PseudoClass
                                    case 5: sw.Write('#'); sw.Write(val); break; // ID
                                    default: sw.Write(val); break;
                                }
                                wroteSelector = true;
                            }
                        }
                    }
                }

                if (!wroteSelector)
                {
                    sw.Write('*');
                }

                sw.WriteLine(" {");
                var rule = rules[ruleIndex];
                if (rule["m_Properties"] is IEnumerable props)
                {
                    foreach (var propObj in props)
                    {
                        if (propObj is not IDictionary prop) continue;
                        string propName = prop["m_Name"]?.ToString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(propName)) continue;

                        sw.Write("    ");
                        sw.Write(propName);
                        sw.Write(": ");
                        bool wroteVal = false;
                        if (prop["m_Values"] is IEnumerable vals)
                        {
                            foreach (var valObj in vals)
                            {
                                if (valObj is not IDictionary vh) continue;
                                if (wroteVal) sw.Write(' ');
                                int vType = ReadIntField(vh, "m_ValueType", 0);
                                int vIdx = ReadIntField(vh, "valueIndex", -1);
                                WriteUssStyleValue(sw, vType, vIdx, floats, dimensions, colors, strings);
                                wroteVal = true;
                            }
                        }
                        if (!wroteVal) sw.Write("initial");
                        sw.WriteLine(";");
                    }
                }
                sw.WriteLine("}");
                sw.WriteLine();
                emittedRules++;
            }
        }

        if (emittedRules == 0)
        {
            sw.Write("/* Reconstructed USS StyleSheet: ");
            sw.Write(asset.SafeName);
            sw.WriteLine(" (no complex selectors present) */");
        }
    }

    private static void WriteUssStyleValue(
        StreamWriter sw,
        int valueType,
        int valueIndex,
        List<float> floats,
        List<(float Value, int Unit)> dimensions,
        List<Color> colors,
        List<string> strings)
    {
        // Unity StyleValueType enum: 1=Keyword, 2=Float, 3=Dimension, 4=Color, 5=ResourcePath, 6=AssetReference, 7=Enum, 8=Variable, 9=String
        switch (valueType)
        {
            case 1: // StyleValueKeyword
                sw.Write(valueIndex switch
                {
                    0 => "inherit",
                    1 => "initial",
                    2 => "auto",
                    3 => "unset",
                    4 => "true",
                    5 => "false",
                    6 => "none",
                    _ => "initial"
                });
                break;
            case 2: // Float
                if (valueIndex >= 0 && valueIndex < floats.Count) WriteFloat(sw, floats[valueIndex]);
                else sw.Write('0');
                break;
            case 3: // Dimension
                if (valueIndex >= 0 && valueIndex < dimensions.Count)
                {
                    var (dv, unit) = dimensions[valueIndex];
                    WriteFloat(sw, dv);
                    sw.Write(unit switch
                    {
                        1 => "px",
                        2 => "%",
                        3 => "s",
                        4 => "ms",
                        5 => "deg",
                        6 => "grad",
                        7 => "rad",
                        8 => "turn",
                        _ => "px"
                    });
                }
                else sw.Write("0px");
                break;
            case 4: // Color
                if (valueIndex >= 0 && valueIndex < colors.Count)
                {
                    var c = colors[valueIndex];
                    int r = Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
                    int g = Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
                    int b = Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
                    sw.Write("rgba(");
                    WriteInvariant(sw, r); sw.Write(", ");
                    WriteInvariant(sw, g); sw.Write(", ");
                    WriteInvariant(sw, b); sw.Write(", ");
                    WriteFloat(sw, Math.Clamp(c.A, 0f, 1f));
                    sw.Write(')');
                }
                else sw.Write("rgba(0, 0, 0, 1)");
                break;
            case 5: // ResourcePath
                if (valueIndex >= 0 && valueIndex < strings.Count)
                {
                    sw.Write("resource(\"");
                    sw.Write(strings[valueIndex].Replace("\"", "\\\"", StringComparison.Ordinal));
                    sw.Write("\")");
                }
                else sw.Write("none");
                break;
            case 7: // Enum
            case 8: // Variable
                if (valueIndex >= 0 && valueIndex < strings.Count) sw.Write(strings[valueIndex]);
                else sw.Write("initial");
                break;
            case 9: // String
                if (valueIndex >= 0 && valueIndex < strings.Count)
                {
                    sw.Write('"');
                    sw.Write(strings[valueIndex].Replace("\"", "\\\"", StringComparison.Ordinal));
                    sw.Write('"');
                }
                else sw.Write("\"\"");
                break;
            default:
                sw.Write("initial");
                break;
        }
    }

    private static List<float> ReadFloatPool(object? raw)
    {
        var list = new List<float>();
        if (raw is IEnumerable e)
        {
            foreach (var item in e)
            {
                if (TryConvertFloat(item, out float f)) list.Add(f);
            }
        }
        return list;
    }

    private static List<string> ReadStringPool(object? raw)
    {
        var list = new List<string>();
        if (raw is IEnumerable e)
        {
            foreach (var item in e) list.Add(item?.ToString() ?? string.Empty);
        }
        return list;
    }

    private static List<Color> ReadColorPool(object? raw)
    {
        var list = new List<Color>();
        if (raw is IEnumerable e)
        {
            foreach (var item in e)
            {
                if (item is Color c) list.Add(c);
                else if (item is IDictionary d)
                {
                    list.Add(new Color(
                        ReadFloatField(d, "r", 0f),
                        ReadFloatField(d, "g", 0f),
                        ReadFloatField(d, "b", 0f),
                        ReadFloatField(d, "a", 1f)));
                }
            }
        }
        return list;
    }

    private static List<(float Value, int Unit)> ReadDimensionPool(object? raw)
    {
        var list = new List<(float, int)>();
        if (raw is IEnumerable e)
        {
            foreach (var item in e)
            {
                if (item is IDictionary d)
                {
                    list.Add((ReadFloatField(d, "value", 0f), ReadIntField(d, "unit", 1)));
                }
            }
        }
        return list;
    }

    private static void WriteUiToolkitImporterMetaFile(string metaPath, string guid, string importerName)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.Write(importerName);
        sw.WriteLine(":");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    // =========================================================================
    // Streaming Scene YAML Writers: PrefabInstance, Rigidbody, Joints, NavMesh, VisualEffect
    // =========================================================================

    private static void WriteYamlPropertyPath(StreamWriter sw, string? propertyPath)
    {
        if (string.IsNullOrEmpty(propertyPath))
        {
            return;
        }

        // Unity serializes PrefabInstance modification paths like m_Materials.Array.data[0]
        // as unquoted block-context plain scalars when they contain only safe path characters.
        char first = propertyPath[0];
        bool safeUnquoted = char.IsLetterOrDigit(first) || first == '_';
        if (safeUnquoted)
        {
            for (int i = 1; i < propertyPath.Length; i++)
            {
                char c = propertyPath[i];
                if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '[' or ']' or '-'))
                {
                    safeUnquoted = false;
                    break;
                }
            }
        }

        if (safeUnquoted)
        {
            sw.Write(propertyPath);
        }
        else
        {
            WriteYamlScalarString(sw, propertyPath);
        }
    }

    private static void WritePrefabInstancesYaml(StreamWriter sw, ExportState state, CancellationToken cancellationToken)
    {
        if (state.PrefabInstances.Count == 0)
        {
            return;
        }

        for (int i = 0; i < state.PrefabInstances.Count; i++)
        {
            if ((i & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var pi = state.PrefabInstances[i];

            long parentTrId = pi.TransformParentFileId;
            if (parentTrId == 0 && pi.ParentTransform != null)
            {
                state.LocalFileIdByObject.TryGetValue(pi.ParentTransform, out parentTrId);
            }

            sw.Write("--- !u!1001 &");
            WriteInvariant(sw, pi.FileId);
            sw.WriteLine();
            sw.WriteLine("PrefabInstance:");
            sw.WriteLine("  m_ObjectHideFlags: 0");
            sw.WriteLine("  serializedVersion: 2");
            sw.WriteLine("  m_Modification:");
            sw.WriteLine("    serializedVersion: 3");
            sw.Write("    m_TransformParent: {fileID: ");
            WriteInvariant(sw, parentTrId);
            sw.WriteLine("}");

            if (pi.Modifications.Count == 0)
            {
                sw.WriteLine("    m_Modifications: []");
            }
            else
            {
                sw.WriteLine("    m_Modifications:");
                for (int m = 0; m < pi.Modifications.Count; m++)
                {
                    var mod = pi.Modifications[m];
                    sw.Write("    - target: {fileID: ");
                    WriteInvariant(sw, mod.TargetFileId);
                    if (!string.IsNullOrEmpty(mod.TargetGuid))
                    {
                        sw.Write(", guid: ");
                        sw.Write(mod.TargetGuid);
                        sw.Write(", type: ");
                        WriteInvariant(sw, mod.TargetType);
                    }
                    sw.WriteLine("}");
                    sw.Write("      propertyPath: ");
                    WriteYamlPropertyPath(sw, mod.PropertyPath);
                    sw.WriteLine();
                    sw.Write("      value: ");
                    WriteYamlScalarString(sw, mod.Value);
                    sw.WriteLine();
                    sw.Write("      objectReference: ");
                    if (!string.IsNullOrEmpty(mod.ObjectReferenceGuid) && mod.ObjectReferenceFileId > 0)
                    {
                        sw.Write("{fileID: ");
                        WriteInvariant(sw, mod.ObjectReferenceFileId);
                        sw.Write(", guid: ");
                        sw.Write(mod.ObjectReferenceGuid);
                        sw.Write(", type: ");
                        WriteInvariant(sw, mod.ObjectReferenceType);
                        sw.WriteLine("}");
                    }
                    else if (mod.ObjectReferenceFileId > 0)
                    {
                        sw.Write("{fileID: ");
                        WriteInvariant(sw, mod.ObjectReferenceFileId);
                        sw.WriteLine("}");
                    }
                    else
                    {
                        sw.WriteLine("{fileID: 0}");
                    }
                }
            }

            WritePrefabObjectRefArray(sw, "    m_RemovedComponents", pi.RemovedComponents);
            WritePrefabObjectRefArray(sw, "    m_RemovedGameObjects", pi.RemovedGameObjects);

            if (pi.AddedGameObjectFileIds.Count == 0)
            {
                sw.WriteLine("    m_AddedGameObjects: []");
            }
            else
            {
                sw.WriteLine("    m_AddedGameObjects:");
                for (int a = 0; a < pi.AddedGameObjectFileIds.Count; a++)
                {
                    sw.Write("    - targetCorrespondingSourceObject: {fileID: ");
                    WriteInvariant(sw, pi.SourcePrefabRootFileId);
                    sw.Write(", guid: ");
                    sw.Write(pi.SourcePrefabGuid);
                    sw.WriteLine(", type: 3}");
                    sw.WriteLine("      insertIndex: -1");
                    sw.Write("      addedObject: {fileID: ");
                    WriteInvariant(sw, pi.AddedGameObjectFileIds[a]);
                    sw.WriteLine("}");
                }
            }

            sw.WriteLine("    m_AddedComponents: []");
            sw.Write("  m_SourcePrefab: {fileID: ");
            WriteInvariant(sw, pi.SourcePrefabRootFileId);
            sw.Write(", guid: ");
            sw.Write(pi.SourcePrefabGuid);
            sw.WriteLine(", type: 3}");
        }
    }

    private static void WritePrefabObjectRefArray(StreamWriter sw, string prefixedKey, List<UnityPrefabObjectRef> refs)
    {
        if (refs.Count == 0)
        {
            sw.Write(prefixedKey);
            sw.WriteLine(": []");
            return;
        }

        sw.Write(prefixedKey);
        sw.WriteLine(":");
        for (int i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            sw.Write("    - {fileID: ");
            WriteInvariant(sw, r.FileId);
            if (!string.IsNullOrEmpty(r.Guid))
            {
                sw.Write(", guid: ");
                sw.Write(r.Guid);
                sw.Write(", type: ");
                WriteInvariant(sw, r.Type);
            }
            sw.WriteLine("}");
        }
    }

    private static YamlSerializationContext CreateYamlContext(string assetName, string assetType, AssetStudio.Object obj, ExportState state)
    {
        return new YamlSerializationContext(
            assetName,
            assetType,
            obj.assetsFile?.fileName ?? string.Empty,
            obj.m_PathID,
            obj.assetsFile,
            state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
            Math.Max(0, state.Options.MaxYamlCollectionElements),
            Math.Max(0, state.Options.MaxYamlByteArrayLength),
            injectParticleStructVersions: false,
            state);
    }

    private static void WriteRigidbodyYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"Rigidbody_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName);

        sw.Write("--- !u!54 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Rigidbody:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.WriteLine("  serializedVersion: 4");

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(assetName, "Rigidbody", obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key)) continue;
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

        // Clean Unity defaults when stripped TypeTree
        sw.WriteLine("  m_Mass: 1");
        sw.WriteLine("  m_Drag: 0");
        sw.WriteLine("  m_AngularDrag: 0.05");
        sw.WriteLine("  m_CenterOfMass: {x: 0, y: 0, z: 0}");
        sw.WriteLine("  m_InertiaTensor: {x: 1, y: 1, z: 1}");
        sw.WriteLine("  m_InertiaRotation: {x: 0, y: 0, z: 0, w: 1}");
        sw.WriteLine("  m_IncludeLayers:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_Bits: 0");
        sw.WriteLine("  m_ExcludeLayers:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_Bits: 0");
        sw.WriteLine("  m_ImplicitCom: 1");
        sw.WriteLine("  m_ImplicitTensor: 1");
        sw.WriteLine("  m_UseGravity: 1");
        sw.WriteLine("  m_IsKinematic: 0");
        sw.WriteLine("  m_Interpolate: 0");
        sw.WriteLine("  m_Constraints: 0");
        sw.WriteLine("  m_CollisionDetection: 0");
    }

    private static void WriteJointYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var (classId, typeName, serializedVer) = comp.Kind switch
        {
            ExportedComponentKind.FixedJoint => (138, "FixedJoint", 2),
            ExportedComponentKind.HingeJoint => (59, "HingeJoint", 2),
            ExportedComponentKind.SpringJoint => (145, "SpringJoint", 2),
            ExportedComponentKind.CharacterJoint => (144, "CharacterJoint", 2),
            _ => (153, "ConfigurableJoint", 2)
        };

        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"{typeName}_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName);

        sw.Write("--- !u!");
        WriteInvariant(sw, classId);
        sw.Write(" &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.Write(typeName);
        sw.WriteLine(":");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  serializedVersion: ");
        WriteInvariant(sw, serializedVer);
        sw.WriteLine();

        if (fields != null && fields.Count > 0)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(assetName, typeName, obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key)) continue;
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

        // Standard Unity defaults when TypeTree is stripped
        sw.WriteLine("  m_ConnectedBody: {fileID: 0}");
        sw.WriteLine("  m_ConnectedArticulationBody: {fileID: 0}");
        if (comp.Kind != ExportedComponentKind.FixedJoint)
        {
            sw.WriteLine("  m_Anchor: {x: 0, y: 0, z: 0}");
            sw.WriteLine("  m_Axis: {x: 1, y: 0, z: 0}");
            sw.WriteLine("  m_AutoConfigureConnectedAnchor: 1");
            sw.WriteLine("  m_ConnectedAnchor: {x: 0, y: 0, z: 0}");
        }
        sw.WriteLine("  m_BreakForce: 3.4028235e+38");
        sw.WriteLine("  m_BreakTorque: 3.4028235e+38");
        sw.WriteLine("  m_EnableCollision: 0");
        sw.WriteLine("  m_EnablePreprocessing: 1");
        sw.WriteLine("  m_MassScale: 1");
        sw.WriteLine("  m_ConnectedMassScale: 1");

        switch (comp.Kind)
        {
            case ExportedComponentKind.HingeJoint:
                sw.WriteLine("  m_UseSpring: 0");
                sw.WriteLine("  m_Spring: {spring: 0, damper: 0, targetPosition: 0}");
                sw.WriteLine("  m_UseMotor: 0");
                sw.WriteLine("  m_Motor: {targetVelocity: 0, force: 0, freeSpin: 0}");
                sw.WriteLine("  m_UseLimits: 0");
                sw.WriteLine("  m_Limits: {min: 0, max: 0, bounciness: 0, bounceMinVelocity: 0.2, contactDistance: 0}");
                break;
            case ExportedComponentKind.SpringJoint:
                sw.WriteLine("  m_Spring: 10");
                sw.WriteLine("  m_Damper: 0.2");
                sw.WriteLine("  m_MinDistance: 0");
                sw.WriteLine("  m_MaxDistance: 0");
                sw.WriteLine("  m_Tolerance: 0.025");
                break;
            case ExportedComponentKind.CharacterJoint:
                sw.WriteLine("  m_SwingAxis: {x: 0, y: 1, z: 0}");
                sw.WriteLine("  m_TwistLimitSpring: {spring: 0, damper: 0}");
                sw.WriteLine("  m_LowTwistLimit: {limit: -20, bounciness: 0, contactDistance: 0}");
                sw.WriteLine("  m_HighTwistLimit: {limit: 70, bounciness: 0, contactDistance: 0}");
                sw.WriteLine("  m_SwingLimitSpring: {spring: 0, damper: 0}");
                sw.WriteLine("  m_Swing1Limit: {limit: 40, bounciness: 0, contactDistance: 0}");
                sw.WriteLine("  m_Swing2Limit: {limit: 40, bounciness: 0, contactDistance: 0}");
                sw.WriteLine("  m_EnableProjection: 0");
                sw.WriteLine("  m_ProjectionDistance: 0.1");
                sw.WriteLine("  m_ProjectionAngle: 180");
                break;
            case ExportedComponentKind.ConfigurableJoint:
                sw.WriteLine("  m_SecondaryAxis: {x: 0, y: 1, z: 0}");
                sw.WriteLine("  m_XMotion: 2");
                sw.WriteLine("  m_YMotion: 2");
                sw.WriteLine("  m_ZMotion: 2");
                sw.WriteLine("  m_AngularXMotion: 2");
                sw.WriteLine("  m_AngularYMotion: 2");
                sw.WriteLine("  m_AngularZMotion: 2");
                sw.WriteLine("  m_RotationDriveMode: 0");
                sw.WriteLine("  m_ProjectionMode: 0");
                sw.WriteLine("  m_ProjectionDistance: 0.1");
                sw.WriteLine("  m_ProjectionAngle: 180");
                sw.WriteLine("  m_ConfiguredInWorldSpace: 0");
                sw.WriteLine("  m_SwapBodies: 0");
                break;
        }
    }

    private static void WriteNavMeshComponentYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var (classId, typeName) = comp.Kind switch
        {
            ExportedComponentKind.NavMeshAgent => (195, "NavMeshAgent"),
            ExportedComponentKind.NavMeshObstacle => (208, "NavMeshObstacle"),
            _ => (191, "OffMeshLink")
        };

        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"{typeName}_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName);

        sw.Write("--- !u!");
        WriteInvariant(sw, classId);
        sw.Write(" &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.Write(typeName);
        sw.WriteLine(":");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");

        if (fields != null && fields.Count > 0)
        {
            if (!fields.Contains("m_Enabled"))
            {
                sw.WriteLine("  m_Enabled: 1");
            }
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(assetName, typeName, obj, state);
            foreach (DictionaryEntry entry in fields)
            {
                var key = entry.Key?.ToString();
                if (string.IsNullOrWhiteSpace(key) || NativeComponentHeaderFields.Contains(key)) continue;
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

        sw.WriteLine("  m_Enabled: 1");
        switch (comp.Kind)
        {
            case ExportedComponentKind.NavMeshAgent:
                sw.WriteLine("  m_AgentTypeID: 0");
                sw.WriteLine("  m_Radius: 0.5");
                sw.WriteLine("  m_Speed: 3.5");
                sw.WriteLine("  m_Acceleration: 8");
                sw.WriteLine("  avoidancePriority: 50");
                sw.WriteLine("  m_AngularSpeed: 120");
                sw.WriteLine("  m_StoppingDistance: 0");
                sw.WriteLine("  m_AutoTraverseOffMeshLink: 1");
                sw.WriteLine("  m_AutoBraking: 1");
                sw.WriteLine("  m_AutoRepath: 1");
                sw.WriteLine("  m_Height: 2");
                sw.WriteLine("  BaseOffset: 0");
                sw.WriteLine("  WalkableMask: 4294967295");
                sw.WriteLine("  ObstacleAvoidanceType: 4");
                break;
            case ExportedComponentKind.NavMeshObstacle:
                sw.WriteLine("  m_Shape: 1");
                sw.WriteLine("  m_Extents: {x: 0.5, y: 0.5, z: 0.5}");
                sw.WriteLine("  m_MoveThreshold: 0.1");
                sw.WriteLine("  m_Carve: 0");
                sw.WriteLine("  m_CarveOnlyStationary: 1");
                sw.WriteLine("  m_Center: {x: 0, y: 0, z: 0}");
                sw.WriteLine("  m_TimeToStationary: 0.5");
                break;
            case ExportedComponentKind.OffMeshLink:
                sw.WriteLine("  m_AreaIndex: 0");
                sw.WriteLine("  m_AgentTypeID: 0");
                sw.WriteLine("  m_Start: {fileID: 0}");
                sw.WriteLine("  m_End: {fileID: 0}");
                sw.WriteLine("  m_CostOverride: -1");
                sw.WriteLine("  m_BiDirectional: 1");
                sw.WriteLine("  m_Activated: 1");
                sw.WriteLine("  m_AutoUpdatePositions: 0");
                break;
        }
    }

    private static void WriteVisualEffectYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var assetName = string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"VisualEffect_{obj.m_PathID}" : comp.OwnerGameObjectName;
        var fields = ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName);

        bool enabled = fields == null || ReadBoolField(fields, "m_Enabled", true);
        string initialEvent = fields?["m_InitialEventName"]?.ToString() ?? "OnPlay";
        bool initialEventOverriden = fields != null && ReadBoolField(fields, "m_InitialEventNameOverriden", false);
        int startSeed = fields != null ? ReadIntField(fields, "m_StartSeed", 0) : 0;
        bool resetSeedOnPlay = fields == null || ReadBoolField(fields, "m_ResetSeedOnPlay", true);
        bool allowInstancing = fields == null || ReadBoolField(fields, "m_AllowInstancing", true);
        int resourceVersion = fields != null ? ReadIntField(fields, "m_ResourceVersion", 1) : 1;

        sw.Write("--- !u!2083052967 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("VisualEffect:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.Write("  m_Asset: ");
        if (comp.ResolvedVfxAsset != null && comp.ResolvedVfxAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, VisualEffectAssetMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(comp.ResolvedVfxAsset.Guid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_InitialEventName: ");
        WriteYamlScalarString(sw, initialEvent);
        sw.WriteLine();
        sw.Write("  m_InitialEventNameOverriden: ");
        sw.WriteLine(initialEventOverriden ? "1" : "0");
        sw.Write("  m_StartSeed: ");
        WriteInvariant(sw, startSeed);
        sw.WriteLine();
        sw.Write("  m_ResetSeedOnPlay: ");
        sw.WriteLine(resetSeedOnPlay ? "1" : "0");
        sw.Write("  m_AllowInstancing: ");
        sw.WriteLine(allowInstancing ? "1" : "0");
        sw.Write("  m_ResourceVersion: ");
        WriteInvariant(sw, resourceVersion);
        sw.WriteLine();

        if (fields != null && fields.Contains("m_PropertySheet") && fields["m_PropertySheet"] != null)
        {
            state.YamlFieldPathScratch.Clear();
            var ctx = CreateYamlContext(assetName, "VisualEffect", obj, state);
            int savedLen = ctx.PushRootSegment("m_PropertySheet");
            try
            {
                WriteYamlProperty(sw, "m_PropertySheet", fields["m_PropertySheet"], indentSpaces: 2, depth: 0, ctx);
            }
            finally
            {
                ctx.PopSegment(savedLen);
            }
        }
        else
        {
            sw.WriteLine("  m_PropertySheet:");
            sw.WriteLine("    m_Float: {m_Array: []}");
            sw.WriteLine("    m_Vector2f: {m_Array: []}");
            sw.WriteLine("    m_Vector3f: {m_Array: []}");
            sw.WriteLine("    m_Vector4f: {m_Array: []}");
            sw.WriteLine("    m_Uint: {m_Array: []}");
            sw.WriteLine("    m_Int: {m_Array: []}");
            sw.WriteLine("    m_Matrix4x4f: {m_Array: []}");
            sw.WriteLine("    m_AnimationCurve: {m_Array: []}");
            sw.WriteLine("    m_Gradient: {m_Array: []}");
            sw.WriteLine("    m_NamedObject: {m_Array: []}");
            sw.WriteLine("    m_Bool: {m_Array: []}");
        }
    }

    // =========================================================================
    // Additive / Chunk Multi-Scene Export & EditorBuildSettings.asset Writer
    // =========================================================================

    public UnityProjectExportResult ExportAdditiveScenesToUnityProject(
        IReadOnlyList<UnityAdditiveSceneDescriptor> scenes,
        UnityProjectExportOptions options,
        Action<int, int, string>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            return BuildFailureResult(false, options, string.Empty, options.SceneName, "Output directory must not be empty.", 0);
        }

        if (scenes == null || scenes.Count == 0)
        {
            return BuildFailureResult(false, options, options.OutputDirectory, options.SceneName, "At least one scene descriptor is required for additive export.", 0);
        }

        var sw = Stopwatch.StartNew();
        var rootDirFull = Path.GetFullPath(options.OutputDirectory);
        var rootDirWithSep = rootDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        ExportState? state = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(rootDirFull);

            var projectSettingsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "ProjectSettings"));
            var assetsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "Assets"));
            var scenesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Scenes"));
            var materialsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Materials"));
            var meshesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Meshes"));
            var texturesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Textures"));

            state = new ExportState(rootDirWithSep, options);
            var firstRoots = scenes.SelectMany(static s => s.RootGameObjects ?? Array.Empty<GameObject>()).ToList();
            var unityVersion = DetectUnityVersion(firstRoots, options.UnityVersion);
            state.UnityVersion = unityVersion;

            // Pass 1: Index assets across ALL additive scenes into one shared deduplicated ExportState!
            var sceneSnapshots = new List<(
                UnityAdditiveSceneDescriptor Desc,
                string SafeName,
                string AssetRelPath,
                string FullPath,
                string Guid,
                int GameObjectCount,
                List<string> ReferencedAssetGuids)>(scenes.Count);
            var usedSceneFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            progressCallback?.Invoke(10, 100, $"Indexing {scenes.Count:N0} additive scene(s)...");
            for (int s = 0; s < scenes.Count; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var desc = scenes[s];
                if (desc?.RootGameObjects == null || desc.RootGameObjects.Count == 0)
                {
                    continue;
                }

                var safeName = state.AllocateUniqueAssetName(usedSceneFileNames, desc.SceneName, "Scene", s + 1);
                var sceneGuid = ComputeUnityAssetGuid("scene", desc.ScenePath, s, safeName);
                var sceneAssetRel = $"Assets/Scenes/{safeName}.unity";
                var sceneFullPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(scenesDir, safeName + ".unity"));

                state.ResetForNextAdditiveScene();
                CollectSceneGraph(desc.RootGameObjects, state, cancellationToken);
                DiscoverSceneLevelExtendedAssets(desc.RootGameObjects, state, cancellationToken);
                if (desc.PrefabInstances is { Count: > 0 })
                {
                    for (int p = 0; p < desc.PrefabInstances.Count; p++)
                    {
                        RegisterDescriptorPrefabInstance(desc.PrefabInstances[p], state);
                    }
                }

                var referencedGuids = CollectReferencedSharedAssetGuidsForCurrentScene(state);
                sceneSnapshots.Add((desc, safeName, sceneAssetRel, sceneFullPath, sceneGuid, state.SceneNodes.Count, referencedGuids));
            }

            if (sceneSnapshots.Count == 0)
            {
                sw.Stop();
                return BuildFailureResult(false, options, rootDirFull, options.SceneName, "No GameObjects were found across the additive scenes.", sw.ElapsedMilliseconds, state);
            }

            // Clear per-scene accumulators populated during Pass 1 asset discovery so Pass 2f counts
            // every scene component, GameObject, script usage, and diagnostic exactly once (zero 2x double-counting!).
            state.ResetPerSceneAccumulatorsAfterAdditivePrepass();

            // Pass 1b: Resolve SRP pipeline across the full shared material pool
            ResolveRenderPipelineForState(state);

            // Pass 2a: Write ProjectSettings (including EditorBuildSettings.asset!), Packages/manifest.json & folder metas
            progressCallback?.Invoke(20, 100, "Writing ProjectSettings and EditorBuildSettings.asset...");
            WriteProjectVersionTxt(rootDirWithSep, Path.Combine(projectSettingsDir, "ProjectVersion.txt"), unityVersion);
            WriteTagManagerAsset(rootDirWithSep, Path.Combine(projectSettingsDir, "TagManager.asset"), state);
            if (RequiresPackagesManifest(state))
            {
                var packagesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "Packages"));
                WritePackagesManifestJson(rootDirWithSep, packagesDir, state);
                WriteExtendedPackagesManifestEntries(rootDirWithSep, packagesDir, state);
            }
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Scenes.meta"), "Scenes");
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Materials.meta"), "Materials");
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Meshes.meta"), "Meshes");
            WriteFolderMeta(rootDirWithSep, Path.Combine(assetsDir, "Textures.meta"), "Textures");

            // Pass 2b-2e: Export deduplicated shared assets ONCE across all additive scenes
            if (options.ExportTextures && (state.TexturesToExport.Count > 0 || state.TerrainAssets.Count > 0 || state.NativeTerrainAssets.Count > 0))
            {
                progressCallback?.Invoke(30, 100, $"Exporting {state.TexturesToExport.Count:N0} shared texture(s)...");
                ExportTextures(state, texturesDir, cancellationToken);
            }
            if (options.ExportTextures && state.SpritesToExport.Count > 0)
            {
                ExportSprites(state, assetsDir, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportUiComponents && state.FontsToExport.Count > 0)
            {
                ExportFonts(state, assetsDir, cancellationToken);
            }
            if (options.ExportMeshes && state.MeshesToExport.Count > 0)
            {
                progressCallback?.Invoke(45, 100, $"Exporting {state.MeshesToExport.Count:N0} shared mesh(es)...");
                ExportMeshes(state, meshesDir, cancellationToken);
            }
            if (options.ExportTerrains && state.TerrainAssets.Count > 0)
            {
                ExportTerrains(state, meshesDir, texturesDir, materialsDir, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportTerrains && (state.NativeTerrainAssets.Count > 0 || state.TerrainLayersToExport.Count > 0))
            {
                ExportNativeTerrains(state, assetsDir, texturesDir, cancellationToken);
            }
            if (options.ExportMaterials && state.MaterialsToExport.Count > 0)
            {
                progressCallback?.Invoke(60, 100, $"Exporting {state.MaterialsToExport.Count:N0} shared material(s)...");
                ExportMaterials(state, materialsDir, cancellationToken);
            }
            ExportExtendedUnityAssets(state, assetsDir, texturesDir, meshesDir, materialsDir, cancellationToken);
            if (options.ExportColliders && options.ExportColliderAuxiliaryMeshes && state.ColliderAuxiliaryTargets.Count > 0)
            {
                ExportColliderAuxiliaryMeshes(state, assetsDir, cancellationToken);
            }
            state.ColliderAuxiliaryTargets.Clear();

            // Pass 2f: Stream each additive scene (.unity + .unity.meta) individually to keep scene-node RAM O(1)!
            var additiveManifestEntries = new List<UnityAdditiveSceneManifestEntry>(sceneSnapshots.Count);
            var sharedDependencyMap = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            var buildSettingsScenes = new List<(string AssetPath, string Guid, bool Enabled)>(sceneSnapshots.Count);
            string primarySceneFilePath = string.Empty;
            string primarySceneName = SanitizeFileName(options.SceneName, sceneSnapshots[0].SafeName);
            int totalSceneGameObjects = 0;

            for (int s = 0; s < sceneSnapshots.Count; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snap = sceneSnapshots[s];
                progressCallback?.Invoke(65 + (int)(25.0 * (s + 1) / sceneSnapshots.Count), 100, $"Streaming additive scene '{snap.SafeName}.unity'...");

                state.ResetForNextAdditiveScene();
                CollectSceneGraph(snap.Desc.RootGameObjects, state, cancellationToken);
                DiscoverSceneLevelExtendedAssets(snap.Desc.RootGameObjects, state, cancellationToken);
                if (snap.Desc.PrefabInstances is { Count: > 0 })
                {
                    for (int p = 0; p < snap.Desc.PrefabInstances.Count; p++)
                    {
                        RegisterDescriptorPrefabInstance(snap.Desc.PrefabInstances[p], state);
                    }
                }

                WriteUnitySceneFile(snap.FullPath, state, cancellationToken);
                WriteSceneMetaFile(EnsureConfinedPath(rootDirWithSep, snap.FullPath + ".meta"), snap.Guid);

                bool isPrimary = snap.Desc.IsPrimary || (s == 0 && !sceneSnapshots.Any(static x => x.Desc.IsPrimary));
                if (isPrimary || string.IsNullOrEmpty(primarySceneFilePath))
                {
                    primarySceneFilePath = snap.FullPath;
                    primarySceneName = snap.SafeName;
                }

                totalSceneGameObjects += state.SceneNodes.Count;
                buildSettingsScenes.Add((snap.AssetRelPath, snap.Guid, snap.Desc.EnabledInBuildSettings));

                foreach (var assetGuid in snap.ReferencedAssetGuids)
                {
                    if (!sharedDependencyMap.TryGetValue(assetGuid, out var users))
                    {
                        users = new List<string>();
                        sharedDependencyMap[assetGuid] = users;
                    }
                    if (!users.Contains(snap.SafeName, StringComparer.Ordinal))
                    {
                        users.Add(snap.SafeName);
                    }
                }

                additiveManifestEntries.Add(new UnityAdditiveSceneManifestEntry
                {
                    SceneName = snap.SafeName,
                    AssetPath = snap.AssetRelPath,
                    Guid = snap.Guid,
                    BuildIndex = s,
                    IsPrimary = isPrimary,
                    EnabledInBuildSettings = snap.Desc.EnabledInBuildSettings,
                    ChunkId = snap.Desc.ChunkId,
                    ChunkOriginX = snap.Desc.ChunkOrigin?.X,
                    ChunkOriginY = snap.Desc.ChunkOrigin?.Y,
                    ChunkOriginZ = snap.Desc.ChunkOrigin?.Z,
                    GameObjects = state.SceneNodes.Count,
                    SharedAssetGuids = snap.ReferencedAssetGuids
                });
            }

            // Write ProjectSettings/EditorBuildSettings.asset linking every additive scene with exact GUID!
            WriteEditorBuildSettingsAsset(rootDirWithSep, Path.Combine(projectSettingsDir, "EditorBuildSettings.asset"), buildSettingsScenes);

            // Pass 2g: Optional managed C# scripts callback (matches ExportCore).
            UnityProjectScriptExportSummary? scriptSummary = null;
            if (options.IncludeScriptsCallback != null)
            {
                var scriptsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Scripts"));
                scriptSummary = options.IncludeScriptsCallback(scriptsDir, cancellationToken);
                var scriptsMetaPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(assetsDir, "Scripts.meta"));
                if (!File.Exists(scriptsMetaPath))
                {
                    WriteFolderMeta(rootDirWithSep, scriptsMetaPath, "Scripts");
                }
            }

            state.AdditiveSceneEntries.AddRange(additiveManifestEntries);
            foreach (var kv in sharedDependencyMap)
            {
                if (kv.Value.Count > 1)
                {
                    state.SharedCrossSceneDependencies[kv.Key] = kv.Value;
                }
            }
            state.TotalAdditiveGameObjectsOverride = totalSceneGameObjects;

            string? unityPackagePath = null;
            if (options.AlsoBuildUnityPackage)
            {
                var targetPackagePath = !string.IsNullOrWhiteSpace(options.UnityPackageOutputPath)
                    ? Path.GetFullPath(options.UnityPackageOutputPath)
                    : rootDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".unitypackage";
                var packageExporter = new UnityPackageExporterService();
                var pkgResult = packageExporter.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = rootDirFull,
                    OutputPackagePath = targetPackagePath,
                    IncludeScripts = true,
                    OverwriteExisting = true,
                    ThrowOnCancellation = options.ThrowOnCancellation
                }, ct: cancellationToken);
                if (!pkgResult.Success)
                {
                    sw.Stop();
                    return BuildFailureResult(false, options, rootDirFull, primarySceneName, $"Additive scenes exported, but .unitypackage packing failed: {pkgResult.ErrorMessage}", sw.ElapsedMilliseconds, state, primarySceneFilePath);
                }
                unityPackagePath = pkgResult.OutputPackagePath;
            }

            sw.Stop();

            UnityProjectExportManifest? manifest = null;
            string? manifestPath = null;
            if (options.WriteManifest)
            {
                manifest = BuildManifest(options, primarySceneName, unityVersion, sw.ElapsedMilliseconds, rootDirFull, primarySceneFilePath, null, unityPackagePath, state, scriptSummary);
                manifestPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(rootDirFull, "ExportManifest.json"));
                using var manifestFs = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
                JsonSerializer.Serialize(manifestFs, manifest, ManifestJsonOptions);
            }

            var stats = manifest?.Statistics ?? BuildStatistics(state);
            var unifiedDiagnostics = manifest?.Diagnostics ?? BuildUnifiedDiagnostics(state, options);
            var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, unifiedDiagnostics);
            var outcomeStatus = ExportReport.ComputeOutcomeStatus(Math.Max(1, totalSceneGameObjects), skippedCount, partialCount, failedCount);
            var buildIdentity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);

            var report = new ExportReport
            {
                Operation = "UnityAdditiveScenesExport",
                Status = outcomeStatus,
                ExporterVersion = buildIdentity.DisplayVersion,
                CommitHash = buildIdentity.CommitHash,
                BuildChannel = buildIdentity.BuildChannel,
                ElapsedMs = sw.ElapsedMilliseconds,
                InputPath = options.ScenePath ?? string.Empty,
                OutputDirectory = rootDirFull,
                Options = BuildExportOptionsDictionary(options),
                ExportedCount = stats.UniqueMeshes + stats.UniqueMaterials + stats.UniqueTextures + sceneSnapshots.Count,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = 0,
                MissingDependencies = manifest?.MissingDependencies ?? new List<string>(),
                Diagnostics = unifiedDiagnostics
            };

            return new UnityProjectExportResult
            {
                Success = true,
                Status = outcomeStatus,
                IsPartial = state.TruncationDiagnostics.Count > 0 || outcomeStatus == ExportOutcomeStatus.Partial,
                OutputDirectory = rootDirFull,
                SceneFilePath = primarySceneFilePath,
                UnityPackagePath = unityPackagePath,
                ManifestPath = manifestPath,
                Manifest = manifest,
                Report = report,
                TruncationDiagnostics = new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics),
                SceneName = primarySceneName,
                SummaryMessage = $"Exported {sceneSnapshots.Count:N0} additive scene(s) ({totalSceneGameObjects:N0} total GameObjects, {state.SharedCrossSceneDependencies.Count:N0} shared cross-scene asset(s)) -> {rootDirFull}"
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (options.ThrowOnCancellation) throw;
            return BuildCancelledResult(false, options, rootDirFull, options.SceneName, sw.ElapsedMilliseconds, state);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildFailureResult(false, options, rootDirFull, options.SceneName, ex.Message, sw.ElapsedMilliseconds, state);
        }
    }

    private static List<string> CollectReferencedSharedAssetGuidsForCurrentScene(ExportState state)
    {
        var guids = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            var comps = state.SceneNodes[i].Components;
            for (int c = 0; c < comps.Count; c++)
            {
                var comp = comps[c];
                if (comp.ResolvedMesh != null) guids.Add(comp.ResolvedMesh.Guid);
                if (comp.ResolvedMaterials != null)
                {
                    for (int m = 0; m < comp.ResolvedMaterials.Count; m++)
                    {
                        var mat = comp.ResolvedMaterials[m];
                        if (mat != null)
                        {
                            guids.Add(mat.Guid);
                            for (int t = 0; t < mat.ResolvedTexEnvs.Count; t++)
                            {
                                var tex = mat.ResolvedTexEnvs[t].Texture;
                                if (tex != null) guids.Add(tex.Guid);
                            }
                        }
                    }
                }
                if (comp.ResolvedNativeTerrain != null)
                {
                    guids.Add(comp.ResolvedNativeTerrain.TerrainDataGuid);
                    for (int l = 0; l < comp.ResolvedNativeTerrain.Layers.Count; l++)
                    {
                        guids.Add(comp.ResolvedNativeTerrain.Layers[l].Guid);
                    }
                }
                if (comp.ResolvedVfxAsset != null) guids.Add(comp.ResolvedVfxAsset.Guid);
            }
        }
        return guids.ToList();
    }

    private static void WriteEditorBuildSettingsAsset(
        string rootDirWithSep,
        string filePath,
        IReadOnlyList<(string AssetPath, string Guid, bool Enabled)> scenes)
    {
        var confined = EnsureConfinedPath(rootDirWithSep, filePath);
        using var fs = new FileStream(confined, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.WriteLine("--- !u!159 &1");
        sw.WriteLine("EditorBuildSettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 2");
        if (scenes.Count == 0)
        {
            sw.WriteLine("  m_Scenes: []");
        }
        else
        {
            sw.WriteLine("  m_Scenes:");
            for (int i = 0; i < scenes.Count; i++)
            {
                var (assetPath, guid, enabled) = scenes[i];
                sw.Write("  - enabled: ");
                sw.WriteLine(enabled ? "1" : "0");
                sw.Write("    path: ");
                WriteYamlScalarString(sw, assetPath);
                sw.WriteLine();
                sw.Write("    guid: ");
                sw.WriteLine(guid);
            }
        }
        sw.WriteLine("  m_configObjects: {}");
    }

    private static bool RequiresPackagesManifest(ExportState state)
    {
        return state.RequiresUguiPackage
            || state.RequiresTextMeshProPackage
            || state.RequiresParticleSystemModule
            || state.RequiresUrpPackage
            || state.RequiresHdrpPackage
            || state.RequiresVfxGraphPackage
            || state.RequiresUiToolkitPackage
            || state.RequiresAiNavigationPackage;
    }

    private static void WriteExtendedPackagesManifestEntries(string rootDirWithSep, string packagesDir, ExportState state)
    {
        if (!state.RequiresVfxGraphPackage && !state.RequiresAiNavigationPackage && !state.RequiresUiToolkitPackage)
        {
            return;
        }

        var manifestPath = EnsureConfinedPath(rootDirWithSep, Path.Combine(packagesDir, "manifest.json"));
        var deps = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (doc.RootElement.TryGetProperty("dependencies", out var existingDeps) && existingDeps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in existingDeps.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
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

        if (state.RequiresVfxGraphPackage)
        {
            deps["com.unity.visualeffectgraph"] = ResolveSrpPackageVersion(state.UnityVersion);
        }
        if (state.RequiresAiNavigationPackage)
        {
            deps["com.unity.modules.ai"] = "1.0.0";
        }
        if (state.RequiresUiToolkitPackage)
        {
            deps["com.unity.modules.uielements"] = "1.0.0";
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

    private static List<UnityProjectTerrainExportEntry> BuildTerrainExportManifestEntries(ExportState state)
    {
        var list = new List<UnityProjectTerrainExportEntry>(state.TerrainAssets.Count + state.NativeTerrainAssets.Count);

        for (int i = 0; i < state.NativeTerrainAssets.Count; i++)
        {
            var nt = state.NativeTerrainAssets[i];
            var td = nt.TerrainData;
            var size = td.m_Heightmap?.TerrainSize ?? Vector3.Zero;
            list.Add(new UnityProjectTerrainExportEntry
            {
                TerrainName = nt.SafeName,
                SourceFile = td.assetsFile?.fileName ?? string.Empty,
                PathId = td.m_PathID,
                Mode = nt.FellBackToMesh ? "ConvertedMeshFallback" : "NativeTerrainData",
                FallbackReason = nt.FallbackReason,
                TerrainDataAssetPath = nt.Exported ? nt.TerrainDataRelativeAssetPath : null,
                TerrainDataGuid = nt.Exported ? nt.TerrainDataGuid : null,
                TerrainLayerCount = nt.Layers.Count,
                AlphamapTextureCount = nt.AlphamapTextures.Count(static t => t != null && t.Exported),
                HasHoles = td.m_Heightmap?.m_Holes is { Length: > 0 },
                DetailPrototypeCount = td.m_DetailDatabase?.m_DetailPrototypes?.Count ?? 0,
                DetailPatchCount = td.m_DetailDatabase?.m_Patches?.Count ?? 0,
                TreePrototypeCount = td.m_DetailDatabase?.m_TreePrototypes?.Count ?? 0,
                TreeInstanceCount = td.m_DetailDatabase?.m_TreeInstances?.Count ?? 0,
                HeightmapResolution = td.m_Heightmap?.m_Resolution ?? 0,
                SizeX = size.X,
                SizeY = size.Y,
                SizeZ = size.Z
            });
        }

        for (int i = 0; i < state.TerrainAssets.Count; i++)
        {
            var mt = state.TerrainAssets[i];
            var td = mt.TerrainData;
            var size = td.m_Heightmap?.TerrainSize ?? Vector3.Zero;
            list.Add(new UnityProjectTerrainExportEntry
            {
                TerrainName = mt.SafeName,
                SourceFile = td.assetsFile?.fileName ?? string.Empty,
                PathId = td.m_PathID,
                Mode = mt.IsFallbackFromNative ? "ConvertedMeshFallback" : "ConvertedMesh",
                FallbackReason = mt.FallbackReason,
                TerrainDataAssetPath = null,
                TerrainDataGuid = null,
                TerrainLayerCount = td.m_SplatDatabase?.m_TerrainLayers?.Count ?? td.m_SplatDatabase?.m_Splats?.Count ?? 0,
                AlphamapTextureCount = td.m_SplatDatabase?.m_AlphaTextures?.Count ?? 0,
                HasHoles = td.m_Heightmap?.m_Holes is { Length: > 0 },
                DetailPrototypeCount = td.m_DetailDatabase?.m_DetailPrototypes?.Count ?? 0,
                DetailPatchCount = td.m_DetailDatabase?.m_Patches?.Count ?? 0,
                TreePrototypeCount = td.m_DetailDatabase?.m_TreePrototypes?.Count ?? 0,
                TreeInstanceCount = td.m_DetailDatabase?.m_TreeInstances?.Count ?? 0,
                HeightmapResolution = td.m_Heightmap?.m_Resolution ?? 0,
                SizeX = size.X,
                SizeY = size.Y,
                SizeZ = size.Z
            });
        }

        return list;
    }
}
