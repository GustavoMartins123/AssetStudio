using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI;

public static partial class CliRunner
{
    private static void ExportHierarchy(AssetsManager manager, GameObject primary,
        IReadOnlyList<ObjectSelection> otherRoots, IReadOnlyList<ObjectSelection> selectedClips,
        string mode, string directory, CancellationToken token)
    {
        T Resolve<T>(ObjectSelection selection) where T : Object =>
            manager.ResolveHandle(selection.Find(manager)) as T
                ?? throw new InvalidDataException($"'{selection.File}' PathID {selection.Id} is not a {typeof(T).Name}.");

        using var suspension = manager.LruCache.SuspendEviction();
        var roots = new List<GameObject> { primary };
        roots.AddRange(otherRoots.Select(Resolve<GameObject>));
        var clips = selectedClips.Select(Resolve<AnimationClip>).ToArray();
        if (roots.Distinct().Count() != roots.Count || clips.Distinct().Count() != clips.Length)
            throw new InvalidDataException("The selection contains a duplicate root or clip.");

        bool prefab = mode is "prefab" or "unitypackage";
        var files = roots.Select(r => r.assetsFile).Concat(clips.Select(c => c.assetsFile)).Distinct().ToList();
        var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(manager, files, cancellationToken: token);
        var types = SceneGlbExporter.GetRequiredSceneObjectTypes(clips.Length > 0, true, prefab);
        types.Add(ClassIDType.Texture2D);
        foreach (var file in closure.AllLoadedFiles)
            SceneGlbExporter.MaterializeSceneObjectsForFile(manager, file, types, token);
        foreach (var root in roots)
            SceneGlbExporter.EnsureGameObjectComponentsLinked(root);

        roots = SceneGlbExporter.GetTopLevelGameObjects(roots);
        if (roots.Count == 0) throw new InvalidDataException("No root in the selected hierarchy.");

        if (mode == "scene-glb")
        {
            var result = new SceneGlbExporter().ExportScene(roots, new SceneGlbExportOptions
            {
                OutputPath = Path.Combine(directory, "scene.glb"),
                RelativeManifestPaths = true,
                SceneName = primary.m_Name,
                IncludeInactive = true,
                SceneSerializedFiles = closure.AllLoadedFiles,
                ResolvedDependencies = closure.ResolvedDependencies,
                MissingDependencies = closure.MissingDependencies
            }, cancellationToken: token);
            if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
            return;
        }
        if (prefab)
        {
            var result = new UnityProjectExporterService().ExportPrefabToUnityProject(primary, new UnityProjectExportOptions
            {
                OutputDirectory = directory,
                RelativeManifestPaths = true,
                SceneName = primary.m_Name,
                UnityVersion = primary.assetsFile.unityVersion,
                ResolvedDependencies = closure.ResolvedDependencies,
                MissingDependencies = closure.MissingDependencies,
                AlsoBuildUnityPackage = mode == "unitypackage",
                UnityPackageOutputPath = Path.Combine(directory, "prefab.unitypackage")
            }, cancellationToken: token);
            if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
            return;
        }

        void WriteGlb(string name, ModelConverter model)
        {
            token.ThrowIfCancellationRequested();
            ModelExporter.ExportModel(Path.Combine(directory, name), model, ModelExportFormat.Glb,
                skins: true, animation: clips.Length > 0, blendShape: true, castToBone: false,
                boneSize: 10f, scaleFactor: 1f, versionIndex: 3, isAscii: false);
        }
        if (mode == "merge-glb")
            WriteGlb("merged.glb", new ModelConverter(primary.m_Name, roots, ImageFormat.Png, clips));
        else
            for (int i = 0; i < roots.Count; i++)
            {
                var name = AssetExportHelper.SanitizeExportFileName(roots[i].m_Name);
                WriteGlb($"{i + 1}-{name}.glb", new ModelConverter(roots[i], ImageFormat.Png, clips));
            }
    }
}
