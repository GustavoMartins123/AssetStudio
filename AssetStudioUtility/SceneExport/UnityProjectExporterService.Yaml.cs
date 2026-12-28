using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private const int YamlHexChunkBytes = 256;
    private static readonly ShadowSettings DefaultShadowSettings = new();

    private static ReadOnlySpan<char> IndentSpaces64 => "                                                                ";
    private static ReadOnlySpan<char> LowerHexDigits => "0123456789abcdef";

    // Streaming Unity YAML 1.1 Scene (.unity) & Standalone Prefab (.prefab) Writers

    private static void WriteUnitySceneFile(string scenePath, ExportState state, CancellationToken cancellationToken)
    {
        using var fs = new FileStream(scenePath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");

        WriteSceneSettingsHeader(sw, state);

        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            if ((i & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var node = state.SceneNodes[i];
            WriteGameObjectYaml(sw, node);

            for (int c = 0; c < node.Components.Count; c++)
            {
                WriteComponentYaml(sw, node, node.Components[c], state);
            }
        }

        WritePrefabInstancesYaml(sw, state, cancellationToken);
    }

    private static void WriteUnityPrefabFile(string prefabPath, ExportState state, CancellationToken cancellationToken)
    {
        using var fs = new FileStream(prefabPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");

        // Authentic Unity Prefab Variant .prefab files emit the ClassID 1001 PrefabInstance root plus only added objects/components.
        if (state.PrefabRootObject != null && state.Options.PrefabVariantSource != null && state.PrefabInstances.Count > 0)
        {
            WritePrefabInstancesYaml(sw, state, cancellationToken);

            var addedGoIds = new HashSet<long>();
            var addedCompIds = new HashSet<long>();
            for (int p = 0; p < state.PrefabInstances.Count; p++)
            {
                var pi = state.PrefabInstances[p];
                for (int a = 0; a < pi.AddedGameObjectFileIds.Count; a++)
                {
                    addedGoIds.Add(pi.AddedGameObjectFileIds[a]);
                }
                for (int a = 0; a < pi.AddedComponents.Count; a++)
                {
                    addedCompIds.Add(pi.AddedComponents[a].AddedObjectFileId);
                }
            }

            if (addedGoIds.Count > 0 || addedCompIds.Count > 0)
            {
                // Include descendants of added GameObjects as well.
                var expandedAddedGoIds = new HashSet<long>(addedGoIds);
                if (addedGoIds.Count > 0)
                {
                    var nodeByTrId = new Dictionary<long, SceneNodeRecord>(state.SceneNodes.Count);
                    var stack = new Stack<SceneNodeRecord>();
                    for (int i = 0; i < state.SceneNodes.Count; i++)
                    {
                        var n = state.SceneNodes[i];
                        if (n.TransformFileId > 0) nodeByTrId[n.TransformFileId] = n;
                        if (addedGoIds.Contains(n.GameObjectFileId)) stack.Push(n);
                    }
                    while (stack.Count > 0)
                    {
                        var cur = stack.Pop();
                        var tr = cur.Transform;
                        if (tr?.m_Children == null) continue;
                        for (int c = 0; c < tr.m_Children.Length; c++)
                        {
                            var cp = tr.m_Children[c];
                            if (cp != null && !cp.IsNull
                                && TryLookupLocalFileId(tr.assetsFile, cp.m_FileID, cp.m_PathID, state, out long childTrId)
                                && nodeByTrId.TryGetValue(childTrId, out var childNode)
                                && expandedAddedGoIds.Add(childNode.GameObjectFileId))
                            {
                                stack.Push(childNode);
                            }
                        }
                    }
                }

                for (int i = 0; i < state.SceneNodes.Count; i++)
                {
                    if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var node = state.SceneNodes[i];
                    if (expandedAddedGoIds.Contains(node.GameObjectFileId))
                    {
                        WriteGameObjectYaml(sw, node);
                        for (int c = 0; c < node.Components.Count; c++)
                        {
                            WriteComponentYaml(sw, node, node.Components[c], state);
                        }
                    }
                    else if (addedCompIds.Count > 0)
                    {
                        for (int c = 0; c < node.Components.Count; c++)
                        {
                            if (addedCompIds.Contains(node.Components[c].FileId))
                            {
                                WriteComponentYaml(sw, node, node.Components[c], state);
                            }
                        }
                    }
                }
            }

            return;
        }

        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            if ((i & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var node = state.SceneNodes[i];
            WriteGameObjectYaml(sw, node);

            for (int c = 0; c < node.Components.Count; c++)
            {
                WriteComponentYaml(sw, node, node.Components[c], state);
            }
        }

        WritePrefabInstancesYaml(sw, state, cancellationToken);
    }

    private static void WriteSceneSettingsHeader(StreamWriter sw, ExportState state)
    {
        sw.WriteLine("--- !u!29 &1");
        sw.WriteLine("OcclusionCullingSettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 2");
        sw.WriteLine("  m_OcclusionBakeSettings:");
        sw.WriteLine("    smallestOccluder: 5");
        sw.WriteLine("    smallestHole: 0.25");
        sw.WriteLine("    backfaceThreshold: 100");
        sw.WriteLine("  m_SceneGUID: 00000000000000000000000000000000");
        sw.WriteLine("  m_OcclusionCullingData: {fileID: 0}");

        sw.WriteLine("--- !u!104 &2");
        sw.WriteLine("RenderSettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 9");
        sw.WriteLine("  m_Fog: 0");
        sw.WriteLine("  m_FogColor: {r: 0.5, g: 0.5, b: 0.5, a: 1}");
        sw.WriteLine("  m_FogMode: 3");
        sw.WriteLine("  m_FogDensity: 0.01");
        sw.WriteLine("  m_LinearFogStart: 0");
        sw.WriteLine("  m_LinearFogEnd: 300");
        sw.WriteLine("  m_AmbientSkyColor: {r: 0.212, g: 0.227, b: 0.259, a: 1}");
        sw.WriteLine("  m_AmbientEquatorColor: {r: 0.114, g: 0.125, b: 0.133, a: 1}");
        sw.WriteLine("  m_AmbientGroundColor: {r: 0.047, g: 0.043, b: 0.035, a: 1}");
        sw.WriteLine("  m_AmbientIntensity: 1");
        sw.WriteLine("  m_AmbientMode: 0");
        sw.WriteLine("  m_SubtractiveShadowColor: {r: 0.42, g: 0.478, b: 0.627, a: 1}");
        sw.WriteLine("  m_SkyboxMaterial: {fileID: 0}");
        sw.WriteLine("  m_HaloStrength: 0.5");
        sw.WriteLine("  m_FlareStrength: 1");
        sw.WriteLine("  m_FlareFadeSpeed: 3");
        sw.WriteLine("  m_HaloTexture: {fileID: 0}");
        sw.WriteLine("  m_SpotCookie: {fileID: 0}");
        sw.WriteLine("  m_DefaultReflectionMode: 0");
        sw.WriteLine("  m_DefaultReflectionResolution: 128");
        sw.WriteLine("  m_ReflectionBounces: 1");
        sw.WriteLine("  m_ReflectionIntensity: 1");
        sw.WriteLine("  m_CustomReflection: {fileID: 0}");
        sw.WriteLine("  m_Sun: {fileID: 0}");

        sw.WriteLine("--- !u!157 &3");
        sw.WriteLine("LightmapSettings:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  serializedVersion: 12");
        sw.WriteLine("  m_GIWorkflowMode: 1");
        sw.WriteLine("  m_GISettings:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_BounceScale: 1");
        sw.WriteLine("    m_IndirectOutputScale: 1");
        sw.WriteLine("    m_AlbedoBoost: 1");
        sw.WriteLine("    m_EnvironmentLightingMode: 0");
        sw.WriteLine("    m_EnableBakedLightmaps: 1");
        sw.WriteLine("    m_EnableRealtimeLightmaps: 0");
        sw.WriteLine("  m_LightmapEditorSettings:");
        sw.WriteLine("    serializedVersion: 12");
        sw.WriteLine("    m_Resolution: 2");
        sw.WriteLine("    m_BakeResolution: 40");
        sw.WriteLine("  m_LightingDataAsset: {fileID: 0}");
        sw.WriteLine("  m_LightingSettings: {fileID: 0}");

        sw.WriteLine("--- !u!196 &4");
        sw.WriteLine("NavMeshSettings:");
        sw.WriteLine("  serializedVersion: 2");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_BuildSettings:");
        sw.WriteLine("    serializedVersion: 3");
        sw.WriteLine("    agentTypeID: 0");
        sw.WriteLine("    agentRadius: 0.5");
        sw.WriteLine("    agentHeight: 2");
        sw.WriteLine("    agentSlope: 45");
        sw.WriteLine("    agentClimb: 0.4");
        if (state.PrimaryNavMeshData != null && state.PrimaryNavMeshData.Exported)
        {
            sw.Write("  m_NavMeshData: {fileID: ");
            WriteInvariant(sw, NavMeshDataMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(state.PrimaryNavMeshData.Guid);
            sw.WriteLine(", type: 2}");
        }
        else
        {
            sw.WriteLine("  m_NavMeshData: {fileID: 0}");
        }
    }

    private static void WriteGameObjectYaml(StreamWriter sw, SceneNodeRecord node)
    {
        var go = node.GameObject;
        sw.Write("--- !u!1 &");
        WriteInvariant(sw, node.GameObjectFileId);
        sw.WriteLine();
        sw.WriteLine("GameObject:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, node);
        sw.WriteLine("  serializedVersion: 6");
        if (node.Components.Count == 0)
        {
            sw.WriteLine("  m_Component: []");
        }
        else
        {
            sw.WriteLine("  m_Component:");
            for (int i = 0; i < node.Components.Count; i++)
            {
                sw.Write("  - component: {fileID: ");
                WriteInvariant(sw, node.Components[i].FileId);
                sw.WriteLine("}");
            }
        }
        sw.Write("  m_Layer: ");
        WriteInvariant(sw, go.m_Layer);
        sw.WriteLine();
        sw.Write("  m_Name: ");
        if (string.IsNullOrEmpty(go.m_Name))
        {
            sw.Write("GameObject_");
            WriteInvariant(sw, go.m_PathID);
        }
        else
        {
            WriteYamlScalarString(sw, go.m_Name);
        }
        sw.WriteLine();
        sw.Write("  m_TagString: ");
        WriteYamlScalarString(sw, ResolveUnityTagString(go.m_Tag));
        sw.WriteLine();
        sw.WriteLine("  m_Icon: {fileID: 0}");
        sw.WriteLine("  m_NavMeshLayer: 0");
        sw.WriteLine("  m_StaticEditorFlags: 0");
        sw.Write("  m_IsActive: ");
        sw.WriteLine(go.m_IsActive ? "1" : "0");
    }

    private static void WriteComponentYaml(
        StreamWriter sw,
        SceneNodeRecord node,
        ExportedComponentRecord comp,
        ExportState state)
    {
        switch (comp.Kind)
        {
            case ExportedComponentKind.Transform:
            case ExportedComponentKind.RectTransform:
                WriteTransformYaml(sw, node, comp, state);
                break;
            case ExportedComponentKind.MeshFilter:
                WriteMeshFilterYaml(sw, comp);
                break;
            case ExportedComponentKind.MeshRenderer:
                WriteMeshRendererYaml(sw, comp);
                break;
            case ExportedComponentKind.SkinnedMeshRenderer:
                WriteSkinnedMeshRendererYaml(sw, comp, state);
                break;
            case ExportedComponentKind.Camera:
                WriteCameraYaml(sw, comp);
                break;
            case ExportedComponentKind.Light:
                WriteLightYaml(sw, comp);
                break;
            case ExportedComponentKind.LODGroup:
                WriteLodGroupYaml(sw, comp, state);
                break;
            case ExportedComponentKind.BoxCollider:
            case ExportedComponentKind.SphereCollider:
            case ExportedComponentKind.CapsuleCollider:
            case ExportedComponentKind.MeshCollider:
                WriteColliderYaml(sw, comp, state);
                break;
            case ExportedComponentKind.MonoBehaviour:
                WriteMonoBehaviourYaml(sw, comp, state);
                break;
            case ExportedComponentKind.TerrainMeshFilter:
                WriteTerrainMeshFilterYaml(sw, comp);
                break;
            case ExportedComponentKind.TerrainMeshRenderer:
                WriteTerrainMeshRendererYaml(sw, comp);
                break;
            case ExportedComponentKind.TerrainNative:
                WriteNativeTerrainComponentYaml(sw, comp, state);
                break;
            case ExportedComponentKind.TerrainCollider:
                WriteTerrainColliderYaml(sw, comp, state);
                break;
            case ExportedComponentKind.Canvas:
                WriteCanvasYaml(sw, comp, state);
                break;
            case ExportedComponentKind.CanvasGroup:
                WriteCanvasGroupYaml(sw, comp, state);
                break;
            case ExportedComponentKind.CanvasRenderer:
                WriteCanvasRendererYaml(sw, comp, state);
                break;
            case ExportedComponentKind.ParticleSystem:
                WriteParticleSystemYaml(sw, comp, state);
                break;
            case ExportedComponentKind.ParticleSystemRenderer:
                WriteParticleSystemRendererYaml(sw, comp, state);
                break;
            case ExportedComponentKind.Rigidbody:
                WriteRigidbodyYaml(sw, comp, state);
                break;
            case ExportedComponentKind.Rigidbody2D:
                WriteRigidbody2DYaml(sw, comp, state);
                break;
            case ExportedComponentKind.FixedJoint:
            case ExportedComponentKind.HingeJoint:
            case ExportedComponentKind.SpringJoint:
            case ExportedComponentKind.CharacterJoint:
            case ExportedComponentKind.ConfigurableJoint:
                WriteJointYaml(sw, comp, state);
                break;
            case ExportedComponentKind.NavMeshAgent:
            case ExportedComponentKind.NavMeshObstacle:
            case ExportedComponentKind.OffMeshLink:
                WriteNavMeshComponentYaml(sw, comp, state);
                break;
            case ExportedComponentKind.VisualEffect:
                WriteVisualEffectYaml(sw, comp, state);
                break;
            case ExportedComponentKind.PlayableDirector:
                WritePlayableDirectorYaml(sw, comp, state);
                break;
            case ExportedComponentKind.Animator:
                WriteAnimatorComponentYaml(sw, comp);
                break;
            case ExportedComponentKind.AudioSource:
                WriteAudioSourceComponentYaml(sw, comp, state);
                break;
        }
    }

    private static void WriteTransformYaml(StreamWriter sw, SceneNodeRecord node, ExportedComponentRecord comp, ExportState state)
    {
        var tr = (Transform)comp.SourceObject!;
        bool isRect = tr is RectTransform;

        sw.Write(isRect ? "--- !u!224 &" : "--- !u!4 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine(isRect ? "RectTransform:" : "Transform:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, node, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        var localRot = node.OverrideLocalRotation ?? tr.m_LocalRotation;
        var localPos = node.OverrideLocalPosition ?? tr.m_LocalPosition;
        var localScale = node.OverrideLocalScale ?? tr.m_LocalScale;
        sw.Write("  m_LocalRotation: {x: ");
        WriteFloat(sw, localRot.X);
        sw.Write(", y: ");
        WriteFloat(sw, localRot.Y);
        sw.Write(", z: ");
        WriteFloat(sw, localRot.Z);
        sw.Write(", w: ");
        WriteFloat(sw, localRot.W, 1f);
        sw.WriteLine("}");
        sw.Write("  m_LocalPosition: {x: ");
        WriteFloat(sw, localPos.X);
        sw.Write(", y: ");
        WriteFloat(sw, localPos.Y);
        sw.Write(", z: ");
        WriteFloat(sw, localPos.Z);
        sw.WriteLine("}");
        sw.Write("  m_LocalScale: {x: ");
        WriteFloat(sw, localScale.X, 1f);
        sw.Write(", y: ");
        WriteFloat(sw, localScale.Y, 1f);
        sw.Write(", z: ");
        WriteFloat(sw, localScale.Z, 1f);
        sw.WriteLine("}");

        var childIds = state.ScratchFileIds;
        childIds.Clear();
        if (tr.m_Children != null)
        {
            for (int i = 0; i < tr.m_Children.Length; i++)
            {
                var childPtr = tr.m_Children[i];
                if (childPtr != null && !childPtr.IsNull && TryLookupLocalFileId(tr.assetsFile, childPtr.m_FileID, childPtr.m_PathID, state, out long childId))
                {
                    childIds.Add(childId);
                }
            }
        }
        if (node.ExtraChildTransformFileIds is { Count: > 0 })
        {
            childIds.AddRange(node.ExtraChildTransformFileIds);
        }

        if (childIds.Count == 0)
        {
            sw.WriteLine("  m_Children: []");
        }
        else
        {
            sw.WriteLine("  m_Children:");
            for (int i = 0; i < childIds.Count; i++)
            {
                sw.Write("  - {fileID: ");
                WriteInvariant(sw, childIds[i]);
                sw.WriteLine("}");
            }
        }

        bool isPrefabRoot = state.PrefabRootObject != null && ReferenceEquals(node.GameObject, state.PrefabRootObject);
        long fatherId = 0;
        if (node.OverrideFatherFileId.HasValue)
        {
            fatherId = node.OverrideFatherFileId.Value;
        }
        else if (!isPrefabRoot && tr.m_Father != null && !tr.m_Father.IsNull)
        {
            TryLookupLocalFileId(tr.assetsFile, tr.m_Father.m_FileID, tr.m_Father.m_PathID, state, out fatherId);
        }

        sw.Write("  m_Father: {fileID: ");
        WriteInvariant(sw, fatherId);
        sw.WriteLine("}");
        sw.Write("  m_RootOrder: ");
        WriteInvariant(sw, isPrefabRoot ? 0 : node.RootOrder);
        sw.WriteLine();

        if (tr is RectTransform rt)
        {
            if (!float.IsFinite(rt.m_AnchorMin.X) || !float.IsFinite(rt.m_AnchorMin.Y)
                || !float.IsFinite(rt.m_AnchorMax.X) || !float.IsFinite(rt.m_AnchorMax.Y)
                || !float.IsFinite(rt.m_AnchoredPosition.X) || !float.IsFinite(rt.m_AnchoredPosition.Y)
                || !float.IsFinite(rt.m_SizeDelta.X) || !float.IsFinite(rt.m_SizeDelta.Y)
                || !float.IsFinite(rt.m_Pivot.X) || !float.IsFinite(rt.m_Pivot.Y))
            {
                state.RecordAssetPartial(
                    "RectTransform",
                    string.IsNullOrWhiteSpace(node.GameObject.m_Name) ? $"RectTransform_{rt.m_PathID}" : node.GameObject.m_Name,
                    rt.assetsFile?.fileName,
                    rt.m_PathID,
                    "RectTransformNonFiniteField",
                    "RectTransform",
                    "RectTransform contained non-finite (NaN/Infinity) layout values that were sanitized to 0 for valid Unity YAML.");
            }

            sw.Write("  m_AnchorMin: {x: ");
            WriteFloat(sw, rt.m_AnchorMin.X);
            sw.Write(", y: ");
            WriteFloat(sw, rt.m_AnchorMin.Y);
            sw.WriteLine("}");
            sw.Write("  m_AnchorMax: {x: ");
            WriteFloat(sw, rt.m_AnchorMax.X);
            sw.Write(", y: ");
            WriteFloat(sw, rt.m_AnchorMax.Y);
            sw.WriteLine("}");
            sw.Write("  m_AnchoredPosition: {x: ");
            WriteFloat(sw, rt.m_AnchoredPosition.X);
            sw.Write(", y: ");
            WriteFloat(sw, rt.m_AnchoredPosition.Y);
            sw.WriteLine("}");
            sw.Write("  m_SizeDelta: {x: ");
            WriteFloat(sw, rt.m_SizeDelta.X);
            sw.Write(", y: ");
            WriteFloat(sw, rt.m_SizeDelta.Y);
            sw.WriteLine("}");
            sw.Write("  m_Pivot: {x: ");
            WriteFloat(sw, rt.m_Pivot.X);
            sw.Write(", y: ");
            WriteFloat(sw, rt.m_Pivot.Y);
            sw.WriteLine("}");
        }
    }

    private static void WriteMeshFilterYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        sw.Write("--- !u!33 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("MeshFilter:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Mesh: ");
        if (comp.ResolvedMesh != null && comp.ResolvedMesh.Exported)
        {
            sw.Write("{fileID: 4300000, guid: ");
            sw.Write(comp.ResolvedMesh.Guid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
    }

    private static void WriteMeshRendererYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        var mr = (MeshRenderer)comp.SourceObject!;
        sw.Write("--- !u!23 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("MeshRenderer:");
        WriteCommonRendererProperties(sw, comp, mr, comp.ResolvedMaterials);
    }

    private static void WriteSkinnedMeshRendererYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var smr = (SkinnedMeshRenderer)comp.SourceObject!;
        sw.Write("--- !u!137 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("SkinnedMeshRenderer:");
        WriteCommonRendererProperties(sw, comp, smr, comp.ResolvedMaterials);

        sw.Write("  m_Mesh: ");
        if (comp.ResolvedMesh != null && comp.ResolvedMesh.Exported)
        {
            sw.Write("{fileID: 4300000, guid: ");
            sw.Write(comp.ResolvedMesh.Guid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }

        if (smr.m_Bones == null || smr.m_Bones.Length == 0)
        {
            sw.WriteLine("  m_Bones: []");
        }
        else
        {
            // Align m_Bones 1:1 with FbxSharpieExporter's active skin clusters (omitting zero-weight bones
            // that FBXImporter strips from Mesh.bindposes) so SkinnedMeshRenderer binds cleanly in Unity.
            // Prefer the mask cached while the mesh was processed in ExportMeshes so Mesh.ReleaseProcessedData()
            // never loses active-bone alignment.
            bool[]? activeMask = null;
            if (comp.ResolvedMesh != null && comp.ResolvedMesh.RequiresSkinning)
            {
                activeMask = comp.ResolvedMesh.CachedActiveSkinBoneMask
                    ?? FbxSharpieExporter.ComputeActiveSkinBoneMask(comp.ResolvedMesh.Mesh, smr.m_Bones.Length);
            }

            bool useActiveMask = false;
            if (activeMask != null)
            {
                int checkLen = Math.Min(activeMask.Length, smr.m_Bones.Length);
                for (int i = 0; i < checkLen; i++)
                {
                    if (activeMask[i])
                    {
                        useActiveMask = true;
                        break;
                    }
                }
            }

            var emittedBones = state.ScratchFileIds;
            emittedBones.Clear();
            for (int i = 0; i < smr.m_Bones.Length; i++)
            {
                if (useActiveMask && (i >= activeMask!.Length || !activeMask[i]))
                {
                    continue;
                }

                var bonePtr = smr.m_Bones[i];
                long boneId = 0;
                if (bonePtr != null && !bonePtr.IsNull)
                {
                    TryLookupLocalFileId(smr.assetsFile, bonePtr.m_FileID, bonePtr.m_PathID, state, out boneId);
                }
                emittedBones.Add(boneId);
            }

            if (emittedBones.Count == 0)
            {
                sw.WriteLine("  m_Bones: []");
            }
            else
            {
                sw.WriteLine("  m_Bones:");
                for (int i = 0; i < emittedBones.Count; i++)
                {
                    sw.Write("  - {fileID: ");
                    WriteInvariant(sw, emittedBones[i]);
                    sw.WriteLine("}");
                }
            }
        }

        long rootBoneId = 0;
        if (smr.m_RootBone != null && !smr.m_RootBone.IsNull)
        {
            TryLookupLocalFileId(smr.assetsFile, smr.m_RootBone.m_FileID, smr.m_RootBone.m_PathID, state, out rootBoneId);
        }
        sw.Write("  m_RootBone: {fileID: ");
        WriteInvariant(sw, rootBoneId);
        sw.WriteLine("}");
    }

    private static void WriteCommonRendererProperties(
        StreamWriter sw,
        ExportedComponentRecord comp,
        Renderer renderer,
        List<ExportedMaterialAsset?>? materials)
    {
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(renderer.m_Enabled ? "1" : "0");
        sw.Write("  m_CastShadows: ");
        WriteInvariant(sw, renderer.m_CastShadows);
        sw.WriteLine();
        sw.Write("  m_ReceiveShadows: ");
        WriteInvariant(sw, renderer.m_ReceiveShadows);
        sw.WriteLine();
        sw.WriteLine("  m_DynamicOccludee: 1");
        sw.WriteLine("  m_MotionVectors: 1");
        sw.WriteLine("  m_LightProbeUsage: 1");
        sw.WriteLine("  m_ReflectionProbeUsage: 1");
        sw.Write("  m_RenderingLayerMask: ");
        WriteInvariant(sw, renderer.m_RenderingLayerMask == 0 ? 1u : renderer.m_RenderingLayerMask);
        sw.WriteLine();
        sw.Write("  m_RendererPriority: ");
        WriteInvariant(sw, renderer.m_RendererPriority);
        sw.WriteLine();

        if (materials == null || materials.Count == 0)
        {
            sw.WriteLine("  m_Materials: []");
        }
        else
        {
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

        sw.WriteLine("  m_SortingLayerID: 0");
        sw.Write("  m_SortingLayer: ");
        WriteInvariant(sw, renderer.m_SortingLayer);
        sw.WriteLine();
        sw.Write("  m_SortingOrder: ");
        WriteInvariant(sw, renderer.m_SortingOrder);
        sw.WriteLine();
    }

    private static void WriteTerrainMeshFilterYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        var terrainAsset = comp.ResolvedTerrain!;
        var size = terrainAsset.TerrainData.m_Heightmap.TerrainSize;

        sw.Write("--- !u!33 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("MeshFilter:");
        sw.Write("  # OriginalComponent: Terrain (TerrainData: ");
        WriteSanitizedYamlComment(sw, terrainAsset.TerrainData.m_Name ?? terrainAsset.SafeName);
        sw.Write(", resolution: ");
        WriteInvariant(sw, terrainAsset.TerrainData.m_Heightmap.EffectiveWidth);
        sw.Write('x');
        WriteInvariant(sw, terrainAsset.TerrainData.m_Heightmap.EffectiveHeight);
        sw.Write(", size: ");
        WriteFloat(sw, size.X);
        sw.Write('x');
        WriteFloat(sw, size.Y);
        sw.Write('x');
        WriteFloat(sw, size.Z);
        sw.WriteLine(")");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Mesh: ");
        if (terrainAsset.HasExportedMesh)
        {
            sw.Write("{fileID: 4300000, guid: ");
            sw.Write(terrainAsset.MeshGuid);
            sw.WriteLine(", type: 3}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
    }

    private static void WriteTerrainMeshRendererYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        var terrainAsset = comp.ResolvedTerrain!;
        var terrain = terrainAsset.Terrain;
        sw.Write("--- !u!23 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("MeshRenderer:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(terrain.Enabled && terrain.m_DrawHeightmap ? "1" : "0");
        sw.Write("  m_CastShadows: ");
        WriteInvariant(sw, Math.Clamp(terrain.m_ShadowCastingMode, 0, 3));
        sw.WriteLine();
        sw.WriteLine("  m_ReceiveShadows: 1");
        sw.WriteLine("  m_Materials:");
        sw.Write("  - {fileID: 2100000, guid: ");
        sw.Write(terrainAsset.MaterialGuid);
        sw.WriteLine(", type: 2}");
    }

    private static void WriteCameraYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        var cam = (Camera)comp.SourceObject!;
        sw.Write("--- !u!20 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Camera:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(cam.Enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 2");
        sw.Write("  m_ClearFlags: ");
        WriteInvariant(sw, cam.m_ClearFlags);
        sw.WriteLine();
        sw.Write("  m_BackGroundColor: {r: ");
        WriteFloat(sw, cam.m_BackGroundColor.R);
        sw.Write(", g: ");
        WriteFloat(sw, cam.m_BackGroundColor.G);
        sw.Write(", b: ");
        WriteFloat(sw, cam.m_BackGroundColor.B);
        sw.Write(", a: ");
        WriteFloat(sw, cam.m_BackGroundColor.A);
        sw.WriteLine("}");
        sw.Write("  m_projectionMatrixMode: ");
        WriteInvariant(sw, cam.m_ProjectionMatrixMode);
        sw.WriteLine();
        sw.Write("  m_GateFitMode: ");
        WriteInvariant(sw, cam.m_GateFitMode);
        sw.WriteLine();
        sw.Write("  m_SensorSize: {x: ");
        WriteFloat(sw, cam.m_SensorSize.X, 36f);
        sw.Write(", y: ");
        WriteFloat(sw, cam.m_SensorSize.Y, 24f);
        sw.WriteLine("}");
        sw.Write("  m_LensShift: {x: ");
        WriteFloat(sw, cam.m_LensShift.X);
        sw.Write(", y: ");
        WriteFloat(sw, cam.m_LensShift.Y);
        sw.WriteLine("}");
        sw.Write("  m_FocalLength: ");
        WriteFloat(sw, cam.m_FocalLength, 50f);
        sw.WriteLine();
        sw.WriteLine("  m_NormalizedViewPortRect:");
        sw.WriteLine("    serializedVersion: 2");
        sw.Write("    x: ");
        WriteFloat(sw, cam.m_NormalizedViewPortRect.X);
        sw.WriteLine();
        sw.Write("    y: ");
        WriteFloat(sw, cam.m_NormalizedViewPortRect.Y);
        sw.WriteLine();
        sw.Write("    width: ");
        WriteFloat(sw, cam.m_NormalizedViewPortRect.Z, 1f);
        sw.WriteLine();
        sw.Write("    height: ");
        WriteFloat(sw, cam.m_NormalizedViewPortRect.W, 1f);
        sw.WriteLine();
        sw.Write("  near clip plane: ");
        WriteFloat(sw, cam.m_NearClipPlane, 0.3f);
        sw.WriteLine();
        sw.Write("  far clip plane: ");
        WriteFloat(sw, cam.m_FarClipPlane, 1000f);
        sw.WriteLine();
        sw.Write("  field of view: ");
        WriteFloat(sw, cam.m_FieldOfView, 60f);
        sw.WriteLine();
        sw.Write("  orthographic: ");
        sw.WriteLine(cam.m_Orthographic ? "1" : "0");
        sw.Write("  orthographic size: ");
        WriteFloat(sw, cam.m_OrthographicSize, 5f);
        sw.WriteLine();
        sw.Write("  m_Depth: ");
        WriteFloat(sw, cam.m_Depth);
        sw.WriteLine();
        sw.WriteLine("  m_CullingMask:");
        sw.WriteLine("    serializedVersion: 2");
        sw.Write("    m_Bits: ");
        WriteInvariant(sw, cam.m_CullingMask);
        sw.WriteLine();
        sw.Write("  m_RenderingPath: ");
        WriteInvariant(sw, cam.m_RenderingPath);
        sw.WriteLine();
    }

    private static void WriteLightYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        var light = (Light)comp.SourceObject!;
        var shadows = light.m_Shadows ?? DefaultShadowSettings;

        sw.Write("--- !u!108 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Light:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(light.Enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 10");
        sw.Write("  m_Type: ");
        WriteInvariant(sw, (int)light.m_Type);
        sw.WriteLine();
        sw.Write("  m_Shape: ");
        WriteInvariant(sw, light.m_Shape);
        sw.WriteLine();
        sw.Write("  m_Color: {r: ");
        WriteFloat(sw, light.m_Color.R, 1f);
        sw.Write(", g: ");
        WriteFloat(sw, light.m_Color.G, 1f);
        sw.Write(", b: ");
        WriteFloat(sw, light.m_Color.B, 1f);
        sw.Write(", a: ");
        WriteFloat(sw, light.m_Color.A, 1f);
        sw.WriteLine("}");
        sw.Write("  m_Intensity: ");
        WriteFloat(sw, light.m_Intensity, 1f);
        sw.WriteLine();
        sw.Write("  m_Range: ");
        WriteFloat(sw, light.m_Range, 10f);
        sw.WriteLine();
        sw.Write("  m_SpotAngle: ");
        WriteFloat(sw, light.m_SpotAngle, 30f);
        sw.WriteLine();
        sw.Write("  m_InnerSpotAngle: ");
        WriteFloat(sw, light.m_InnerSpotAngle);
        sw.WriteLine();
        sw.Write("  m_CookieSize: ");
        WriteFloat(sw, light.m_CookieSize, 10f);
        sw.WriteLine();
        sw.WriteLine("  m_Shadows:");
        sw.Write("    m_Type: ");
        WriteInvariant(sw, shadows.m_Type);
        sw.WriteLine();
        sw.Write("    m_Resolution: ");
        WriteInvariant(sw, shadows.m_Resolution);
        sw.WriteLine();
        sw.Write("    m_CustomResolution: ");
        WriteInvariant(sw, shadows.m_CustomResolution);
        sw.WriteLine();
        sw.Write("    m_Strength: ");
        WriteFloat(sw, shadows.m_Strength, 1f);
        sw.WriteLine();
        sw.Write("    m_Bias: ");
        WriteFloat(sw, shadows.m_Bias, 0.05f);
        sw.WriteLine();
        sw.Write("    m_NormalBias: ");
        WriteFloat(sw, shadows.m_NormalBias, 0.4f);
        sw.WriteLine();
        sw.Write("    m_NearPlane: ");
        WriteFloat(sw, shadows.m_NearPlane, 0.2f);
        sw.WriteLine();
    }

    private static void WriteLodGroupYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var lodGroup = (LODGroup)comp.SourceObject!;
        sw.Write("--- !u!205 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("LODGroup:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_LocalReferencePoint: {x: ");
        WriteFloat(sw, lodGroup.m_LocalReferencePoint.X);
        sw.Write(", y: ");
        WriteFloat(sw, lodGroup.m_LocalReferencePoint.Y);
        sw.Write(", z: ");
        WriteFloat(sw, lodGroup.m_LocalReferencePoint.Z);
        sw.WriteLine("}");
        sw.Write("  m_Size: ");
        WriteFloat(sw, lodGroup.m_Size, 1f);
        sw.WriteLine();
        sw.Write("  m_FadeMode: ");
        WriteInvariant(sw, lodGroup.m_FadeMode);
        sw.WriteLine();
        sw.Write("  m_AnimateCrossFading: ");
        sw.WriteLine(lodGroup.m_AnimateCrossFading ? "1" : "0");
        sw.Write("  m_LastLODIsBillboard: ");
        sw.WriteLine(lodGroup.m_LastLODIsBillboard ? "1" : "0");

        var lodLevels = ModelConverter.ExtractLodLevels(lodGroup);
        if (lodLevels.Count == 0)
        {
            sw.WriteLine("  m_LODs: []");
        }
        else
        {
            sw.WriteLine("  m_LODs:");
            var rendIds = state.ScratchFileIds;
            for (int l = 0; l < lodLevels.Count; l++)
            {
                var lod = lodLevels[l];
                if (lod == null)
                {
                    continue;
                }

                sw.Write("  - screenRelativeHeight: ");
                WriteFloat(sw, lod.screenRelativeHeight);
                sw.WriteLine();
                sw.Write("    fadeTransitionWidth: ");
                WriteFloat(sw, lod.fadeTransitionWidth);
                sw.WriteLine();

                rendIds.Clear();
                if (lod.renderers != null)
                {
                    for (int r = 0; r < lod.renderers.Length; r++)
                    {
                        var rPtr = lod.renderers[r];
                        if (rPtr != null && !rPtr.IsNull && TryLookupLocalFileId(lodGroup.assetsFile, rPtr.m_FileID, rPtr.m_PathID, state, out long rendId))
                        {
                            rendIds.Add(rendId);
                        }
                    }
                }

                if (rendIds.Count == 0)
                {
                    sw.WriteLine("    renderers: []");
                }
                else
                {
                    sw.WriteLine("    renderers:");
                    for (int r = 0; r < rendIds.Count; r++)
                    {
                        sw.Write("    - renderer: {fileID: ");
                        WriteInvariant(sw, rendIds[r]);
                        sw.WriteLine("}");
                    }
                }
            }
        }

        sw.Write("  m_Enabled: ");
        sw.WriteLine(lodGroup.m_Enabled ? "1" : "0");
    }

    private static void WriteColliderYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject!;
        var hasProps = ColliderMeshConverter.TryExtractColliderProperties(
            obj,
            o => ReadColliderFields(o, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName),
            out var props);

        if (!hasProps)
        {
            state.RecordAssetPartial(
                obj.type.ToString(),
                string.IsNullOrWhiteSpace(comp.OwnerGameObjectName) ? $"{obj.type}_{obj.m_PathID}" : comp.OwnerGameObjectName,
                obj.assetsFile?.fileName,
                obj.m_PathID,
                "ColliderFieldsUnavailableFallbackDefaults",
                "colliderProperties",
                $"{obj.type} properties could not be extracted (stripped TypeTree or unreadable payload); emitted Unity default collider values.");
        }

        bool enabled = !hasProps || props.Enabled;
        bool isTrigger = hasProps && props.IsTrigger;

        switch (comp.Kind)
        {
            case ExportedComponentKind.BoxCollider:
            {
                var size = hasProps ? props.Size : new Vector3(1f, 1f, 1f);
                var center = hasProps ? props.Center : Vector3.Zero;
                sw.Write("--- !u!65 &");
                WriteInvariant(sw, comp.FileId);
                sw.WriteLine();
                sw.WriteLine("BoxCollider:");
                WriteCommonColliderHeader(sw, comp.OwnerGameObjectFileId, enabled, isTrigger);
                sw.Write("  m_Size: {x: ");
                WriteFloat(sw, size.X, 1f);
                sw.Write(", y: ");
                WriteFloat(sw, size.Y, 1f);
                sw.Write(", z: ");
                WriteFloat(sw, size.Z, 1f);
                sw.WriteLine("}");
                sw.Write("  m_Center: {x: ");
                WriteFloat(sw, center.X);
                sw.Write(", y: ");
                WriteFloat(sw, center.Y);
                sw.Write(", z: ");
                WriteFloat(sw, center.Z);
                sw.WriteLine("}");
                break;
            }

            case ExportedComponentKind.SphereCollider:
            {
                float radius = hasProps ? props.Radius : 0.5f;
                var center = hasProps ? props.Center : Vector3.Zero;
                sw.Write("--- !u!135 &");
                WriteInvariant(sw, comp.FileId);
                sw.WriteLine();
                sw.WriteLine("SphereCollider:");
                WriteCommonColliderHeader(sw, comp.OwnerGameObjectFileId, enabled, isTrigger);
                sw.Write("  m_Radius: ");
                WriteFloat(sw, radius, 0.5f);
                sw.WriteLine();
                sw.Write("  m_Center: {x: ");
                WriteFloat(sw, center.X);
                sw.Write(", y: ");
                WriteFloat(sw, center.Y);
                sw.Write(", z: ");
                WriteFloat(sw, center.Z);
                sw.WriteLine("}");
                break;
            }

            case ExportedComponentKind.CapsuleCollider:
            {
                float radius = hasProps ? props.Radius : 0.5f;
                float height = hasProps ? props.Height : 2f;
                int direction = hasProps ? props.Direction : 1;
                var center = hasProps ? props.Center : Vector3.Zero;
                sw.Write("--- !u!136 &");
                WriteInvariant(sw, comp.FileId);
                sw.WriteLine();
                sw.WriteLine("CapsuleCollider:");
                WriteCommonColliderHeader(sw, comp.OwnerGameObjectFileId, enabled, isTrigger);
                sw.Write("  m_Radius: ");
                WriteFloat(sw, radius, 0.5f);
                sw.WriteLine();
                sw.Write("  m_Height: ");
                WriteFloat(sw, height, 2f);
                sw.WriteLine();
                sw.Write("  m_Direction: ");
                WriteInvariant(sw, direction);
                sw.WriteLine();
                sw.Write("  m_Center: {x: ");
                WriteFloat(sw, center.X);
                sw.Write(", y: ");
                WriteFloat(sw, center.Y);
                sw.Write(", z: ");
                WriteFloat(sw, center.Z);
                sw.WriteLine("}");
                break;
            }

            case ExportedComponentKind.MeshCollider:
            {
                bool convex = hasProps && props.Convex;
                int cookingOptions = hasProps ? props.CookingOptions : 30;
                sw.Write("--- !u!64 &");
                WriteInvariant(sw, comp.FileId);
                sw.WriteLine();
                sw.WriteLine("MeshCollider:");
                WriteCommonColliderHeader(sw, comp.OwnerGameObjectFileId, enabled, isTrigger);
                sw.Write("  m_Convex: ");
                sw.WriteLine(convex ? "1" : "0");
                sw.Write("  m_CookingOptions: ");
                WriteInvariant(sw, cookingOptions);
                sw.WriteLine();
                sw.Write("  m_Mesh: ");
                if (comp.ResolvedMesh != null && comp.ResolvedMesh.Exported)
                {
                    sw.Write("{fileID: 4300000, guid: ");
                    sw.Write(comp.ResolvedMesh.Guid);
                    sw.WriteLine(", type: 3}");
                }
                else
                {
                    sw.WriteLine("{fileID: 0}");
                }
                break;
            }
        }
    }

    private static void WriteCommonColliderHeader(StreamWriter sw, long ownerGoId, bool enabled, bool isTrigger)
    {
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, ownerGoId);
        sw.WriteLine("}");
        sw.WriteLine("  m_Material: {fileID: 0}");
        sw.Write("  m_IsTrigger: ");
        sw.WriteLine(isTrigger ? "1" : "0");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
    }

    private static void WriteMonoBehaviourYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state,
        OrderedDictionary? sourceFields = null, string? assetGuid = null)
    {
        var mb = (MonoBehaviour)comp.SourceObject!;
        sw.Write("--- !u!114 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(mb.m_Enabled != 0 ? "1" : "0");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: ");
        if (!string.IsNullOrEmpty(comp.MonoScriptGuid))
        {
            sw.Write("{fileID: 11500000, guid: ");
            sw.Write(comp.MonoScriptGuid);
            sw.WriteLine(", type: 3}");
        }
        else if (comp.IsBuiltInUiDocument)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, BuiltInUiDocumentScriptFileId);
            sw.WriteLine(", guid: 0000000000000000e000000000000000, type: 0}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, mb.m_Name ?? string.Empty);
        sw.WriteLine();
        sw.WriteLine("  m_EditorClassIdentifier: ");

        var fields = assetGuid != null ? sourceFields
            : state.UrpAssets != null ? state.UrpAssets.ReadComponentFields(comp, mb, report: true)
            : ReadMonoBehaviourFields(mb, state, recordDiagnostics: true, ownerGameObjectName: comp.OwnerGameObjectName);
        if (fields != null && fields.Count > 0)
        {
            var assetName = GetMonoBehaviourDiagnosticName(mb, comp.OwnerGameObjectName);
            state.YamlFieldPathScratch.Clear();
            var ctx = new YamlSerializationContext(
                assetName,
                "MonoBehaviour",
                mb.assetsFile?.fileName ?? string.Empty,
                mb.m_PathID,
                mb.assetsFile,
                state.Options.MaxYamlSerializationDepth > 0 ? state.Options.MaxYamlSerializationDepth : 64,
                Math.Max(0, state.Options.MaxYamlCollectionElements),
                Math.Max(0, state.Options.MaxYamlByteArrayLength),
                injectParticleStructVersions: false,
                state) { AssetGuid = assetGuid };

            int unnamedIndex = 0;
            foreach (DictionaryEntry entry in fields)
            {
                var rawKey = entry.Key?.ToString();
                if (!string.IsNullOrWhiteSpace(rawKey) && MonoBehaviourHeaderFields.Contains(rawKey))
                {
                    continue;
                }

                string key;
                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    key = $"unnamed_{unnamedIndex++}";
                    state.RecordAssetPartial(
                        "MonoBehaviour",
                        assetName,
                        mb.assetsFile?.fileName,
                        mb.m_PathID,
                        "UnnamedYamlField",
                        key,
                        $"MonoBehaviour '{assetName}' contained a serialized field with an empty key; emitted as '{key}'.");
                }
                else
                {
                    key = rawKey;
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
        else if (fields == null && HasUnparsedMonoBehaviourPayload(mb))
        {
            sw.WriteLine("  # [AssetStudio] Serialized fields unavailable (stripped TypeTree or field read error)");
        }
    }

    // Incremental Unity YAML Serializer for MonoBehaviour & Native TypeTree Fields

    private readonly struct YamlSerializationContext
    {
        public string AssetName { get; }
        public string AssetType { get; }
        public string SourceFile { get; }
        public long PathId { get; }
        public SerializedFile? OwnerFile { get; }
        public int MaxDepth { get; }
        public int MaxCollectionElements { get; }
        public int MaxByteArrayLength { get; }
        public bool InjectParticleStructVersions { get; }
        public ExportState State { get; }
        public string? AssetGuid { get; init; }

        public YamlSerializationContext(
            string assetName,
            string assetType,
            string sourceFile,
            long pathId,
            SerializedFile? ownerFile,
            int maxDepth,
            int maxCollectionElements,
            int maxByteArrayLength,
            bool injectParticleStructVersions,
            ExportState state)
        {
            AssetName = assetName;
            AssetType = string.IsNullOrWhiteSpace(assetType) ? "MonoBehaviour" : assetType;
            SourceFile = sourceFile;
            PathId = pathId;
            OwnerFile = ownerFile;
            MaxDepth = maxDepth;
            MaxCollectionElements = maxCollectionElements;
            MaxByteArrayLength = maxByteArrayLength;
            InjectParticleStructVersions = injectParticleStructVersions;
            State = state;
        }

        public int PushRootSegment(string key)
        {
            var sb = State.YamlFieldPathScratch;
            int prev = sb.Length;
            sb.Append(key);
            return prev;
        }

        public int PushChildSegment(string key)
        {
            var sb = State.YamlFieldPathScratch;
            int prev = sb.Length;
            sb.Append('.');
            sb.Append(key);
            return prev;
        }

        public int PushIndexSegment(int index)
        {
            var sb = State.YamlFieldPathScratch;
            int prev = sb.Length;
            sb.Append('[');
            sb.Append(index);
            sb.Append(']');
            return prev;
        }

        public void PopSegment(int savedLength)
        {
            State.YamlFieldPathScratch.Length = savedLength;
        }

        public string BuildCurrentFieldPath() => State.YamlFieldPathScratch.ToString();

        public string RecordTruncation(string limitKind, int limitValue, int totalCount, int omittedCount)
        {
            var fieldPath = BuildCurrentFieldPath();
            State.TruncationDiagnostics.Add(new UnityProjectTruncationDiagnostic
            {
                AssetName = AssetName,
                AssetType = AssetType,
                SourceFile = SourceFile,
                PathId = PathId,
                FieldPath = fieldPath,
                LimitKind = limitKind,
                LimitValue = limitValue,
                TotalCount = totalCount,
                OmittedCount = omittedCount
            });
            return fieldPath;
        }

        public void RecordUnresolvedPPtr(int fileId, long targetPathId, string targetFileName, string? resolvedTypeName)
        {
            var fieldPath = BuildCurrentFieldPath();
            if (string.IsNullOrWhiteSpace(fieldPath))
            {
                fieldPath = "PPtr";
            }

            var typeInfo = !string.IsNullOrWhiteSpace(resolvedTypeName)
                ? $" ({resolvedTypeName})"
                : string.Empty;
            var fileInfo = !string.IsNullOrWhiteSpace(targetFileName)
                ? $" in '{targetFileName}'"
                : string.Empty;

            State.RecordAssetPartial(
                AssetType,
                AssetName,
                SourceFile,
                PathId,
                "UnresolvedPPtrReference",
                fieldPath,
                $"Field '{fieldPath}' references non-exported or unresolved object{typeInfo} (fileID={fileId}, pathID={targetPathId}{fileInfo}); emitted {{fileID: 0}}.");
        }
    }

    private static void WriteYamlByteArrayHex(StreamWriter sw, byte[] bytes, in YamlSerializationContext ctx)
    {
        if (bytes.Length == 0)
        {
            sw.WriteLine(" []");
            return;
        }

        int count = ctx.MaxByteArrayLength > 0 && bytes.Length > ctx.MaxByteArrayLength
            ? ctx.MaxByteArrayLength
            : bytes.Length;

        sw.Write(' ');
        Span<char> hexBuf = stackalloc char[YamlHexChunkBytes * 2];
        var hexDigits = LowerHexDigits;
        for (int offset = 0; offset < count; offset += YamlHexChunkBytes)
        {
            int chunk = Math.Min(YamlHexChunkBytes, count - offset);
            int dst = 0;
            for (int j = 0; j < chunk; j++)
            {
                byte b = bytes[offset + j];
                hexBuf[dst++] = hexDigits[b >> 4];
                hexBuf[dst++] = hexDigits[b & 0xF];
            }
            sw.Write(hexBuf[..dst]);
        }

        if (count < bytes.Length)
        {
            int omitted = bytes.Length - count;
            ctx.RecordTruncation("MaxByteArrayLength", ctx.MaxByteArrayLength, bytes.Length, omitted);
            sw.Write(" # [AssetStudio] Truncated byte[] (");
            WriteInvariant(sw, omitted);
            sw.Write(" of ");
            WriteInvariant(sw, bytes.Length);
            sw.WriteLine(" bytes omitted)");
        }
        else
        {
            sw.WriteLine();
        }
    }

    private static void WriteYamlProperty(
        StreamWriter sw,
        string key,
        object? value,
        int indentSpaces,
        int depth,
        in YamlSerializationContext ctx)
    {
        if (depth > ctx.MaxDepth)
        {
            var fieldPath = ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: 1, omittedCount: 1);
            WriteIndent(sw, indentSpaces);
            sw.Write("# [AssetStudio] Truncated field '");
            sw.Write(fieldPath);
            sw.Write("' at MaxDepth=");
            WriteInvariant(sw, ctx.MaxDepth);
            sw.WriteLine();
            return;
        }

        WriteIndent(sw, indentSpaces);
        WriteYamlKey(sw, key);
        sw.Write(':');

        if (value == null)
        {
            sw.WriteLine(" ");
            return;
        }

        if (TryWriteInlineScalarOrStruct(sw, " ", value, ctx))
        {
            return;
        }

        if (value is byte[] bytes)
        {
            WriteYamlByteArrayHex(sw, bytes, ctx);
            return;
        }

        if (value is IDictionary dict)
        {
            if (dict.Count == 0)
            {
                sw.WriteLine(" {}");
                return;
            }

            if (depth + 1 > ctx.MaxDepth)
            {
                ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: dict.Count, omittedCount: dict.Count);
                sw.Write(" {} # [AssetStudio] Truncated dictionary at MaxDepth=");
                WriteInvariant(sw, ctx.MaxDepth);
                sw.WriteLine();
                return;
            }

            sw.WriteLine();
            if (ctx.InjectParticleStructVersions && !dict.Contains("serializedVersion"))
            {
                int? forcedVersion = GetUnityParticleStructSerializedVersion(key, dict);
                if (forcedVersion.HasValue)
                {
                    WriteIndent(sw, indentSpaces + 2);
                    sw.Write("serializedVersion: ");
                    WriteInvariant(sw, forcedVersion.Value);
                    sw.WriteLine();
                }
            }

            int written = 0;
            int totalNonEmpty = 0;
            int unnamedIdx = 0;
            foreach (DictionaryEntry child in dict)
            {
                var rawChildKey = child.Key?.ToString();
                string childKey;
                if (string.IsNullOrWhiteSpace(rawChildKey))
                {
                    childKey = $"unnamed_{unnamedIdx++}";
                    var parentPath = ctx.BuildCurrentFieldPath();
                    ctx.State.RecordAssetPartial(
                        ctx.AssetType,
                        ctx.AssetName,
                        ctx.SourceFile,
                        ctx.PathId,
                        "UnnamedYamlField",
                        string.IsNullOrEmpty(parentPath) ? childKey : $"{parentPath}.{childKey}",
                        $"Dictionary '{parentPath}' contained an entry with an empty key; emitted as '{childKey}'.");
                }
                else
                {
                    childKey = rawChildKey;
                }

                totalNonEmpty++;
                if (ctx.MaxCollectionElements > 0 && written >= ctx.MaxCollectionElements)
                {
                    continue;
                }

                int savedLen = ctx.PushChildSegment(childKey);
                try
                {
                    WriteYamlProperty(sw, childKey, child.Value, indentSpaces + 2, depth + 1, ctx);
                }
                finally
                {
                    ctx.PopSegment(savedLen);
                }
                written++;
            }

            if (totalNonEmpty > written)
            {
                int omitted = totalNonEmpty - written;
                var fieldPath = ctx.RecordTruncation("MaxCollectionElements", ctx.MaxCollectionElements, totalNonEmpty, omitted);
                WriteIndent(sw, indentSpaces + 2);
                sw.Write("# [AssetStudio] Truncated dictionary '");
                sw.Write(fieldPath);
                sw.Write("' (");
                WriteInvariant(sw, omitted);
                sw.Write(" of ");
                WriteInvariant(sw, totalNonEmpty);
                sw.WriteLine(" entries omitted)");
            }
            return;
        }

        if (value is IEnumerable enumerable && value is not string)
        {
            var enumerator = enumerable.GetEnumerator();
            try
            {
                if (!enumerator.MoveNext())
                {
                    sw.WriteLine(" []");
                    return;
                }

                if (depth + 1 > ctx.MaxDepth)
                {
                    int total = 1;
                    while (enumerator.MoveNext()) total++;
                    ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: total, omittedCount: total);
                    sw.Write(" [] # [AssetStudio] Truncated collection at MaxDepth=");
                    WriteInvariant(sw, ctx.MaxDepth);
                    sw.WriteLine();
                    return;
                }

                sw.WriteLine();
                int written = 0;
                int totalCount = 0;
                do
                {
                    totalCount++;
                    if (ctx.MaxCollectionElements > 0 && written >= ctx.MaxCollectionElements)
                    {
                        continue;
                    }

                    int savedLen = ctx.PushIndexSegment(written);
                    try
                    {
                        WriteYamlListItem(sw, enumerator.Current, indentSpaces, depth + 1, ctx);
                    }
                    finally
                    {
                        ctx.PopSegment(savedLen);
                    }
                    written++;
                }
                while (enumerator.MoveNext());

                if (totalCount > written)
                {
                    int omitted = totalCount - written;
                    var fieldPath = ctx.RecordTruncation("MaxCollectionElements", ctx.MaxCollectionElements, totalCount, omitted);
                    WriteIndent(sw, indentSpaces);
                    sw.Write("# [AssetStudio] Truncated collection '");
                    sw.Write(fieldPath);
                    sw.Write("' (");
                    WriteInvariant(sw, omitted);
                    sw.Write(" of ");
                    WriteInvariant(sw, totalCount);
                    sw.WriteLine(" elements omitted)");
                }
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
            return;
        }

        sw.Write(' ');
        WriteYamlScalarString(sw, value.ToString() ?? string.Empty);
        sw.WriteLine();
    }

    private static void WriteYamlListItem(
        StreamWriter sw,
        object? item,
        int indentSpaces,
        int depth,
        in YamlSerializationContext ctx)
    {
        if (depth > ctx.MaxDepth)
        {
            ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: 1, omittedCount: 1);
            WriteIndent(sw, indentSpaces);
            sw.Write("- {} # [AssetStudio] Truncated list item at MaxDepth=");
            WriteInvariant(sw, ctx.MaxDepth);
            sw.WriteLine();
            return;
        }

        WriteIndent(sw, indentSpaces);
        if (item == null)
        {
            sw.WriteLine("- ");
            return;
        }

        if (TryWriteInlineScalarOrStruct(sw, "- ", item, ctx))
        {
            return;
        }

        if (item is byte[] itemBytes)
        {
            sw.Write('-');
            WriteYamlByteArrayHex(sw, itemBytes, ctx);
            return;
        }

        if (item is IDictionary dict)
        {
            if (dict.Count == 0)
            {
                sw.WriteLine("- {}");
                return;
            }

            bool first = true;
            int written = 0;
            int totalNonEmpty = 0;
            int unnamedIdx = 0;
            foreach (DictionaryEntry child in dict)
            {
                var rawChildKey = child.Key?.ToString();
                string childKey;
                if (string.IsNullOrWhiteSpace(rawChildKey))
                {
                    childKey = $"unnamed_{unnamedIdx++}";
                    var parentPath = ctx.BuildCurrentFieldPath();
                    ctx.State.RecordAssetPartial(
                        ctx.AssetType,
                        ctx.AssetName,
                        ctx.SourceFile,
                        ctx.PathId,
                        "UnnamedYamlField",
                        string.IsNullOrEmpty(parentPath) ? childKey : $"{parentPath}.{childKey}",
                        $"List dictionary '{parentPath}' contained an entry with an empty key; emitted as '{childKey}'.");
                }
                else
                {
                    childKey = rawChildKey;
                }

                totalNonEmpty++;
                if (ctx.MaxCollectionElements > 0 && written >= ctx.MaxCollectionElements)
                {
                    continue;
                }

                int savedLen = ctx.PushChildSegment(childKey);
                try
                {
                    if (first)
                    {
                        sw.Write("- ");
                        WriteYamlKey(sw, childKey);
                        sw.Write(':');
                        if (child.Value == null)
                        {
                            sw.WriteLine(" ");
                        }
                        else if (TryWriteInlineScalarOrStruct(sw, " ", child.Value, ctx))
                        {
                        }
                        else if (child.Value is byte[] nestedBytes)
                        {
                            WriteYamlByteArrayHex(sw, nestedBytes, ctx);
                        }
                        else if (child.Value is IDictionary emptyNestedDict && emptyNestedDict.Count == 0)
                        {
                            sw.WriteLine(" {}");
                        }
                        else if (child.Value is IEnumerable nestedChildEnum && child.Value is not string && child.Value is not IDictionary && IsEmptyEnumerable(nestedChildEnum))
                        {
                            sw.WriteLine(" []");
                        }
                        else if (child.Value is IDictionary or IEnumerable)
                        {
                            if (depth + 1 > ctx.MaxDepth)
                            {
                                int omittedCount = CountNestedElements(child.Value);
                                ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: omittedCount, omittedCount: omittedCount);
                                sw.Write(child.Value is IDictionary ? " {} " : " [] ");
                                sw.Write("# [AssetStudio] Truncated nested field at MaxDepth=");
                                WriteInvariant(sw, ctx.MaxDepth);
                                sw.WriteLine();
                            }
                            else
                            {
                                sw.WriteLine();
                                if (ctx.InjectParticleStructVersions && child.Value is IDictionary nestedStructDict && !nestedStructDict.Contains("serializedVersion"))
                                {
                                    int? forcedVersion = GetUnityParticleStructSerializedVersion(childKey, nestedStructDict);
                                    if (forcedVersion.HasValue)
                                    {
                                        WriteIndent(sw, indentSpaces + 4);
                                        sw.Write("serializedVersion: ");
                                        WriteInvariant(sw, forcedVersion.Value);
                                        sw.WriteLine();
                                    }
                                }
                                WriteYamlNestedValue(sw, child.Value, indentSpaces + 4, depth + 1, ctx);
                            }
                        }
                        else
                        {
                            sw.Write(' ');
                            WriteYamlScalarString(sw, child.Value.ToString() ?? string.Empty);
                            sw.WriteLine();
                        }
                        first = false;
                    }
                    else
                    {
                        WriteYamlProperty(sw, childKey, child.Value, indentSpaces + 2, depth + 1, ctx);
                    }
                }
                finally
                {
                    ctx.PopSegment(savedLen);
                }

                written++;
            }

            if (first)
            {
                sw.WriteLine("- {}");
            }
            else if (totalNonEmpty > written)
            {
                int omitted = totalNonEmpty - written;
                var itemPath = ctx.RecordTruncation("MaxCollectionElements", ctx.MaxCollectionElements, totalNonEmpty, omitted);
                WriteIndent(sw, indentSpaces + 2);
                sw.Write("# [AssetStudio] Truncated dictionary '");
                sw.Write(itemPath);
                sw.Write("' (");
                WriteInvariant(sw, omitted);
                sw.Write(" of ");
                WriteInvariant(sw, totalNonEmpty);
                sw.WriteLine(" entries omitted)");
            }
            return;
        }

        if (item is IEnumerable nestedEnum && item is not string)
        {
            if (IsEmptyEnumerable(nestedEnum))
            {
                sw.WriteLine("- []");
                return;
            }

            if (depth + 1 > ctx.MaxDepth)
            {
                int omittedCount = CountNestedElements(nestedEnum);
                ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: omittedCount, omittedCount: omittedCount);
                sw.Write("- [] # [AssetStudio] Truncated nested collection at MaxDepth=");
                WriteInvariant(sw, ctx.MaxDepth);
                sw.WriteLine();
                return;
            }

            sw.WriteLine("-");
            WriteYamlNestedValue(sw, nestedEnum, indentSpaces + 2, depth + 1, ctx);
            return;
        }

        sw.Write("- ");
        WriteYamlScalarString(sw, item.ToString() ?? string.Empty);
        sw.WriteLine();
    }

    private static bool IsEmptyEnumerable(IEnumerable enumerable)
    {
        var enumerator = enumerable.GetEnumerator();
        try
        {
            return !enumerator.MoveNext();
        }
        finally
        {
            (enumerator as IDisposable)?.Dispose();
        }
    }

    private static int CountNestedElements(object value)
    {
        if (value is IDictionary d)
        {
            return Math.Max(1, d.Count);
        }

        if (value is IEnumerable e && value is not string)
        {
            int count = 0;
            var enumerator = e.GetEnumerator();
            try
            {
                while (enumerator.MoveNext()) count++;
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
            return Math.Max(1, count);
        }

        return 1;
    }

    private static void WriteYamlNestedValue(
        StreamWriter sw,
        object value,
        int indentSpaces,
        int depth,
        in YamlSerializationContext ctx)
    {
        if (depth > ctx.MaxDepth)
        {
            int omittedCount = CountNestedElements(value);
            var fieldPath = ctx.RecordTruncation("MaxDepth", ctx.MaxDepth, totalCount: omittedCount, omittedCount: omittedCount);
            WriteIndent(sw, indentSpaces);
            sw.Write("# [AssetStudio] Truncated nested value '");
            sw.Write(fieldPath);
            sw.Write("' at MaxDepth=");
            WriteInvariant(sw, ctx.MaxDepth);
            sw.WriteLine();
            return;
        }

        if (value is IDictionary dict)
        {
            int written = 0;
            int totalNonEmpty = 0;
            int unnamedIdx = 0;
            foreach (DictionaryEntry entry in dict)
            {
                var rawKey = entry.Key?.ToString();
                string k;
                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    k = $"unnamed_{unnamedIdx++}";
                    var parentPath = ctx.BuildCurrentFieldPath();
                    ctx.State.RecordAssetPartial(
                        ctx.AssetType,
                        ctx.AssetName,
                        ctx.SourceFile,
                        ctx.PathId,
                        "UnnamedYamlField",
                        string.IsNullOrEmpty(parentPath) ? k : $"{parentPath}.{k}",
                        $"Nested dictionary '{parentPath}' contained an entry with an empty key; emitted as '{k}'.");
                }
                else
                {
                    k = rawKey;
                }

                totalNonEmpty++;
                if (ctx.MaxCollectionElements > 0 && written >= ctx.MaxCollectionElements) continue;
                int savedLen = ctx.PushChildSegment(k);
                try
                {
                    WriteYamlProperty(sw, k, entry.Value, indentSpaces, depth + 1, ctx);
                }
                finally
                {
                    ctx.PopSegment(savedLen);
                }
                written++;
            }

            if (totalNonEmpty > written)
            {
                int omitted = totalNonEmpty - written;
                var fieldPath = ctx.RecordTruncation("MaxCollectionElements", ctx.MaxCollectionElements, totalNonEmpty, omitted);
                WriteIndent(sw, indentSpaces);
                sw.Write("# [AssetStudio] Truncated nested dictionary '");
                sw.Write(fieldPath);
                sw.Write("' (");
                WriteInvariant(sw, omitted);
                sw.Write(" of ");
                WriteInvariant(sw, totalNonEmpty);
                sw.WriteLine(" entries omitted)");
            }
        }
        else if (value is byte[] bytes)
        {
            WriteIndent(sw, indentSpaces);
            WriteYamlByteArrayHex(sw, bytes, ctx);
        }
        else if (value is IEnumerable enumerable && value is not string)
        {
            int written = 0;
            int totalCount = 0;
            foreach (var elem in enumerable)
            {
                totalCount++;
                if (ctx.MaxCollectionElements > 0 && written >= ctx.MaxCollectionElements) continue;
                int savedLen = ctx.PushIndexSegment(written);
                try
                {
                    WriteYamlListItem(sw, elem, indentSpaces, depth + 1, ctx);
                }
                finally
                {
                    ctx.PopSegment(savedLen);
                }
                written++;
            }

            if (totalCount > written)
            {
                int omitted = totalCount - written;
                var fieldPath = ctx.RecordTruncation("MaxCollectionElements", ctx.MaxCollectionElements, totalCount, omitted);
                WriteIndent(sw, indentSpaces);
                sw.Write("# [AssetStudio] Truncated nested collection '");
                sw.Write(fieldPath);
                sw.Write("' (");
                WriteInvariant(sw, omitted);
                sw.Write(" of ");
                WriteInvariant(sw, totalCount);
                sw.WriteLine(" elements omitted)");
            }
        }
        else
        {
            WriteIndent(sw, indentSpaces);
            if (!TryWriteInlineScalarOrStruct(sw, string.Empty, value, ctx))
            {
                WriteYamlScalarString(sw, value.ToString() ?? string.Empty);
                sw.WriteLine();
            }
        }
    }

    private static bool TryWriteInlineScalarOrStruct(
        StreamWriter sw,
        string prefix,
        object value,
        in YamlSerializationContext ctx)
    {
        switch (value)
        {
            case bool b:
                sw.Write(prefix);
                sw.WriteLine(b ? "1" : "0");
                return true;
            case byte u8:
                sw.Write(prefix);
                WriteInvariant(sw, u8);
                sw.WriteLine();
                return true;
            case sbyte i8:
                sw.Write(prefix);
                WriteInvariant(sw, i8);
                sw.WriteLine();
                return true;
            case short i16:
                sw.Write(prefix);
                WriteInvariant(sw, i16);
                sw.WriteLine();
                return true;
            case ushort u16:
                sw.Write(prefix);
                WriteInvariant(sw, u16);
                sw.WriteLine();
                return true;
            case int i32:
                sw.Write(prefix);
                WriteInvariant(sw, i32);
                sw.WriteLine();
                return true;
            case uint u32:
                sw.Write(prefix);
                WriteInvariant(sw, u32);
                sw.WriteLine();
                return true;
            case long i64:
                sw.Write(prefix);
                WriteInvariant(sw, i64);
                sw.WriteLine();
                return true;
            case ulong u64:
                sw.Write(prefix);
                WriteInvariant(sw, u64);
                sw.WriteLine();
                return true;
            case float f32:
                sw.Write(prefix);
                WriteFloat(sw, f32);
                sw.WriteLine();
                return true;
            case double f64:
                sw.Write(prefix);
                WriteDouble(sw, f64);
                sw.WriteLine();
                return true;
            case decimal dec:
                sw.Write(prefix);
                sw.WriteLine(dec.ToString(CultureInfo.InvariantCulture));
                return true;
            case Enum enumVal:
                sw.Write(prefix);
                WriteInvariant(sw, Convert.ToInt64(enumVal, CultureInfo.InvariantCulture));
                sw.WriteLine();
                return true;
            case Vector2 v2:
                sw.Write(prefix);
                sw.Write("{x: ");
                WriteFloat(sw, v2.X);
                sw.Write(", y: ");
                WriteFloat(sw, v2.Y);
                sw.WriteLine("}");
                return true;
            case Vector3 v3:
                sw.Write(prefix);
                sw.Write("{x: ");
                WriteFloat(sw, v3.X);
                sw.Write(", y: ");
                WriteFloat(sw, v3.Y);
                sw.Write(", z: ");
                WriteFloat(sw, v3.Z);
                sw.WriteLine("}");
                return true;
            case Vector4 v4:
                sw.Write(prefix);
                sw.Write("{x: ");
                WriteFloat(sw, v4.X);
                sw.Write(", y: ");
                WriteFloat(sw, v4.Y);
                sw.Write(", z: ");
                WriteFloat(sw, v4.Z);
                sw.Write(", w: ");
                WriteFloat(sw, v4.W);
                sw.WriteLine("}");
                return true;
            case Quaternion q:
                sw.Write(prefix);
                sw.Write("{x: ");
                WriteFloat(sw, q.X);
                sw.Write(", y: ");
                WriteFloat(sw, q.Y);
                sw.Write(", z: ");
                WriteFloat(sw, q.Z);
                sw.Write(", w: ");
                WriteFloat(sw, q.W, 1f);
                sw.WriteLine("}");
                return true;
            case Color col:
                sw.Write(prefix);
                sw.Write("{r: ");
                WriteFloat(sw, col.R);
                sw.Write(", g: ");
                WriteFloat(sw, col.G);
                sw.Write(", b: ");
                WriteFloat(sw, col.B);
                sw.Write(", a: ");
                WriteFloat(sw, col.A);
                sw.WriteLine("}");
                return true;
            case string str:
                sw.Write(prefix);
                WriteYamlScalarString(sw, str);
                sw.WriteLine();
                return true;
            case char ch:
                sw.Write(prefix);
                Span<char> charSpan = stackalloc char[1];
                charSpan[0] = ch;
                WriteYamlQuotedOrPlain(sw, charSpan);
                sw.WriteLine();
                return true;
            case IDictionary dict:
                // 1) PPtr rewriting ({m_FileID, m_PathID}) -> local {fileID} or external {fileID, guid, type}
                if (dict.Count == 2 && dict.Contains("m_FileID") && dict.Contains("m_PathID")
                    && TryConvertInt(dict["m_FileID"], out int fileId)
                    && TryConvertLong(dict["m_PathID"], out long pathId))
                {
                    sw.Write(prefix);
                    WriteRewrittenPPtr(sw, ctx.OwnerFile, fileId, pathId, ctx.State, ctx);
                    sw.WriteLine();
                    return true;
                }

                // 2) Compact Unity math structs ({x, y}, {x, y, z}, {x, y, z, w}, {r, g, b, a}, {x, y, width, height})
                if (dict.Count == 2 && dict.Contains("x") && dict.Contains("y")
                    && TryConvertFloat(dict["x"], out float vx2) && TryConvertFloat(dict["y"], out float vy2))
                {
                    sw.Write(prefix);
                    sw.Write("{x: ");
                    WriteFloat(sw, vx2);
                    sw.Write(", y: ");
                    WriteFloat(sw, vy2);
                    sw.WriteLine("}");
                    return true;
                }

                if (dict.Count == 3 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z")
                    && TryConvertFloat(dict["x"], out float vx3) && TryConvertFloat(dict["y"], out float vy3) && TryConvertFloat(dict["z"], out float vz3))
                {
                    sw.Write(prefix);
                    sw.Write("{x: ");
                    WriteFloat(sw, vx3);
                    sw.Write(", y: ");
                    WriteFloat(sw, vy3);
                    sw.Write(", z: ");
                    WriteFloat(sw, vz3);
                    sw.WriteLine("}");
                    return true;
                }

                if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("z") && dict.Contains("w")
                    && TryConvertFloat(dict["x"], out float vx4) && TryConvertFloat(dict["y"], out float vy4)
                    && TryConvertFloat(dict["z"], out float vz4) && TryConvertFloat(dict["w"], out float vw4))
                {
                    sw.Write(prefix);
                    sw.Write("{x: ");
                    WriteFloat(sw, vx4);
                    sw.Write(", y: ");
                    WriteFloat(sw, vy4);
                    sw.Write(", z: ");
                    WriteFloat(sw, vz4);
                    sw.Write(", w: ");
                    WriteFloat(sw, vw4);
                    sw.WriteLine("}");
                    return true;
                }

                if (dict.Count == 4 && dict.Contains("r") && dict.Contains("g") && dict.Contains("b") && dict.Contains("a")
                    && TryConvertFloat(dict["r"], out float cr) && TryConvertFloat(dict["g"], out float cg)
                    && TryConvertFloat(dict["b"], out float cb) && TryConvertFloat(dict["a"], out float ca))
                {
                    sw.Write(prefix);
                    sw.Write("{r: ");
                    WriteFloat(sw, cr);
                    sw.Write(", g: ");
                    WriteFloat(sw, cg);
                    sw.Write(", b: ");
                    WriteFloat(sw, cb);
                    sw.Write(", a: ");
                    WriteFloat(sw, ca);
                    sw.WriteLine("}");
                    return true;
                }

                if (dict.Count == 4 && dict.Contains("x") && dict.Contains("y") && dict.Contains("width") && dict.Contains("height")
                    && TryConvertFloat(dict["x"], out float rx) && TryConvertFloat(dict["y"], out float ry)
                    && TryConvertFloat(dict["width"], out float rw) && TryConvertFloat(dict["height"], out float rh))
                {
                    sw.Write(prefix);
                    sw.Write("{x: ");
                    WriteFloat(sw, rx);
                    sw.Write(", y: ");
                    WriteFloat(sw, ry);
                    sw.Write(", width: ");
                    WriteFloat(sw, rw);
                    sw.Write(", height: ");
                    WriteFloat(sw, rh);
                    sw.WriteLine("}");
                    return true;
                }

                break;
        }

        return false;
    }

    private static void WriteRewrittenPPtr(
        StreamWriter sw,
        SerializedFile? ownerFile,
        int fileId,
        long pathId,
        ExportState state,
        in YamlSerializationContext ctx)
    {
        if (pathId == 0 || fileId < 0)
        {
            sw.Write("{fileID: 0}");
            return;
        }

        if (state.UrpAssets != null && state.UrpAssets.TryWriteReference(sw, ownerFile, fileId, pathId, ctx))
            return;

        if (ctx.AssetGuid == null && TryLookupLocalFileId(ownerFile, fileId, pathId, state, out long localId))
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, localId);
            sw.Write('}');
            return;
        }

        var targetFileName = ResolvePPtrFileName(ownerFile, fileId);
        var key = (targetFileName, pathId);

        if (state.MeshesByKey.TryGetValue(key, out var meshAsset) && meshAsset.Exported)
        {
            sw.Write("{fileID: 4300000, guid: ");
            sw.Write(meshAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        if (state.MaterialsByKey.TryGetValue(key, out var matAsset) && matAsset.Exported)
        {
            sw.Write("{fileID: 2100000, guid: ");
            sw.Write(matAsset.Guid);
            sw.Write(", type: 2}");
            return;
        }

        if (state.TexturesByKey.TryGetValue(key, out var texAsset) && texAsset.Exported)
        {
            sw.Write("{fileID: 2800000, guid: ");
            sw.Write(texAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        if (state.SpritesByKey.TryGetValue(key, out var spriteAsset) && spriteAsset.Exported)
        {
            sw.Write("{fileID: 21300000, guid: ");
            sw.Write(spriteAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        if (state.FontsByKey.TryGetValue(key, out var fontAsset) && fontAsset.Exported)
        {
            sw.Write("{fileID: 12800000, guid: ");
            sw.Write(fontAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        if (state.NativeTerrainsByKey.TryGetValue(key, out var nativeTd) && nativeTd.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, TerrainDataMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(nativeTd.TerrainDataGuid);
            sw.Write(", type: 2}");
            return;
        }

        if (state.TerrainLayersByKey.TryGetValue(key, out var tlAsset) && tlAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, TerrainLayerMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(tlAsset.Guid);
            sw.Write(", type: 2}");
            return;
        }

        if (state.NavMeshDataByKey.TryGetValue(key, out var navDataAsset) && navDataAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, NavMeshDataMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(navDataAsset.Guid);
            sw.Write(", type: 2}");
            return;
        }

        if (state.VfxAssetsByKey.TryGetValue(key, out var vfxAsset) && vfxAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, VisualEffectAssetMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(vfxAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        if (state.UiToolkitAssetsByKey.TryGetValue(key, out var uiAsset) && uiAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, GetUiToolkitMainObjectFileId(uiAsset.Kind));
            sw.Write(", guid: ");
            sw.Write(uiAsset.Guid);
            sw.Write(uiAsset.Kind == UiToolkitAssetKind.PanelSettings ? ", type: 2}" : ", type: 3}");
            return;
        }

        if (state.ComputeShadersByKey.TryGetValue(key, out var computeAsset) && computeAsset.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, ComputeShaderMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(computeAsset.Guid);
            sw.Write(", type: 3}");
            return;
        }

        string? resolvedTypeName = null;
        if (ownerFile != null)
        {
            var resolved = ResolveExternalOrLocalObject(ownerFile, fileId, pathId, state);
            if (resolved != null)
            {
                resolvedTypeName = resolved.type.ToString();
                if (ctx.AssetGuid == null && state.LocalFileIdByObject.TryGetValue(resolved, out long resolvedLocalId))
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, resolvedLocalId);
                    sw.Write('}');
                    return;
                }
                if (resolved is Sprite sp && state.SpritesByRef.TryGetValue(sp, out var spByRef) && spByRef.Exported)
                {
                    sw.Write("{fileID: 21300000, guid: ");
                    sw.Write(spByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
                if (resolved is Texture2D t2d && state.TexturesByRef.TryGetValue(t2d, out var texByRef) && texByRef.Exported)
                {
                    sw.Write("{fileID: 2800000, guid: ");
                    sw.Write(texByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
                if (resolved is Font fnt && state.FontsByRef.TryGetValue(fnt, out var fntByRef) && fntByRef.Exported)
                {
                    sw.Write("{fileID: 12800000, guid: ");
                    sw.Write(fntByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
                if (resolved is Material m && state.MaterialsByRef.TryGetValue(m, out var matByRef) && matByRef.Exported)
                {
                    sw.Write("{fileID: 2100000, guid: ");
                    sw.Write(matByRef.Guid);
                    sw.Write(", type: 2}");
                    return;
                }
                if (resolved is Mesh msh && state.MeshesByRef.TryGetValue(msh, out var mshByRef) && mshByRef.Exported)
                {
                    sw.Write("{fileID: 4300000, guid: ");
                    sw.Write(mshByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
                if (state.NavMeshDataByRef.TryGetValue(resolved, out var navByRef) && navByRef.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, NavMeshDataMainObjectFileId);
                    sw.Write(", guid: ");
                    sw.Write(navByRef.Guid);
                    sw.Write(", type: 2}");
                    return;
                }
                if (state.VfxAssetsByRef.TryGetValue(resolved, out var vfxByRef) && vfxByRef.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, VisualEffectAssetMainObjectFileId);
                    sw.Write(", guid: ");
                    sw.Write(vfxByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
                if (state.UiToolkitAssetsByRef.TryGetValue(resolved, out var uiByRef) && uiByRef.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, GetUiToolkitMainObjectFileId(uiByRef.Kind));
                    sw.Write(", guid: ");
                    sw.Write(uiByRef.Guid);
                    sw.Write(uiByRef.Kind == UiToolkitAssetKind.PanelSettings ? ", type: 2}" : ", type: 3}");
                    return;
                }
                if (state.ComputeShadersByRef.TryGetValue(resolved, out var computeByRef) && computeByRef.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, ComputeShaderMainObjectFileId);
                    sw.Write(", guid: ");
                    sw.Write(computeByRef.Guid);
                    sw.Write(", type: 3}");
                    return;
                }
            }
        }

        ctx.RecordUnresolvedPPtr(fileId, pathId, targetFileName, resolvedTypeName);
        sw.Write("{fileID: 0}");
    }

    // Path Confinement & Zero-Allocation YAML Streaming Helpers

    private static string EnsureConfinedDirectory(string rootDirWithSep, string targetDir)
    {
        var confined = EnsureConfinedPath(rootDirWithSep, targetDir);
        Directory.CreateDirectory(confined);
        return confined;
    }

    private static string EnsureConfinedPath(string rootDirWithSep, string candidatePath)
    {
        var full = Path.GetFullPath(candidatePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootDirWithSep, comparison))
        {
            throw new InvalidOperationException($"Refusing to write outside Unity project root: '{candidatePath}'.");
        }
        return full;
    }

    private static void WriteYamlStringArray(StreamWriter sw, string prefixedKey, string[]? values)
    {
        if (values == null || values.Length == 0)
        {
            sw.Write(prefixedKey);
            sw.WriteLine(": []");
            return;
        }

        sw.Write(prefixedKey);
        sw.WriteLine(":");
        for (int i = 0; i < values.Length; i++)
        {
            sw.Write("  - ");
            WriteYamlScalarString(sw, values[i] ?? string.Empty);
            sw.WriteLine();
        }
    }

    private static void WriteIndent(StreamWriter sw, int spaces)
    {
        var chunkSource = IndentSpaces64;
        while (spaces > 0)
        {
            int chunk = Math.Min(spaces, chunkSource.Length);
            sw.Write(chunkSource[..chunk]);
            spaces -= chunk;
        }
    }

    private static void WriteInvariant<T>(StreamWriter sw, T value) where T : struct, ISpanFormattable
    {
        Span<char> buffer = stackalloc char[32];
        if (value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
        {
            sw.Write(buffer[..written]);
        }
        else
        {
            sw.Write(value.ToString(null, CultureInfo.InvariantCulture));
        }
    }

    private static void WriteFloat(StreamWriter sw, float value, float fallbackIfNonFinite = 0f)
    {
        float safe = float.IsFinite(value) ? value : fallbackIfNonFinite;
        if (safe == 0f)
        {
            sw.Write('0');
            return;
        }

        Span<char> buffer = stackalloc char[32];
        if (safe.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
        {
            sw.Write(buffer[..written]);
        }
        else
        {
            sw.Write(safe.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void WriteDouble(StreamWriter sw, double value)
    {
        double safe = double.IsFinite(value) ? value : 0.0;
        if (safe == 0.0)
        {
            sw.Write('0');
            return;
        }

        Span<char> buffer = stackalloc char[32];
        if (safe.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
        {
            sw.Write(buffer[..written]);
        }
        else
        {
            sw.Write(safe.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void WriteSanitizedYamlComment(StreamWriter sw, string text)
    {
        var span = text.AsSpan().Trim();
        int runStart = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '\r' || c == '\n')
            {
                if (i > runStart)
                {
                    sw.Write(span[runStart..i]);
                }
                sw.Write(' ');
                runStart = i + 1;
            }
        }

        if (runStart < span.Length)
        {
            sw.Write(span[runStart..]);
        }
    }

    private static void WriteYamlKey(StreamWriter sw, string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            sw.Write("unnamed");
            return;
        }

        WriteYamlQuotedOrPlain(sw, rawKey.AsSpan().Trim());
    }

    private static void WriteYamlScalarString(StreamWriter sw, string? rawValue)
    {
        if (string.IsNullOrEmpty(rawValue))
        {
            return;
        }

        WriteYamlQuotedOrPlain(sw, rawValue.AsSpan());
    }

    private static void WriteYamlQuotedOrPlain(StreamWriter sw, ReadOnlySpan<char> s)
    {
        if (!NeedsYamlQuoting(s))
        {
            sw.Write(s);
            return;
        }

        sw.Write('"');
        var hexDigits = LowerHexDigits;
        Span<char> unicodeEscape = stackalloc char[6];
        unicodeEscape[0] = '\\';
        unicodeEscape[1] = 'u';

        int runStart = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            string? escape = c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => null
            };

            if (escape != null)
            {
                if (i > runStart)
                {
                    sw.Write(s[runStart..i]);
                }
                sw.Write(escape);
                runStart = i + 1;
            }
            else if (c < 0x20)
            {
                if (i > runStart)
                {
                    sw.Write(s[runStart..i]);
                }
                int code = c;
                unicodeEscape[2] = hexDigits[(code >> 12) & 0xF];
                unicodeEscape[3] = hexDigits[(code >> 8) & 0xF];
                unicodeEscape[4] = hexDigits[(code >> 4) & 0xF];
                unicodeEscape[5] = hexDigits[code & 0xF];
                sw.Write(unicodeEscape);
                runStart = i + 1;
            }
        }

        if (runStart < s.Length)
        {
            sw.Write(s[runStart..]);
        }

        sw.Write('"');
    }

    private static bool NeedsYamlQuoting(ReadOnlySpan<char> s)
    {
        if (s.Length == 0)
        {
            return false;
        }

        if (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1]))
        {
            return true;
        }

        if (IsYamlSpecialKeyword(s))
        {
            return true;
        }

        char first = s[0];
        if (first is '-' or '?' or ':' or ',' or '[' or ']' or '{' or '}' or '#' or '&' or '*' or '!' or '|' or '>' or '\'' or '"' or '%' or '@' or '`')
        {
            return true;
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c == '\r' || c == '\n' || c == ':' || c == '#' || c == '"' || c == '\\' || c == '{' || c == '}' || c == '[' || c == ']')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsYamlSpecialKeyword(ReadOnlySpan<char> s)
    {
        return s.Length switch
        {
            1 => s[0] is 'y' or 'Y' or 'n' or 'N' or '~',
            2 => s.Equals("no", StringComparison.OrdinalIgnoreCase)
                || s.Equals("on", StringComparison.OrdinalIgnoreCase),
            3 => s.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || s.Equals("off", StringComparison.OrdinalIgnoreCase),
            4 => s.Equals("true", StringComparison.OrdinalIgnoreCase)
                || s.Equals("null", StringComparison.OrdinalIgnoreCase)
                || s.Equals(".nan", StringComparison.OrdinalIgnoreCase)
                || s.Equals(".inf", StringComparison.OrdinalIgnoreCase),
            5 => s.Equals("false", StringComparison.OrdinalIgnoreCase)
                || s.Equals("-.inf", StringComparison.OrdinalIgnoreCase)
                || s.Equals("+.inf", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    // Dictionary Field Conversion Helpers

    private static bool TryConvertFloat(object? raw, out float value)
    {
        value = 0f;
        if (raw == null) return false;
        try
        {
            value = Convert.ToSingle(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryConvertInt(object? raw, out int value)
    {
        value = 0;
        if (raw == null) return false;
        try
        {
            value = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryConvertLong(object? raw, out long value)
    {
        value = 0;
        if (raw == null) return false;
        try
        {
            value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
