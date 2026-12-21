#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI
{
    internal static partial class CliSceneExport
    {
        private sealed record PreparedScene(
            List<GameObject> Roots, string DefaultName, string SafeName, AnimationClip[] Clips,
            Material[] Materials, Texture2D[] Textures, List<string> ResolvedDependencies,
            List<string> MissingDependencies, SceneDependencyClosureResult Closure,
            List<(string InputPath, List<SerializedFile> Files)> AdditiveScenes)
        {
            internal SceneExportPlan CreatePlan(SceneArguments request)
            {
                bool includeInactive = request.IncludeInactiveOverride ?? (request.IsUnityTarget
                    || SceneExportPlan.IncludeInactiveRoots(Roots, request.HasExplicitSelection));
                var options = new SceneExportOptions
                {
                    IncludeInactive = includeInactive,
                    LodMode = request.LodMode,
                    ExportCamerasAndLights = request.ExportCamerasAndLights,
                    WriteManifest = request.WriteManifest
                };
                return new SceneExportPlan(DefaultName, Path.GetFullPath(request.InputPath), options, includeInactive)
                {
                    Materials = Materials,
                    Textures = Textures,
                    ResolvedDependencies = ResolvedDependencies,
                    MissingDependencies = MissingDependencies,
                    ThrowOnCancellation = true
                };
            }
        }

        private sealed class SceneInputPreparation(AssetsManager manager, SceneArguments request, CancellationToken cancellationToken)
        {
            private readonly List<(string InputPath, List<SerializedFile> Files)> additiveSeedGroups = new();
            private int primaryLoadedCount;

            internal void Load()
            {
                CliRunner.LoadPath(manager, request.InputPath, cancellationToken);
                lock (manager.loadLock)
                {
                    primaryLoadedCount = manager.assetsFileList.Count;
                }
                foreach (var addPath in request.AdditiveSceneInputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(addPath) && !Directory.Exists(addPath))
                    {
                        throw new FileNotFoundException($"Additive scene input path does not exist: '{addPath}'.", addPath);
                    }
                    int beforeCount;
                    lock (manager.loadLock)
                    {
                        beforeCount = manager.assetsFileList.Count;
                    }
                    CliRunner.LoadPath(manager, addPath, cancellationToken);
                    List<SerializedFile> addedFiles;
                    lock (manager.loadLock)
                    {
                        addedFiles = manager.assetsFileList.Skip(beforeCount).ToList();
                    }
                    if (addedFiles.Count > 0)
                    {
                        additiveSeedGroups.Add((addPath, addedFiles));
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            private SerializedFile FindFile(string name, long? requiredPathId = null)
            {
                var matches = manager.SnapshotAssetsFiles().Where(f =>
                    MatchesFileFilter(f.fileName, f.originalPath, name)
                    && (!requiredPathId.HasValue || f.ObjectInfoDic.ContainsKey(requiredPathId.Value)))
                    .Take(2)
                    .ToArray();
                if (matches.Length != 1)
                {
                    var target = requiredPathId.HasValue ? $"'{name}' with PathID {requiredPathId.Value}" : $"'{name}'";
                    throw new InvalidDataException($"Expected one serialized file matching {target}, found {(matches.Length == 0 ? "none" : "multiple")}.");
                }
                return matches[0];
            }

            private List<SerializedFile> SelectSeeds(out List<SerializedFile> extraDeps)
            {
                var loadedFiles = manager.SnapshotAssetsFiles();
                var seedFiles = new List<SerializedFile>();
                if (!string.IsNullOrWhiteSpace(request.FileFilter))
                {
                    seedFiles.AddRange(loadedFiles.Where(f => MatchesFileFilter(f.fileName, f.originalPath, request.FileFilter)));
                    if (seedFiles.Count == 0)
                    {
                        throw new InvalidDataException($"No serialized file matched --file '{request.FileFilter}'.");
                    }
                }
                else
                {
                    seedFiles.AddRange(additiveSeedGroups.Count > 0
                        ? loadedFiles.Take(primaryLoadedCount)
                        : loadedFiles);
                }
                extraDeps = request.ExplicitDependencies.Select(name => FindFile(name)).Distinct().ToList();
                foreach (var dep in extraDeps)
                {
                    if (!seedFiles.Contains(dep))
                    {
                        seedFiles.Add(dep);
                    }
                }

                foreach (var r in request.ExplicitRoots.Concat(request.ExplicitClips).Concat(request.ExplicitMaterials).Concat(request.ExplicitTextures))
                {
                    var sf = FindFile(r.File, r.Id);
                    if (!seedFiles.Contains(sf))
                    {
                        seedFiles.Add(sf);
                    }
                }
                return seedFiles;
            }

            private SceneDependencyClosureResult Materialize(List<SerializedFile> seedFiles)
            {
                var requiredTypes = BuildRequiredObjectTypes(
                    includeAnimations: request.ExplicitClips.Count > 0,
                    includeCamerasAndLights: request.ExportCamerasAndLights,
                    includeUnityProjectExtras: request.IsUnityTarget,
                    includeUi: request.ExportUi,
                    includeParticles: request.ExportParticles);

                var allSeedFilesForClosure = additiveSeedGroups.Count > 0
                    ? seedFiles.Concat(additiveSeedGroups.SelectMany(static g => g.Files)).Distinct().ToList()
                    : seedFiles;

                var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
                    manager,
                    allSeedFilesForClosure,
                    projectRoot: manager.ProjectRoot,
                    resolveSourcePathByFileName: fileName => ResolveSourcePathFromProjectIndex(manager, fileName),
                    cancellationToken: cancellationToken);

                foreach (var file in closure.AllLoadedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SceneGlbExporter.MaterializeSceneObjectsForFile(manager, file, requiredTypes, cancellationToken);
                }

                // Materialize scene-level NavMeshData & PrefabInstance only on seed scene files (never across external shared bundles).
                if (request.IsUnityTarget)
                {
                    var sceneLevelTypes = new HashSet<ClassIDType>
                    {
                        ClassIDType.NavMeshData,
                        ClassIDType.PrefabInstance
                    };
                    foreach (var seedFile in allSeedFilesForClosure)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        SceneGlbExporter.MaterializeSceneObjectsForFile(manager, seedFile, sceneLevelTypes, cancellationToken);
                    }
                }
                return closure;
            }

            internal PreparedScene Prepare(HeadlessSceneResolverContext resolverContext)
            {
                var seedFiles = SelectSeeds(out var extraDeps);
                var closure = Materialize(seedFiles);
                var resolvedDeps = closure.ResolvedDependencies
                    .Concat(extraDeps.Select(static f => f.fileName))
                    .Where(static d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static d => d, StringComparer.Ordinal)
                    .ToList();

                var missingDeps = closure.MissingDependencies
                    .Where(static d => !string.IsNullOrWhiteSpace(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static d => d, StringComparer.Ordinal)
                    .ToList();

                T ResolveTyped<T>((string File, long Id) selection) where T : Object
                {
                    var sf = FindFile(selection.File, selection.Id);
                    var obj = resolverContext.MaterializeFromFile(sf, selection.Id)
                        ?? throw new InvalidDataException($"Cannot resolve '{sf.fileName}' PathID {selection.Id}.");
                    return obj as T ?? throw new InvalidDataException($"'{sf.fileName}' PathID {selection.Id} is {obj.type}, expected {typeof(T).Name}.");
                }

                var clips = request.ExplicitClips.Select(ResolveTyped<AnimationClip>).ToArray();
                var materials = request.ExplicitMaterials.Select(ResolveTyped<Material>).ToArray();
                var textures = request.ExplicitTextures.Select(ResolveTyped<Texture2D>).ToArray();

                // Collect target GameObjects.
                var targetRoots = ResolveTargetGameObjects(
                    seedFiles,
                    request.ExplicitRoots,
                    request.PathIds,
                    request.NameFilters,
                    FindFile,
                    resolverContext,
                    cancellationToken);

                if (targetRoots.Count == 0)
                {
                    throw new InvalidDataException("No matching GameObjects were found in the input.");
                }

                foreach (var root in targetRoots)
                {
                    SceneGlbExporter.EnsureGameObjectComponentsLinked(root);
                }

                var roots = request.HasExplicitSelection
                    ? targetRoots.Distinct().ToList()
                    : SceneGlbExporter.GetTopLevelGameObjects(targetRoots);

                if (roots.Count == 0)
                {
                    roots = targetRoots.Distinct().ToList();
                }

                string defaultName = !string.IsNullOrWhiteSpace(request.SceneNameOverride)
                    ? request.SceneNameOverride
                    : (roots.Count == 1 && !string.IsNullOrWhiteSpace(roots[0].m_Name)
                        ? roots[0].m_Name
                        : Path.GetFileNameWithoutExtension(Path.GetFullPath(request.InputPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                if (string.IsNullOrWhiteSpace(defaultName))
                {
                    defaultName = "Scene";
                }
                string safeName = UnityProjectExporterService.SanitizeFileName(defaultName, "Scene");
                return new PreparedScene(roots, defaultName, safeName, clips, materials, textures,
                    resolvedDeps, missingDeps, closure, additiveSeedGroups);
            }
        }
    }
}
