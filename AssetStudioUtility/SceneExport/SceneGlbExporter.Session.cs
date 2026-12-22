using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace AssetStudio;

public partial class SceneGlbExporter
{
    private sealed class SceneExportSession(
        SceneGlbExporter exporter,
        IReadOnlyList<GameObject> rootGameObjects,
        SceneGlbExportOptions options,
        string fullOutputPath,
        SceneResourceResolvers resources,
        Action<int, int, string>? progressCallback,
        CancellationToken cancellationToken,
        Stopwatch sw)
    {
        private readonly SortedDictionary<string, int> unsupportedComponents = new(StringComparer.Ordinal);
        private int skippedInactiveObjects;
        private string? writtenManifestPath;
        private bool writingModel;

        internal SceneGlbExportResult Run()
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (spawnAnalysis, attachments) = ResolveScriptSpawns();
                InspectSceneForDiagnostics(
                    rootGameObjects,
                    options.IncludeInactive,
                    options.ExportCamerasAndLights,
                    unsupportedComponents,
                    resources.Missing,
                    ref skippedInactiveObjects,
                    cancellationToken);

                var conversionOptions = CreateConversionOptions(attachments);
                var terrainAuxTextures = new List<ImportedTexture>();
                using var converted = ConvertScene(conversionOptions, terrainAuxTextures);
                AttachTerrainTextures(converted, terrainAuxTextures);
                converted.IncludeSelectedAssets(options.SelectedMaterials, options.SelectedTextures, cancellationToken);
                SceneExportPlan.ReleaseConvertedSources(rootGameObjects, options.SceneSerializedFiles,
                    options.OnConversionCompleted, conversionOptions.EnableTempSpillStorage);

                var stats = WriteModel(converted);
                converted.Dispose();
                return Complete(converted, stats, spawnAnalysis);
            }
            catch (OperationCanceledException)
            {
                StopAndCleanUp();
                if (options.ThrowOnCancellation)
                    throw;

                return BuildSceneCancelledResult(options, fullOutputPath, rootGameObjects.Count,
                    sw.ElapsedMilliseconds, resources.Snapshot());
            }
            catch (Exception ex)
            {
                StopAndCleanUp();
                return BuildSceneFailureResult(options, fullOutputPath, rootGameObjects.Count, ex.Message,
                    "SceneExportError", sw.ElapsedMilliseconds, resources.Snapshot());
            }
        }

        private void StopAndCleanUp()
        {
            sw.Stop();
            if (writingModel)
                TryDeletePartialFile(fullOutputPath);
            if (!string.IsNullOrEmpty(writtenManifestPath))
                TryDeletePartialFile(writtenManifestPath);
        }

        private (SceneScriptSpawnAnalysisResult? Analysis, IReadOnlyList<SceneScriptSpawnAttachment>? Attachments)
            ResolveScriptSpawns()
        {
            SceneScriptSpawnAnalysisResult? spawnAnalysis = options.PreComputedScriptSpawnAnalysis;
            IReadOnlyList<SceneScriptSpawnAttachment>? spawnAttachments = options.PreResolvedScriptSpawnAttachments;
            if (options.ResolveStaticScriptSpawns)
            {
                progressCallback?.Invoke(3, 100, $"Analyzing static script spawns for '{options.SceneName}'...");
                if (spawnAnalysis == null)
                {
                    var analysisOptions = options.ScriptSpawnAnalysisOptions ?? new SceneScriptSpawnAnalysisOptions
                    {
                        IncludeInactiveGameObjects = options.IncludeInactive,
                        MaxSpawnedInstances = options.MaxScriptSpawnInstances
                    };
                    spawnAnalysis = exporter.AnalyzeScriptSpawns(rootGameObjects, analysisOptions, cancellationToken);
                }

                var analyzedAttachments = spawnAnalysis.ToModelConverterAttachments();
                if (spawnAttachments is { Count: > 0 })
                {
                    var merged = new List<SceneScriptSpawnAttachment>(spawnAttachments.Count + analyzedAttachments.Count);
                    merged.AddRange(spawnAttachments);
                    merged.AddRange(analyzedAttachments);
                    spawnAttachments = merged;
                }
                else
                {
                    spawnAttachments = analyzedAttachments;
                }
            }
            return (spawnAnalysis, spawnAttachments);
        }

        private SceneConversionOptions CreateConversionOptions(IReadOnlyList<SceneScriptSpawnAttachment>? spawnAttachments)
        {
            progressCallback?.Invoke(8, 100, $"Converting scene '{options.SceneName}'...");
            var effectiveMaxSpawnInstances = spawnAttachments is { Count: > 0 }
                ? Math.Max(options.MaxScriptSpawnInstances, spawnAttachments.Count)
                : options.MaxScriptSpawnInstances;
            return new SceneConversionOptions
            {
                SelectedClips = options.SelectedClips,
                LodExportMode = options.LodMode,
                IncludeCamerasAndLights = options.ExportCamerasAndLights,
                SkipDisabledCamerasAndLights = options.SkipDisabledRenderers,
                IncludeNodeProvenanceExtras = true,
                HideAuxiliaryAndShadowOnlyRenderers = options.HideAuxiliaryAndShadowOnlyRenderers,
                ScriptSpawnAttachments = spawnAttachments,
                MaxScriptSpawnInstances = effectiveMaxSpawnInstances,
                EnableTempSpillStorage = true
            };
        }

        private ModelConverter ConvertScene(SceneConversionOptions conversionOptions, List<ImportedTexture> terrainAuxTextures)
        {
            using var terrainAuxScope = TerrainMeshConverter.PushAuxiliaryTextureSink(terrainAuxTextures);
            return ModelConverter.CreateForScene(
                sceneName: options.SceneName,
                rootGameObjects: rootGameObjects,
                imageFormat: options.ImageFormat,
                includeInactive: options.IncludeInactive,
                includeAnimations: options.IncludeAnimations,
                textureResolver: resources.ResolveTexture,
                progressCallback: (done, total, status) =>
                {
                    var pct = total > 0 ? 8 + (int)((double)done / total * 72.0) : 45;
                    progressCallback?.Invoke(Math.Clamp(pct, 8, 80), 100, status);
                },
                cancellationToken: cancellationToken,
                meshResolver: resources.ResolveMesh,
                materialResolver: resources.ResolveMaterial,
                skipDisabledRenderers: options.SkipDisabledRenderers,
                sceneOptions: conversionOptions);
        }

        private static void AttachTerrainTextures(ModelConverter converted, List<ImportedTexture> terrainAuxTextures)
        {
            if (terrainAuxTextures.Count > 0)
            {
                var existingTexNames = new HashSet<string>(
                    converted.TextureList.Where(static t => !string.IsNullOrEmpty(t?.Name)).Select(static t => t.Name),
                    StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < terrainAuxTextures.Count; i++)
                {
                    var auxTex = terrainAuxTextures[i];
                    if (auxTex != null && !string.IsNullOrEmpty(auxTex.Name) && existingTexNames.Add(auxTex.Name))
                    {
                        converted.TextureList.Add(auxTex);
                    }
                }
            }
        }

        private GltfExportStatistics WriteModel(ModelConverter converted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progressCallback?.Invoke(85, 100, $"Writing {Path.GetFileName(fullOutputPath)} with glTF instancing...");

            using var gltfExporter = new GltfExporter(
                binary: options.Binary,
                scaleFactor: options.ScaleFactor,
                exportSkins: options.ExportSkins,
                exportAnimations: options.IncludeAnimations,
                exportBlendShape: options.ExportBlendShape,
                enableInstancing: options.EnableInstancing)
            {
                ReleaseImportedBuffersAfterEncode = true
            };
            writingModel = true;
            gltfExporter.Export(converted, fullOutputPath);
            return gltfExporter.LastExportStats;
        }

        private SceneGlbExportResult Complete(ModelConverter converted, GltfExportStatistics stats,
            SceneScriptSpawnAnalysisResult? spawnAnalysis)
        {
            var computedManifest = BuildSceneExportManifest(
                options,
                fullOutputPath,
                rootGameObjects,
                converted,
                stats,
                skippedInactiveObjects,
                resources.Missing,
                unsupportedComponents,
                spawnAnalysis,
                resources.Snapshot(),
                out var outcomeStatus,
                out var reportDiagnostics,
                out var skippedCount,
                out var partialCount,
                out var failedCount);

            var manifest = options.WriteManifest ? computedManifest : null;
            if (manifest != null)
                WriteManifest(manifest);

            sw.Stop();
            progressCallback?.Invoke(100, 100, "Scene export complete.");
            var shaderFallbackCount = computedManifest.ShaderResolutions.Count(static r => r.RequiresFallbackDiagnostic);
            var summary = BuildRichSummaryMessage(
                Path.GetFileName(fullOutputPath),
                stats,
                converted.SkippedLodRendererCount,
                converted.HiddenAuxiliaryRendererCount,
                converted.AttachedScriptSpawnCount,
                shaderFallbackCount,
                writtenManifestPath);

            var exportedCount = Math.Max(1, stats.TotalNodes > 0 ? stats.TotalNodes : rootGameObjects.Count);
            var report = BuildSceneExportReport(
                options,
                fullOutputPath,
                outcomeStatus,
                sw.ElapsedMilliseconds,
                exportedCount: exportedCount,
                skippedCount: skippedCount,
                partialCount: partialCount,
                failedCount: failedCount,
                cancelledCount: 0,
                missingDependencies: computedManifest.MissingDependencies,
                diagnostics: reportDiagnostics);

            return new SceneGlbExportResult
            {
                Success = true,
                Status = outcomeStatus,
                IsPartial = outcomeStatus == ExportOutcomeStatus.Partial,
                OutputPath = fullOutputPath,
                ManifestPath = writtenManifestPath,
                Manifest = manifest,
                SceneName = options.SceneName,
                RootGameObjectCount = rootGameObjects.Count,
                SkippedLodRendererCount = converted.SkippedLodRendererCount,
                HiddenAuxiliaryRendererCount = converted.HiddenAuxiliaryRendererCount,
                AttachedScriptSpawnCount = converted.AttachedScriptSpawnCount,
                SkippedInactiveObjectCount = skippedInactiveObjects,
                Stats = stats,
                Report = report,
                SummaryMessage = summary
            };
        }

        private void WriteManifest(SceneExportManifest manifest)
        {
            progressCallback?.Invoke(94, 100, "Writing scene reconstruction manifest (.manifest.json)...");
            var manifestPath = GetManifestPathForOutput(fullOutputPath);
            try
            {
                using var manifestStream = new FileStream(
                    manifestPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    FileOptions.SequentialScan);
                JsonSerializer.Serialize(manifestStream, manifest, ManifestJsonOptions);
            }
            catch
            {
                TryDeletePartialFile(manifestPath);
                throw;
            }
            writtenManifestPath = manifestPath;
        }
    }

    private sealed class SceneResourceResolvers(
        Func<Renderer, Mesh?>? meshResolver,
        Func<Renderer, Mesh, int, Material?>? materialResolver,
        Func<Material, string, PPtr<Texture>?, Texture2D?>? textureResolver,
        List<ExportDiagnostic> runtimeDiagnostics)
    {
        internal MissingAssetTracker Missing { get; } = new();

        internal List<ExportDiagnostic> Snapshot()
        {
            lock (runtimeDiagnostics)
                return new List<ExportDiagnostic>(runtimeDiagnostics);
        }

        private void RecordRuntimeDiagnostic(ExportDiagnostic diagnostic)
        {
            lock (runtimeDiagnostics)
                runtimeDiagnostics.Add(diagnostic);
        }

        internal Mesh? ResolveMesh(Renderer renderer)
        {
            Mesh? resolved = null;
            if (meshResolver != null)
            {
                try
                {
                    resolved = meshResolver(renderer);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    string ownerName = string.Empty;
                    if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
                    {
                        ownerName = ownerGo.m_Name ?? string.Empty;
                    }
                    RecordRuntimeDiagnostic(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "MeshResolverError",
                        AssetType = "Mesh",
                        AssetName = ownerName,
                        SourceFile = renderer?.assetsFile?.fileName ?? string.Empty,
                        PathId = renderer?.m_PathID ?? 0,
                        Message = $"Mesh resolver failed for renderer on '{ownerName}': {ex.Message}"
                    });
                }
            }
            if (resolved == null && renderer != null)
            {
                RecordMissingMeshIfNeeded(renderer, Missing);
            }
            return resolved;
        }

        internal Material? ResolveMaterial(Renderer renderer, Mesh mesh, int slotIndex)
        {
            Material? resolved = null;
            if (materialResolver != null)
            {
                try
                {
                    resolved = materialResolver(renderer, mesh, slotIndex);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    string ownerName = string.Empty;
                    if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
                    {
                        ownerName = ownerGo.m_Name ?? string.Empty;
                    }
                    RecordRuntimeDiagnostic(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "MaterialResolverError",
                        AssetType = "Material",
                        AssetName = ownerName,
                        SourceFile = renderer?.assetsFile?.fileName ?? string.Empty,
                        PathId = renderer?.m_PathID ?? 0,
                        FieldOrResource = string.Create(CultureInfo.InvariantCulture, $"m_Materials[{slotIndex}]"),
                        Message = $"Material resolver failed for slot {slotIndex} on '{ownerName}': {ex.Message}"
                    });
                }
            }
            if (resolved == null && renderer != null)
            {
                RecordMissingMaterialIfNeeded(renderer, slotIndex, Missing);
            }
            return resolved;
        }

        internal Texture2D? ResolveTexture(Material material, string propName, PPtr<Texture>? texPtr)
        {
            Texture2D? resolved = null;
            if (textureResolver != null)
            {
                try
                {
                    resolved = textureResolver(material, propName, texPtr);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordRuntimeDiagnostic(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "TextureResolverError",
                        AssetType = "Texture2D",
                        AssetName = material?.m_Name ?? string.Empty,
                        SourceFile = material?.assetsFile?.fileName ?? string.Empty,
                        PathId = texPtr?.m_PathID ?? material?.m_PathID ?? 0,
                        FieldOrResource = propName ?? string.Empty,
                        Message = $"Texture resolver failed for '{material?.m_Name}'.'{propName}': {ex.Message}"
                    });
                }
            }
            if (resolved == null && texPtr != null && !texPtr.IsNull && !texPtr.TryGet(out _))
            {
                var sourceFile = ResolvePPtrSourceFileName(material?.assetsFile, texPtr.m_FileID);
                Missing.Add("Texture", texPtr.m_PathID, sourceFile, material?.m_Name ?? string.Empty);
            }
            return resolved;
        }
    }
}
