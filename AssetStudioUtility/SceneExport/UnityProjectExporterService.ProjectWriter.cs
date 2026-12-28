using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private sealed record ProjectLayout(
        string Root, string Prefix, string Settings, string Assets, string PrimaryFolder,
        string PrimaryDirectory, string Materials, string Meshes, string Textures)
    {
        internal static ProjectLayout Create(string rootDirFull, string rootDirWithSep, bool isPrefabExport)
        {
            Directory.CreateDirectory(rootDirFull);

            var projectSettingsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "ProjectSettings"));
            var assetsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(rootDirFull, "Assets"));
            var primaryContainerFolderName = isPrefabExport ? "Prefabs" : "Scenes";
            var primaryContainerDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, primaryContainerFolderName));
            var materialsDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Materials"));
            var meshesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Meshes"));
            var texturesDir = EnsureConfinedDirectory(rootDirWithSep, Path.Combine(assetsDir, "Textures"));
            return new ProjectLayout(rootDirFull, rootDirWithSep, projectSettingsDir, assetsDir,
                primaryContainerFolderName, primaryContainerDir, materialsDir, meshesDir, texturesDir);
        }
    }

    private sealed class ProjectWriter(
        ProjectLayout layout,
        IReadOnlyList<GameObject> rootGameObjects,
        UnityProjectExportOptions options,
        bool isPrefabExport,
        string safePrimaryName,
        GameObject? prefabRoot,
        ExportState state,
        Action<int, int, string>? progressCallback,
        CancellationToken cancellationToken,
        Stopwatch sw)
    {
        internal UnityProjectExportResult Export()
        {
            string unityVersion = DetectUnityVersion(rootGameObjects, options.UnityVersion);
            IndexScene();
            if (state.SceneNodes.Count == 0)
            {
                sw.Stop();
                return BuildFailureResult(
                    isPrefabExport,
                    options,
                    layout.Root,
                    safePrimaryName,
                    $"No GameObjects remained after filtering '{safePrimaryName}'.",
                    sw.ElapsedMilliseconds,
                    state);
            }

            ConfigureProject(unityVersion);
            WriteSettings(unityVersion);
            WriteTexturesAndUi();
            WriteGeometryAndMaterials();
            WriteExtendedAssets();
            state.UrpAssets?.WriteAssets(cancellationToken);
            var (sceneFilePath, prefabFilePath) = WriteHierarchy();
            var scriptSummary = RecoverScriptsAndValidateUi();

            string? unityPackagePath = null;
            if (options.AlsoBuildUnityPackage)
            {
                var failure = PackageProject(sceneFilePath, prefabFilePath, out unityPackagePath);
                if (failure != null)
                    return failure;
            }

            sw.Stop();
            return Complete(unityVersion, sceneFilePath, prefabFilePath, unityPackagePath, scriptSummary);
        }

        private void IndexScene()
        {
            if (options.TargetLodLevel.HasValue)
            {
                progressCallback?.Invoke(3, 100, $"Inspecting LODGroups for LOD{Math.Max(0, options.TargetLodLevel.Value)} filtering...");
                var lodExclusions = ModelConverter.ComputeLodGroupExclusions(
                    rootGameObjects,
                    targetLodLevel: Math.Max(0, options.TargetLodLevel.Value),
                    includeInactive: options.IncludeInactive,
                    cancellationToken: cancellationToken);
                state.LodExclusions = lodExclusions;
                state.LodGroupsFiltered = lodExclusions.FilteredLodGroupCount;
            }

            progressCallback?.Invoke(8, 100, $"Indexing {(isPrefabExport ? "prefab" : "scene")} '{safePrimaryName}' hierarchy...");
            CollectSceneGraph(rootGameObjects, state, cancellationToken);
            DiscoverSceneLevelExtendedAssets(rootGameObjects, state, cancellationToken);
            RegisterExplicitTimelineDescriptors(state);
            AttachOnDemandTimelineBindingComponents(state);
            RegisterSelectedAssets();
            DiscoverSceneLevelComputeShaders(rootGameObjects, state, cancellationToken);
            if (!isPrefabExport && options.ScriptSpawnAttachments is { Count: > 0 })
            {
                AttachScriptSpawnedSubtrees(options.ScriptSpawnAttachments, state, cancellationToken);
            }
        }

        private void RegisterSelectedAssets()
        {
            if ((!options.ExportMaterials && options.SelectedMaterials.Count > 0)
                || (!options.ExportTextures && options.SelectedTextures.Count > 0)
                || (!options.ExportComputeShaders && options.SelectedComputeShaders.Count > 0))
                throw new InvalidDataException("Selected materials, textures, or compute shaders cannot be included with their export disabled.");
            foreach (var material in options.SelectedMaterials)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterMaterialAsset(material, state);
            }
            foreach (var texture in options.SelectedTextures)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterTextureAsset(texture, false, state);
            }
            foreach (var computeShader in options.SelectedComputeShaders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RegisterComputeShaderAsset(computeShader, state);
            }
        }

        private void ConfigureProject(string unityVersion)
        {
            if (options.ExportPrefabInstances && state.PrefabInstanceCount == 0 && state.PrefabVariantCount == 0)
            {
                state.RecordDiagnostic(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Info,
                    Outcome = ExportItemOutcome.Exported,
                    Code = "StrippedPrefabLineage",
                    AssetName = safePrimaryName,
                    AssetType = isPrefabExport ? "Prefab" : "Scene",
                    Message = "Source serialized data contained no PrefabInstance (ClassID 1001) lineage; compiled player builds discard editor prefab links, so objects were reconstructed as standalone hierarchy nodes."
                });
            }

            state.UnityVersion = unityVersion;
            if (!isPrefabExport) RegisterSourceUrpAssets(state, cancellationToken);
            ResolveRenderPipelineForState(state);
        }

        private void WriteSettings(string unityVersion)
        {
            progressCallback?.Invoke(15, 100, "Writing ProjectSettings and folder metadata...");
            WriteProjectVersionTxt(layout.Prefix, Path.Combine(layout.Settings, "ProjectVersion.txt"), unityVersion);
            WriteTagManagerAsset(layout.Prefix, Path.Combine(layout.Settings, "TagManager.asset"), state);
            if (RequiresPackagesManifest(state))
            {
                var packagesDir = EnsureConfinedDirectory(layout.Prefix, Path.Combine(layout.Root, "Packages"));
                WritePackagesManifestJson(layout.Prefix, packagesDir, state);
                WriteExtendedPackagesManifestEntries(layout.Prefix, packagesDir, state);
            }
            WriteFolderMeta(layout.Prefix, Path.Combine(layout.Assets, layout.PrimaryFolder + ".meta"), layout.PrimaryFolder);
            WriteFolderMeta(layout.Prefix, Path.Combine(layout.Assets, "Materials.meta"), "Materials");
            WriteFolderMeta(layout.Prefix, Path.Combine(layout.Assets, "Meshes.meta"), "Meshes");
            WriteFolderMeta(layout.Prefix, Path.Combine(layout.Assets, "Textures.meta"), "Textures");
        }

        private void WriteTexturesAndUi()
        {
            if (options.ExportTextures && (state.TexturesToExport.Count > 0 || state.TerrainAssets.Count > 0 || state.NativeTerrainAssets.Count > 0))
            {
                progressCallback?.Invoke(25, 100, $"Exporting {state.TexturesToExport.Count:N0} texture(s)...");
                ExportTextures(state, layout.Textures, cancellationToken);
                foreach (var texture in options.SelectedTextures)
                    if (!state.TexturesByRef[texture].Exported)
                        throw new InvalidDataException($"Cannot write selected texture '{texture.m_Name}' ({texture.m_PathID}).");
            }
            if (options.ExportTextures && state.SpritesToExport.Count > 0)
            {
                progressCallback?.Invoke(35, 100, $"Exporting {state.SpritesToExport.Count:N0} sprite(s)...");
                ExportSprites(state, layout.Assets, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportUiComponents && state.FontsToExport.Count > 0)
            {
                progressCallback?.Invoke(40, 100, $"Exporting {state.FontsToExport.Count:N0} font(s)...");
                ExportFonts(state, layout.Assets, cancellationToken);
            }
        }

        private void WriteGeometryAndMaterials()
        {
            if (options.ExportMeshes && state.MeshesToExport.Count > 0)
            {
                progressCallback?.Invoke(45, 100, $"Exporting {state.MeshesToExport.Count:N0} mesh(es)...");
                ExportMeshes(state, layout.Meshes, cancellationToken);
            }

            if (options.ExportTerrains && state.TerrainAssets.Count > 0)
            {
                progressCallback?.Invoke(58, 100, $"Exporting {state.TerrainAssets.Count:N0} terrain(s)...");
                ExportTerrains(state, layout.Meshes, layout.Textures, layout.Materials, cancellationToken);
                SkiaSharp.SKGraphics.PurgeAllCaches();
            }
            if (options.ExportTerrains && (state.NativeTerrainAssets.Count > 0 || state.TerrainLayersToExport.Count > 0))
            {
                progressCallback?.Invoke(62, 100, $"Streaming {state.NativeTerrainAssets.Count:N0} native TerrainData asset(s)...");
                ExportNativeTerrains(state, layout.Assets, layout.Textures, cancellationToken);
            }

            if (options.ExportMaterials && state.MaterialsToExport.Count > 0)
            {
                progressCallback?.Invoke(68, 100, $"Exporting {state.MaterialsToExport.Count:N0} material(s)...");
                ExportMaterials(state, layout.Materials, cancellationToken);
            }
        }

        private void WriteExtendedAssets()
        {
            ExportExtendedUnityAssets(state, layout.Assets, layout.Textures, layout.Meshes, layout.Materials, cancellationToken);
            ExportTimelineAndMediaAssets(state, layout.Assets, cancellationToken);

            if (options.ExportComputeShaders && state.ComputeShadersToExport.Count > 0)
            {
                progressCallback?.Invoke(73, 100, $"Exporting {state.ComputeShadersToExport.Count:N0} compute shader(s)...");
                ExportComputeShaders(state, layout.Assets, cancellationToken);
                foreach (var computeShader in options.SelectedComputeShaders)
                    if (!state.ComputeShadersByRef[computeShader].Exported)
                        throw new InvalidDataException($"Cannot write selected compute shader '{computeShader.m_Name}' ({computeShader.m_PathID}).");
            }

            if (options.ExportColliders && options.ExportColliderAuxiliaryMeshes && state.ColliderAuxiliaryTargets.Count > 0)
            {
                progressCallback?.Invoke(75, 100, $"Exporting {state.ColliderAuxiliaryTargets.Count:N0} auxiliary collider mesh(es)...");
                ExportColliderAuxiliaryMeshes(state, layout.Assets, cancellationToken);
            }
        }

        private (string Scene, string? Prefab) WriteHierarchy()
        {
            string sceneFilePath = string.Empty;
            string? prefabFilePath = null;
            if (isPrefabExport)
            {
                progressCallback?.Invoke(82, 100, $"Streaming {safePrimaryName}.prefab...");
                prefabFilePath = EnsureConfinedPath(layout.Prefix, Path.Combine(layout.PrimaryDirectory, safePrimaryName + ".prefab"));
                WriteUnityPrefabFile(prefabFilePath, state, cancellationToken);
                WritePrefabMetaFile(
                    EnsureConfinedPath(layout.Prefix, prefabFilePath + ".meta"),
                    ComputeUnityAssetGuid("prefab", prefabRoot?.assetsFile?.fileName, prefabRoot?.m_PathID ?? 0, safePrimaryName));
            }
            else
            {
                progressCallback?.Invoke(82, 100, $"Streaming {safePrimaryName}.unity...");
                sceneFilePath = EnsureConfinedPath(layout.Prefix, Path.Combine(layout.PrimaryDirectory, safePrimaryName + ".unity"));
                WriteUnitySceneFile(sceneFilePath, state, cancellationToken);
                WriteSceneMetaFile(
                    EnsureConfinedPath(layout.Prefix, sceneFilePath + ".meta"),
                    ComputeUnityAssetGuid("scene", options.ScenePath, 0, safePrimaryName));
            }
            return (sceneFilePath, prefabFilePath);
        }

        private UnityProjectScriptExportSummary? RecoverScriptsAndValidateUi()
        {
            UnityProjectScriptExportSummary? scriptSummary = RunScriptRecoveryAndStubGeneration(
                layout.Root,
                layout.Prefix,
                layout.Assets,
                options,
                state,
                progressCallback,
                cancellationToken);

            if (options.ValidateMultiResolutionUi)
            {
                progressCallback?.Invoke(91, 100, "Validating multi-resolution Canvas & TextMeshPro layouts...");
                state.UiValidationReport = UiMultiResolutionValidator.ValidateSceneHierarchy(
                    rootGameObjects,
                    options.UiValidationResolutions,
                    options.MonoBehaviourFieldProvider,
                    options.NativeObjectFieldProvider,
                    options.ObjectResolver);
            }
            return scriptSummary;
        }

        private UnityProjectExportResult? PackageProject(string sceneFilePath, string? prefabFilePath,
            out string? unityPackagePath)
        {
            unityPackagePath = null;
            progressCallback?.Invoke(93, 100, "Packing .unitypackage archive...");
            var targetPackagePath = !string.IsNullOrWhiteSpace(options.UnityPackageOutputPath)
                ? Path.GetFullPath(options.UnityPackageOutputPath)
                : layout.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".unitypackage";

            var packageExporter = new UnityPackageExporterService();
            var pkgResult = packageExporter.ExportFromUnityProjectDirectory(
                new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = layout.Root,
                    OutputPackagePath = targetPackagePath,
                    IncludeScripts = true,
                    OverwriteExisting = true,
                    ThrowOnCancellation = options.ThrowOnCancellation
                },
                ct: cancellationToken);

            if (pkgResult.Status == ExportOutcomeStatus.Cancelled)
            {
                sw.Stop();
                if (options.ThrowOnCancellation)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return BuildCancelledResult(
                    isPrefabExport,
                    options,
                    layout.Root,
                    safePrimaryName,
                    sw.ElapsedMilliseconds,
                    state,
                    sceneFilePath,
                    prefabFilePath);
            }

            if (pkgResult.Report?.Diagnostics != null)
            {
                foreach (var pkgDiag in pkgResult.Report.Diagnostics)
                {
                    state.RecordDiagnostic(pkgDiag);
                }
            }

            if (!pkgResult.Success)
            {
                sw.Stop();
                return BuildFailureResult(
                    isPrefabExport,
                    options,
                    layout.Root,
                    safePrimaryName,
                    $"Unity project exported, but .unitypackage packing failed: {pkgResult.ErrorMessage}",
                    sw.ElapsedMilliseconds,
                    state,
                    sceneFilePath,
                    prefabFilePath);
            }

            unityPackagePath = pkgResult.OutputPackagePath;
            return null;
        }

        private UnityProjectExportResult Complete(string unityVersion, string sceneFilePath,
            string? prefabFilePath, string? unityPackagePath, UnityProjectScriptExportSummary? scriptSummary)
        {
            UnityProjectExportManifest? manifest = null;
            string? manifestPath = null;
            if (options.WriteManifest)
            {
                progressCallback?.Invoke(97, 100, "Writing ExportManifest.json...");
                manifest = BuildManifest(
                    options,
                    safePrimaryName,
                    unityVersion,
                    sw.ElapsedMilliseconds,
                    layout.Root,
                    sceneFilePath,
                    prefabFilePath,
                    unityPackagePath,
                    state,
                    scriptSummary);
                manifestPath = EnsureConfinedPath(layout.Prefix, Path.Combine(layout.Root, "ExportManifest.json"));
                using (var manifestFs = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize))
                {
                    JsonSerializer.Serialize(manifestFs, manifest, ManifestJsonOptions);
                }
            }

            progressCallback?.Invoke(100, 100, isPrefabExport ? "Unity prefab export complete." : "Unity project export complete.");
            var stats = manifest?.Statistics ?? BuildStatistics(state);
            var unifiedDiagnostics = manifest?.Diagnostics ?? BuildUnifiedDiagnostics(state, options);
            var (skippedCount, partialCount, failedCount) = ComputeDiagnosticOutcomeCounts(state, stats, unifiedDiagnostics);
            var exportKindLabel = isPrefabExport ? "Unity prefab" : "Unity project";
            var destinationLabel = !string.IsNullOrEmpty(unityPackagePath)
                ? $"{layout.Root} (package: {unityPackagePath})"
                : layout.Root;
            var outcomeStatus = ExportReport.ComputeOutcomeStatus(
                exportedCount: Math.Max(1, stats.GameObjects),
                skippedCount: skippedCount,
                partialCount: partialCount,
                failedCount: failedCount);
            var isPartial = state.TruncationDiagnostics.Count > 0 || outcomeStatus == ExportOutcomeStatus.Partial;
            var truncationNote = state.TruncationDiagnostics.Count > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $" [PARTIAL: {state.TruncationDiagnostics.Count:N0} truncated field(s), {state.TruncationDiagnostics.Sum(static t => t.OmittedCount):N0} omitted item(s)]")
                : (isPartial
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $" [PARTIAL: {partialCount:N0} partial, {failedCount:N0} failed diagnostic(s)]")
                    : string.Empty);
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"Exported {exportKindLabel} '{safePrimaryName}' ({sw.ElapsedMilliseconds:N0} ms): {stats.GameObjects:N0} GameObjects ({stats.InactiveGameObjects:N0} inactive), {stats.UniqueMeshes:N0} meshes, {stats.UniqueMaterials:N0} materials, {stats.UniqueTextures:N0} textures, {stats.Terrains:N0} terrains, {stats.MonoBehaviours:N0} scripts{truncationNote} -> {destinationLabel}");

            var buildIdentity = ExportBuildIdentity.Resolve(typeof(UnityProjectExporterService).Assembly);
            var report = new ExportReport
            {
                Operation = isPrefabExport ? "UnityPrefabExport" : "UnityProjectExport",
                Status = outcomeStatus,
                ExporterVersion = buildIdentity.DisplayVersion,
                CommitHash = buildIdentity.CommitHash,
                BuildChannel = buildIdentity.BuildChannel,
                ElapsedMs = sw.ElapsedMilliseconds,
                InputPath = options.ScenePath ?? string.Empty,
                OutputDirectory = layout.Root,
                Options = BuildExportOptionsDictionary(options),
                ExportedCount = stats.UniqueMeshes + stats.UniqueMaterials + stats.UniqueTextures + stats.UniqueSprites + stats.UniqueFonts + stats.UniqueAnimationClips + stats.UniqueAudioClips + stats.TimelineAssets + stats.UniqueComputeShaders + stats.Terrains + stats.ColliderMeshesExported + 1,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = 0,
                MissingDependencies = manifest?.MissingDependencies ?? (options.MissingDependencies != null
                    ? options.MissingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                    : new List<string>()),
                Diagnostics = unifiedDiagnostics
            };

            return new UnityProjectExportResult
            {
                Success = true,
                Status = outcomeStatus,
                IsPartial = isPartial,
                OutputDirectory = layout.Root,
                SceneFilePath = sceneFilePath,
                PrefabFilePath = prefabFilePath,
                UnityPackagePath = unityPackagePath,
                ManifestPath = manifestPath,
                Manifest = manifest,
                Report = report,
                TruncationDiagnostics = new List<UnityProjectTruncationDiagnostic>(state.TruncationDiagnostics),
                SceneName = safePrimaryName,
                SummaryMessage = summary
            };
        }
    }
}
