
namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private static void RegisterComponentForNode(
        GameObject go,
        SceneNodeRecord node,
        AssetStudio.Object compObj,
        ExportState state)
    {
        new ComponentRegistration(go, node, state).Register(compObj);
    }

    // A registration borrows the current node and its export state. File ID allocation and
    // record insertion follow source component order, including components that expand to a pair.
    private readonly struct ComponentRegistration(GameObject go, SceneNodeRecord node, ExportState state)
    {
        public void Register(AssetStudio.Object compObj)
        {
            switch (compObj)
            {
                case Transform:
                    return;
                case Animator animator:
                    RegisterAnimator(node, animator, state);
                    break;
                case MeshFilter filter:
                    RegisterMeshFilter(filter);
                    break;
                case MeshRenderer renderer:
                    RegisterRenderer(renderer, ExportedComponentKind.MeshRenderer, ref state.MeshRendererCount);
                    break;
                case SkinnedMeshRenderer skinned:
                    RegisterRenderer(skinned, ExportedComponentKind.SkinnedMeshRenderer, ref state.SkinnedMeshRendererCount);
                    break;
                case Camera camera:
                    RegisterSimpleComponent(camera, ExportedComponentKind.Camera, ref state.CameraCount);
                    break;
                case Light light:
                    RegisterSimpleComponent(light, ExportedComponentKind.Light, ref state.LightCount);
                    break;
                case LODGroup lod:
                    RegisterSimpleComponent(lod, ExportedComponentKind.LODGroup, ref state.LodGroupCount);
                    break;
                case Terrain terrain when state.Options.ExportTerrains:
                    RegisterTerrain(terrain);
                    break;
                case MonoBehaviour behaviour when state.Options.ExportMonoBehaviours:
                    RegisterMonoBehaviour(behaviour);
                    break;
                default:
                    RegisterAdditionalComponent(compObj);
                    break;
            }
        }

        private long RegisterLocal(AssetStudio.Object source)
        {
            var fileId = state.AllocateFileId();
            state.RegisterLocalObject(source, fileId);
            return fileId;
        }

        private void RegisterSimpleComponent(AssetStudio.Object source, ExportedComponentKind kind, ref int count)
        {
            var fileId = RegisterLocal(source);
            count++;
            node.Components.Add(new ExportedComponentRecord
            {
                Kind = kind,
                FileId = fileId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerNode = node,
                SourceObject = source
            });
        }

        private void RegisterMeshFilter(MeshFilter mf)
        {
            if (state.Options.TargetLodLevel.HasValue
                && go.m_MeshRenderer != null
                && IsRendererExcludedByLodFilter(go.m_MeshRenderer, state))
            {
                return;
            }

            var compId = RegisterLocal(mf);
            state.MeshFilterCount++;

            ExportedMeshAsset? exportedMesh = null;
            if (state.Options.ExportMeshes)
            {
                var mesh = ResolveMeshFromMeshFilter(go, mf, state);
                if (mesh != null)
                {
                    exportedMesh = RegisterMeshAsset(mesh, state);
                }
                else if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                {
                    state.RecordMissingAsset("Mesh", mf.m_Mesh.m_PathID, ResolvePPtrFileName(mf.assetsFile, mf.m_Mesh.m_FileID), go.m_Name ?? string.Empty);
                }
            }

            node.Components.Add(new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.MeshFilter,
                FileId = compId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerNode = node,
                SourceObject = mf,
                ResolvedMesh = exportedMesh
            });
        }

        private void RegisterRenderer(Renderer renderer, ExportedComponentKind kind, ref int count)
        {
            if (state.Options.TargetLodLevel.HasValue && IsRendererExcludedByLodFilter(renderer, state))
            {
                state.RenderersSkippedByLodFilter++;
                return;
            }

            var fileId = RegisterLocal(renderer);
            count++;
            if (renderer.m_CastShadows == Renderer.ShadowCastingModeShadowsOnly)
            {
                state.ShadowsOnlyRendererCount++;
            }

            var mesh = ResolveMeshForRenderer(go, renderer, state);
            var exportedMesh = renderer is SkinnedMeshRenderer skinned ? RegisterSkinnedMesh(skinned, mesh) : null;
            var materials = ResolveRendererMaterials(renderer, mesh, go.m_Name ?? string.Empty, state);
            node.Components.Add(new ExportedComponentRecord
            {
                Kind = kind,
                FileId = fileId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerNode = node,
                SourceObject = renderer,
                ResolvedMesh = exportedMesh,
                ResolvedMaterials = materials
            });
        }

        private ExportedMeshAsset? RegisterSkinnedMesh(SkinnedMeshRenderer smr, Mesh? mesh)
        {
            ExportedMeshAsset? exportedMesh = state.Options.ExportMeshes && mesh != null
                ? RegisterMeshAsset(mesh, state, requiresSkinning: true)
                : null;
            if (exportedMesh != null && smr.m_Bones is { Length: > 0 } && smr.m_Bones.Length > exportedMesh.MaxSkinBoneCount)
            {
                exportedMesh.MaxSkinBoneCount = smr.m_Bones.Length;
            }
            if (mesh == null && smr.m_Mesh != null && !smr.m_Mesh.IsNull)
            {
                state.RecordMissingAsset("Mesh", smr.m_Mesh.m_PathID, ResolvePPtrFileName(smr.assetsFile, smr.m_Mesh.m_FileID), go.m_Name ?? string.Empty);
            }
            return exportedMesh;
        }

        private void RegisterTerrain(Terrain terrain)
        {
            var terrainData = ResolveTerrainData(terrain);
            if (state.Options.TerrainExportMode == UnityTerrainExportMode.NativeTerrainData && terrainData != null)
            {
                if (terrainData.HasValidHeightmap)
                    RegisterNativeTerrain(terrain, terrainData);
                else
                    RegisterTerrainWithDamagedHeightmap(terrain, terrainData);
                return;
            }

            if (terrainData == null || !terrainData.HasValidHeightmap)
            {
                if (terrain.m_TerrainData != null && !terrain.m_TerrainData.IsNull)
                {
                    state.RecordMissingAsset("TerrainData", terrain.m_TerrainData.m_PathID, ResolvePPtrFileName(terrain.assetsFile, terrain.m_TerrainData.m_FileID), go.m_Name ?? string.Empty);
                }
                return;
            }

            var terrainAsset = RegisterTerrainAsset(terrain, terrainData, go.m_Name, state);
            RegisterTerrainMeshPair(terrain, terrainAsset);
        }

        private void RegisterTerrainWithDamagedHeightmap(Terrain terrain, TerrainData terrainData)
        {
            var fallbackTd = BuildSafeFallbackTerrainDataForCorruptHeightmap(terrainData);
            var fallbackAsset = RegisterTerrainAsset(terrain, fallbackTd, go.m_Name, state);
            fallbackAsset.IsFallbackFromNative = true;
            fallbackAsset.FallbackReason = "HeightmapMissingOrCorrupt";
            state.RecordAssetPartial(
                "TerrainData",
                terrainData.m_Name ?? fallbackAsset.SafeName,
                terrainData.assetsFile?.fileName,
                terrainData.m_PathID,
                "NativeTerrainFallbackToMesh",
                "m_Heightmap",
                $"TerrainData '{fallbackAsset.SafeName}' had missing or corrupt heightmap; fell back explicitly to converted mesh .fbx + baked splatmap.");
            RegisterTerrainMeshPair(terrain, fallbackAsset);
        }

        private void RegisterNativeTerrain(Terrain terrain, TerrainData terrainData)
        {
            var nativeTerrain = RegisterNativeTerrainAsset(terrain, terrainData, go.m_Name, state);
            state.TerrainCount++;
            state.NativeTerrainCount++;

            var terrainCompId = RegisterLocal(terrain);
            node.Components.Add(new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.TerrainNative,
                FileId = terrainCompId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerGameObjectName = go.m_Name ?? string.Empty,
                OwnerNode = node,
                SourceObject = terrain,
                ResolvedNativeTerrain = nativeTerrain
            });

            // Back-link any TerrainCollider already registered on this GameObject.
            for (int ci = 0; ci < node.Components.Count; ci++)
            {
                if (node.Components[ci].Kind == ExportedComponentKind.TerrainCollider
                    && node.Components[ci].ResolvedNativeTerrain == null)
                {
                    node.Components[ci].ResolvedNativeTerrain = nativeTerrain;
                }
            }
        }

        private void RegisterTerrainMeshPair(Terrain terrain, ExportedTerrainAsset terrainAsset)
        {
            state.TerrainCount++;
            // Only the renderer is addressable by the original Terrain's PPtr.
            var mfId = state.AllocateFileId();
            var mrId = RegisterLocal(terrain);
            state.MeshFilterCount++;
            state.MeshRendererCount++;

            node.Components.Add(new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.TerrainMeshFilter,
                FileId = mfId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerNode = node,
                SourceObject = terrain,
                ResolvedTerrain = terrainAsset
            });
            node.Components.Add(new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.TerrainMeshRenderer,
                FileId = mrId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerNode = node,
                SourceObject = terrain,
                ResolvedTerrain = terrainAsset
            });
        }

        private void RegisterMonoBehaviour(MonoBehaviour mb)
        {
            var compId = RegisterLocal(mb);
            state.MonoBehaviourCount++;

            var scriptGuid = RegisterScript(mb, out var isBuiltInUiDocument);
            IndexMonoBehaviourReferencedAssets(mb, state);

            node.Components.Add(new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.MonoBehaviour,
                FileId = compId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerGameObjectName = go.m_Name ?? string.Empty,
                OwnerNode = node,
                SourceObject = mb,
                MonoScriptGuid = scriptGuid,
                IsBuiltInUiDocument = isBuiltInUiDocument
            });
        }

        private string? RegisterScript(MonoBehaviour mb, out bool isBuiltInUiDocument)
        {
            string? scriptGuid = null;
            isBuiltInUiDocument = false;
            bool isOfficialUiPackageScript = false;
            var monoScript = ResolveMonoScript(mb, state);
            if (monoScript != null)
            {
                if (TryIndexUiToolkitMonoBehaviour(mb, monoScript, state, out isBuiltInUiDocument))
                {
                    scriptGuid = null;
                }
                else if (TryResolveOfficialUnityPackageScriptGuid(monoScript, out var officialGuid, out var isTmp))
                {
                    scriptGuid = officialGuid;
                    isOfficialUiPackageScript = true;
                    state.RequiresUguiPackage = true;
                    if (isTmp)
                    {
                        state.RequiresTextMeshProPackage = true;
                    }
                }
                else
                {
                    scriptGuid = ComputeMonoScriptGuid(monoScript.m_AssemblyName, monoScript.m_Namespace, monoScript.m_ClassName);
                }

                if (!string.IsNullOrEmpty(scriptGuid))
                {
                    RecordScriptUsage(state, mb, monoScript, scriptGuid, isOfficialUiPackageScript);
                }
            }
            else if (mb.m_Script != null && !mb.m_Script.IsNull)
            {
                state.RecordMissingAsset("MonoScript", mb.m_Script.m_PathID, ResolvePPtrFileName(mb.assetsFile, mb.m_Script.m_FileID), go.m_Name ?? string.Empty);
            }
            return scriptGuid;
        }

        internal static void RecordScriptUsage(ExportState state, MonoBehaviour mb, MonoScript monoScript, string scriptGuid, bool isOfficialUiPackageScript)
        {
            if (!state.ScriptUsage.TryGetValue(scriptGuid, out var counter))
            {
                counter = new ScriptUsageCounter
                {
                    Assembly = monoScript.m_AssemblyName ?? string.Empty,
                    Namespace = monoScript.m_Namespace ?? string.Empty,
                    ClassName = monoScript.m_ClassName ?? string.Empty,
                    Guid = scriptGuid,
                    IsOfficialUnityPackage = isOfficialUiPackageScript,
                    SampleBehaviour = mb,
                    SampleScript = monoScript,
                    RecoveryKind = isOfficialUiPackageScript ? ScriptRecoveryKind.RecoveredSource : ScriptRecoveryKind.Unavailable,
                    SourceOrigin = isOfficialUiPackageScript ? ScriptSourceOrigin.OfficialUnityPackage : ScriptSourceOrigin.Unknown
                };
                state.ScriptUsage[scriptGuid] = counter;
            }
            else if (counter.SampleBehaviour == null)
            {
                counter.SampleBehaviour = mb;
                counter.SampleScript ??= monoScript;
            }
            counter.Count++;
        }

        private void RegisterAdditionalComponent(AssetStudio.Object compObj)
        {
            if (TryRegisterUiOrParticleComponent(go, node, compObj, state)
                || TryRegisterExtendedUnityComponent(go, node, compObj, state)
                || !state.Options.ExportColliders)
            {
                return;
            }

            ExportedComponentKind? colliderKind = compObj.type switch
            {
                ClassIDType.BoxCollider => ExportedComponentKind.BoxCollider,
                ClassIDType.SphereCollider => ExportedComponentKind.SphereCollider,
                ClassIDType.CapsuleCollider => ExportedComponentKind.CapsuleCollider,
                ClassIDType.MeshCollider => ExportedComponentKind.MeshCollider,
                _ => null
            };

            if (colliderKind.HasValue)
            {
                RegisterCollider(compObj, colliderKind.Value);
            }
        }

        private void RegisterCollider(AssetStudio.Object compObj, ExportedComponentKind kind)
        {
            var compId = RegisterLocal(compObj);
            state.ColliderCount++;

            var colliderMesh = kind == ExportedComponentKind.MeshCollider
                && (state.Options.ExportMeshes || state.Options.ExportColliderAuxiliaryMeshes)
                    ? ResolveColliderMesh(compObj, state, go.m_Name ?? string.Empty)
                    : null;

            node.Components.Add(new ExportedComponentRecord
            {
                Kind = kind,
                FileId = compId,
                OwnerGameObjectFileId = node.GameObjectFileId,
                OwnerGameObjectName = go.m_Name ?? string.Empty,
                SourceObject = compObj,
                ResolvedMesh = colliderMesh != null && state.Options.ExportMeshes ? RegisterMeshAsset(colliderMesh, state) : null
            });

            if (state.Options.ExportColliderAuxiliaryMeshes)
            {
                state.ColliderAuxiliaryTargets.Add(new ColliderAuxiliaryTarget
                {
                    OwnerGameObjectName = string.IsNullOrWhiteSpace(go.m_Name) ? $"GameObject_{go.m_PathID}" : go.m_Name,
                    ColliderObject = compObj,
                    ResolvedMesh = colliderMesh
                });
            }
        }
    }
}
