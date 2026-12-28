#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.Services.Preview;

public readonly record struct ScriptIdentity(
    string AssemblyName,
    string Namespace,
    string ClassName);

public static class ScriptDecompilerPreviewHelper
{
    public static string FormatMonoScriptFullName(MonoScript monoScript)
    {
        ArgumentNullException.ThrowIfNull(monoScript);
        var className = monoScript.m_ClassName ?? string.Empty;
        return !string.IsNullOrWhiteSpace(monoScript.m_Namespace)
            ? $"{monoScript.m_Namespace}.{className}"
            : className;
    }

    public static string FormatMonoScriptErrorFallback(MonoScript monoScript, string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(monoScript);
        return $"Assembly: {monoScript.m_AssemblyName}{Environment.NewLine}"
            + $"Namespace: {monoScript.m_Namespace}{Environment.NewLine}"
            + $"Class: {monoScript.m_ClassName}{Environment.NewLine}{Environment.NewLine}"
            + $"Decompilation error: {errorMessage}";
    }

    public static string? ResolveEffectiveScriptProjectRoot(
        ProjectAnalysisReport? analysisReport,
        string? projectContextRoot,
        string? assetsManagerProjectRoot,
        string? cacheFolder)
    {
        if (!string.IsNullOrWhiteSpace(analysisReport?.ProjectRoot)
            && Directory.Exists(analysisReport.ProjectRoot))
        {
            return analysisReport.ProjectRoot;
        }

        if (!string.IsNullOrWhiteSpace(projectContextRoot)
            && Directory.Exists(projectContextRoot))
        {
            return projectContextRoot;
        }

        if (!string.IsNullOrWhiteSpace(assetsManagerProjectRoot)
            && Directory.Exists(assetsManagerProjectRoot))
        {
            return assetsManagerProjectRoot;
        }

        return !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
            ? cacheFolder
            : null;
    }

    public static DiscoveredScriptSources DiscoverScriptSources(
        string? projectRoot,
        string? customScriptsDirectory,
        string? lastLoadedAssemblyDirectory,
        ProjectAnalysisReport? report,
        out string sourceKey)
    {
        var projectAnalysisCacheDir = !string.IsNullOrWhiteSpace(projectRoot)
            ? ProjectAnalysisService.Shared.GetProjectCacheDirectory(projectRoot)
            : null;

        sourceKey = string.Join("|",
            projectRoot ?? string.Empty,
            customScriptsDirectory ?? string.Empty,
            lastLoadedAssemblyDirectory ?? string.Empty,
            report?.GlobalMetadataPath ?? string.Empty,
            report?.GameAssemblyPath ?? string.Empty);

        return ScriptSourceDiscovery.Discover(
            projectRoot: projectRoot,
            customScriptsDirectory: customScriptsDirectory,
            knownIl2CppArtifacts: report?.Il2CppDumperArtifactPaths,
            gameAssemblyPath: report?.GameAssemblyPath,
            loadedAssemblyDirectory: lastLoadedAssemblyDirectory,
            globalMetadataPath: report?.GlobalMetadataPath,
            projectAnalysisCacheDirectory: projectAnalysisCacheDir);
    }

    public static ScriptLookupRequest BuildScriptLookupRequest(
        string? projectRoot,
        string? customScriptsDirectory,
        string? lastLoadedAssemblyDirectory,
        ProjectAnalysisReport? report,
        string? assemblyName,
        string? ns,
        string? className,
        string? assetName,
        TypeTree? fallbackTypeTree = null,
        string? fallbackTypeTreeSourceFile = null)
    {
        var projectAnalysisCacheDir = !string.IsNullOrWhiteSpace(projectRoot)
            ? ProjectAnalysisService.Shared.GetProjectCacheDirectory(projectRoot)
            : null;
        var discovered = DiscoverScriptSources(
            projectRoot,
            customScriptsDirectory,
            lastLoadedAssemblyDirectory,
            report,
            out _);

        return new ScriptLookupRequest
        {
            AssemblyName = assemblyName ?? string.Empty,
            Namespace = ns ?? string.Empty,
            ClassName = className ?? string.Empty,
            AssetName = assetName ?? string.Empty,
            ProjectRoot = projectRoot,
            CustomScriptsDirectory = customScriptsDirectory,
            ManagedDirectories = discovered.ManagedDirectories,
            DummyDllDirectories = discovered.DummyDllDirectories,
            DumpCsPath = discovered.DumpCsPath,
            ScriptJsonPath = discovered.ScriptJsonPath,
            Il2CppHeaderPath = discovered.Il2CppHeaderPath,
            GameAssemblyPath = discovered.GameAssemblyPath,
            GlobalMetadataPath = discovered.GlobalMetadataPath,
            ProjectAnalysisCacheDirectory = projectAnalysisCacheDir,
            ScriptingBackend = report?.ScriptingBackend ?? UnityScriptingBackend.Unknown,
            FallbackTypeTree = fallbackTypeTree,
            FallbackTypeTreeSourceFile = fallbackTypeTreeSourceFile
        };
    }

    public static ScriptLookupRequest BuildAssemblyEntryLookupRequest(
        AssemblyTypeEntry entry,
        DiscoveredScriptSources discovered,
        string? projectRoot,
        string? customScriptsDirectory,
        ProjectAnalysisReport? report)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(discovered);

        var managedDirs = new List<string>(discovered.ManagedDirectories);
        var dummyDirs = new List<string>(discovered.DummyDllDirectories);

        var entryDir = !string.IsNullOrWhiteSpace(entry.AssemblyPath)
            ? Path.GetDirectoryName(entry.AssemblyPath)
            : null;
        if (!string.IsNullOrWhiteSpace(entryDir) && Directory.Exists(entryDir))
        {
            if (entry.SourceKind == ScriptSourceKind.Il2CppDummyAssemblyDecompiled)
            {
                dummyDirs.Insert(0, entryDir);
            }
            else if (entry.SourceKind == ScriptSourceKind.MonoAssemblyDecompiled)
            {
                managedDirs.Insert(0, entryDir);
            }
        }

        return new ScriptLookupRequest
        {
            AssemblyName = entry.AssemblyFileName,
            Namespace = entry.Namespace,
            ClassName = entry.ClassName,
            AssetName = entry.ClassName,
            ProjectRoot = projectRoot,
            CustomScriptsDirectory = customScriptsDirectory,
            ManagedDirectories = managedDirs,
            DummyDllDirectories = dummyDirs,
            DumpCsPath = entry.SourceKind == ScriptSourceKind.Il2CppDumpCs && File.Exists(entry.AssemblyPath)
                ? entry.AssemblyPath
                : discovered.DumpCsPath,
            ScriptJsonPath = discovered.ScriptJsonPath,
            Il2CppHeaderPath = discovered.Il2CppHeaderPath,
            GameAssemblyPath = discovered.GameAssemblyPath,
            GlobalMetadataPath = entry.SourceKind == ScriptSourceKind.Il2CppGlobalMetadata && File.Exists(entry.AssemblyPath)
                ? entry.AssemblyPath
                : discovered.GlobalMetadataPath,
            ScriptingBackend = report?.ScriptingBackend ?? UnityScriptingBackend.Unknown
        };
    }

    public static ScriptIdentity ResolveScriptIdentityBackground(
        AssetsManager assetsManager,
        AssetItem assetItem,
        AssetStudio.Object? asset,
        Action<AssetItem> ensureLazyAssetReady,
        CancellationToken token)
    {
        if (asset is MonoScript directScript)
        {
            return new ScriptIdentity(
                directScript.m_AssemblyName ?? string.Empty,
                directScript.m_Namespace ?? string.Empty,
                directScript.m_ClassName ?? string.Empty);
        }

        if (asset is MonoBehaviour monoBehaviour)
        {
            var resolvedScript = TryResolveMonoScriptFromMonoBehaviourBackground(
                assetsManager,
                monoBehaviour,
                ensureLazyAssetReady,
                token);
            if (resolvedScript != null)
            {
                return new ScriptIdentity(
                    resolvedScript.m_AssemblyName ?? string.Empty,
                    resolvedScript.m_Namespace ?? string.Empty,
                    resolvedScript.m_ClassName ?? string.Empty);
            }

            var fallbackName = !string.IsNullOrWhiteSpace(assetItem.Name)
                ? assetItem.Name
                : (monoBehaviour.m_Name ?? string.Empty);
            return new ScriptIdentity(string.Empty, string.Empty, fallbackName);
        }

        return new ScriptIdentity(string.Empty, string.Empty, assetItem.Name ?? string.Empty);
    }

    public static MonoScript? TryResolveMonoScriptFromMonoBehaviourBackground(
        AssetsManager assetsManager,
        MonoBehaviour monoBehaviour,
        Action<AssetItem> ensureLazyAssetReady,
        CancellationToken token)
    {
        var pptr = monoBehaviour.m_Script;
        var sourceFile = monoBehaviour.assetsFile;
        if (pptr == null || pptr.IsNull || sourceFile == null)
        {
            return null;
        }

        var inMemory = TryFindInMemoryMonoScript(
            assetsManager,
            sourceFile,
            pptr,
            out var targetFileName,
            out var targetUniqueId);
        if (inMemory != null)
        {
            return inMemory;
        }

        if (!assetsManager.LazyLoading && pptr.TryGet(out var eagerScript) && eagerScript != null)
        {
            return eagerScript;
        }

        if (!assetsManager.LazyLoading)
        {
            return null;
        }

        string? extPath = pptr.m_FileID > 0
            && sourceFile.m_Externals != null
            && pptr.m_FileID - 1 < sourceFile.m_Externals.Count
            ? sourceFile.m_Externals[pptr.m_FileID - 1]?.pathName
            : null;
        return TryLoadLazyMonoScript(
            assetsManager,
            targetUniqueId,
            targetFileName,
            pptr.m_PathID,
            ensureLazyAssetReady,
            token,
            sourceFile.originalPath,
            extPath);
    }

    private static MonoScript? TryFindInMemoryMonoScript(
        AssetsManager assetsManager,
        SerializedFile sourceFile,
        PPtr<MonoScript> pptr,
        out string targetFileName,
        out string targetUniqueId)
    {
        AssetStudio.Object? scriptObj = null;
        targetFileName = string.Empty;
        targetUniqueId = string.Empty;

        if (pptr.m_FileID == 0)
        {
            targetFileName = sourceFile.fileName ?? string.Empty;
            targetUniqueId = AssetHandle.BuildUniqueID(sourceFile, pptr.m_PathID);
            sourceFile.TryGetObject(pptr.m_PathID, out scriptObj);
        }
        else if (pptr.m_FileID > 0 && sourceFile.m_Externals != null && pptr.m_FileID - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[pptr.m_FileID - 1];
            targetFileName = NormalizeExternalFileNameForInspector(ext?.fileName, ext?.pathName);
            if (assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile) && extFile != null)
            {
                targetFileName = extFile.fileName ?? targetFileName;
                targetUniqueId = AssetHandle.BuildUniqueID(extFile, pptr.m_PathID);
                extFile.TryGetObject(pptr.m_PathID, out scriptObj);
            }
            else if (!string.IsNullOrWhiteSpace(targetFileName))
            {
                targetUniqueId = $"{targetFileName}#{pptr.m_PathID}";
            }
        }

        return scriptObj as MonoScript;
    }

    private static MonoScript? TryLoadLazyMonoScript(
        AssetsManager assetsManager,
        string targetUniqueId,
        string targetFileName,
        long pathId,
        Action<AssetItem> ensureLazyAssetReady,
        CancellationToken token,
        string? ownerOriginalPath = null,
        string? externalPath = null)
    {
        token.ThrowIfCancellationRequested();
        AssetHandle? handle = !string.IsNullOrWhiteSpace(targetUniqueId)
            ? assetsManager.ProjectIndex.GetHandle(targetUniqueId)
            : null;
        if (handle == null && !string.IsNullOrWhiteSpace(targetFileName))
        {
            handle = assetsManager.ProjectIndex.GetHandlesForFile(targetFileName)
                .FirstOrDefault(h => h.PathID == pathId
                    && (ownerOriginalPath == null || UnityPlayerScope.MatchesReference(ownerOriginalPath, externalPath, h.OriginalPath)));
        }

        if (handle == null)
        {
            return null;
        }

        if (handle.RealObject is MonoScript cachedScript)
        {
            return cachedScript;
        }

        var tempItem = new AssetItem(handle, 0);
        ensureLazyAssetReady(tempItem);
        return tempItem.Asset as MonoScript;
    }

    public static (TypeTree? TypeTree, string? SourceFileName) TryResolveTypeTreeForScriptBackground(
        AssetsManager assetsManager,
        SQLiteProjectIndexCache sqliteCache,
        AssetItem assetItem,
        AssetStudio.Object? asset,
        string? assemblyName,
        string? ns,
        string? className,
        ProjectScanResult? scanSnapshot,
        string? cacheFolder,
        Action<AssetItem> ensureLazyAssetReady,
        CancellationToken token)
    {
        if (asset is MonoBehaviour directMb && directMb.serializedType?.m_Type?.m_Nodes is { Count: > 1 })
        {
            return (directMb.serializedType.m_Type, directMb.assetsFile?.fileName);
        }

        var loadedMatch = TryFindTypeTreeInLoadedFiles(
            assetsManager,
            assetItem,
            asset,
            assemblyName,
            ns,
            className,
            token);
        if (loadedMatch.TypeTree != null)
        {
            return loadedMatch;
        }

        return TryFindTypeTreeFromSemanticCache(
            assetsManager,
            sqliteCache,
            assetItem,
            asset,
            scanSnapshot,
            cacheFolder,
            ensureLazyAssetReady,
            token);
    }

    private static (TypeTree? TypeTree, string? SourceFileName) TryFindTypeTreeInLoadedFiles(
        AssetsManager assetsManager,
        AssetItem assetItem,
        AssetStudio.Object? asset,
        string? assemblyName,
        string? ns,
        string? className,
        CancellationToken token)
    {
        var cleanClass = className?.Trim() ?? string.Empty;
        var cleanNs = ns?.Trim() ?? string.Empty;
        var cleanAsm = NormalizeAssemblyShortName(assemblyName);

        var targetScriptPathId = asset is MonoScript msObj
            ? msObj.m_PathID
            : (assetItem.Type == ClassIDType.MonoScript ? assetItem.PathID : 0L);
        var targetScriptFile = asset?.assetsFile ?? assetItem.SourceFile;
        var targetScriptFileName = targetScriptFile?.fileName ?? assetItem.Handle?.SerializedFileName ?? string.Empty;

        var loadedFiles = assetsManager.assetsFileList.ToArray();
        for (var f = 0; f < loadedFiles.Length; f++)
        {
            token.ThrowIfCancellationRequested();
            var file = loadedFiles[f];
            if (file == null)
            {
                continue;
            }

            var matchedType = TryMatchSerializedTypeTree(file.m_Types, cleanClass, cleanNs, cleanAsm)
                ?? TryMatchSerializedTypeTree(file.m_RefTypes, cleanClass, cleanNs, cleanAsm);
            if (matchedType != null)
            {
                return (matchedType, file.fileName);
            }

            if (targetScriptPathId == 0)
            {
                continue;
            }

            var mbTypeTree = TryFindReferencingMonoBehaviourTypeTree(
                file,
                targetScriptPathId,
                targetScriptFile,
                targetScriptFileName);
            if (mbTypeTree != null)
            {
                return (mbTypeTree, file.fileName);
            }
        }

        return (null, null);
    }

    private static TypeTree? TryFindReferencingMonoBehaviourTypeTree(
        SerializedFile file,
        long targetScriptPathId,
        SerializedFile? targetScriptFile,
        string targetScriptFileName)
    {
        AssetStudio.Object[] objectsSnapshot;
        lock (file)
        {
            objectsSnapshot = file.Objects.ToArray();
        }

        for (var i = 0; i < objectsSnapshot.Length; i++)
        {
            if (objectsSnapshot[i] is not MonoBehaviour candidateMb
                || candidateMb.serializedType?.m_Type?.m_Nodes is not { Count: > 1 }
                || candidateMb.m_Script == null
                || candidateMb.m_Script.IsNull
                || candidateMb.m_Script.m_PathID != targetScriptPathId)
            {
                continue;
            }

            if (DoesPPtrTargetFile(file, candidateMb.m_Script.m_FileID, targetScriptFile, targetScriptFileName))
            {
                return candidateMb.serializedType.m_Type;
            }
        }

        return null;
    }

    private static (TypeTree? TypeTree, string? SourceFileName) TryFindTypeTreeFromSemanticCache(
        AssetsManager assetsManager,
        SQLiteProjectIndexCache sqliteCache,
        AssetItem assetItem,
        AssetStudio.Object? asset,
        ProjectScanResult? scanSnapshot,
        string? cacheFolder,
        Action<AssetItem> ensureLazyAssetReady,
        CancellationToken token)
    {
        if (!assetsManager.LazyLoading
            || assetItem.Type != ClassIDType.MonoScript
            || scanSnapshot == null
            || string.IsNullOrWhiteSpace(cacheFolder))
        {
            return (null, null);
        }

        try
        {
            var selfUid = asset?.assetsFile != null
                ? AssetHandle.BuildUniqueID(asset.assetsFile, asset.m_PathID)
                : (assetItem.Handle?.UniqueID ?? assetItem.UniqueID);
            if (string.IsNullOrWhiteSpace(selfUid))
            {
                return (null, null);
            }

            var signature = sqliteCache.GetFolderSignature(scanSnapshot);
            var usedBy = new List<AssetReferenceItem>();
            var uses = new List<AssetReferenceItem>();
            sqliteCache.LoadAssetReferencesFromSemanticCache(cacheFolder, signature, selfUid, usedBy, uses, maxPerDirection: 32);

            foreach (var refItem in usedBy)
            {
                token.ThrowIfCancellationRequested();
                if (refItem.AssetType != ClassIDType.MonoBehaviour || string.IsNullOrWhiteSpace(refItem.AssetUniqueId))
                {
                    continue;
                }

                var mbHandle = assetsManager.ProjectIndex.GetHandle(refItem.AssetUniqueId);
                if (mbHandle == null)
                {
                    continue;
                }

                if (mbHandle.RealObject is MonoBehaviour cachedMb && cachedMb.serializedType?.m_Type?.m_Nodes is { Count: > 1 })
                {
                    return (cachedMb.serializedType.m_Type, cachedMb.assetsFile?.fileName);
                }

                var tempMbItem = new AssetItem(mbHandle, 0);
                ensureLazyAssetReady(tempMbItem);
                if (tempMbItem.Asset is MonoBehaviour loadedMb && loadedMb.serializedType?.m_Type?.m_Nodes is { Count: > 1 })
                {
                    return (loadedMb.serializedType.m_Type, loadedMb.assetsFile?.fileName);
                }

                break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        return (null, null);
    }

    public static TypeTree? TryMatchSerializedTypeTree(
        IReadOnlyList<SerializedType>? types,
        string cleanClass,
        string cleanNs,
        string cleanAsm)
    {
        if (types == null || types.Count == 0 || string.IsNullOrWhiteSpace(cleanClass))
        {
            return null;
        }

        TypeTree? looseMatch = null;
        for (var i = 0; i < types.Count; i++)
        {
            var st = types[i];
            if (st?.m_Type?.m_Nodes is not { Count: > 1 } || string.IsNullOrWhiteSpace(st.m_KlassName))
            {
                continue;
            }

            if (!string.Equals(st.m_KlassName, cleanClass, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var nsMatch = string.IsNullOrEmpty(cleanNs)
                || string.Equals(st.m_NameSpace ?? string.Empty, cleanNs, StringComparison.OrdinalIgnoreCase);
            var asmMatch = string.IsNullOrEmpty(cleanAsm)
                || string.Equals(NormalizeAssemblyShortName(st.m_AsmName), cleanAsm, StringComparison.OrdinalIgnoreCase);

            if (nsMatch && asmMatch)
            {
                return st.m_Type;
            }

            if (nsMatch)
            {
                looseMatch ??= st.m_Type;
            }
        }

        return looseMatch;
    }

    public static bool DoesPPtrTargetFile(
        SerializedFile ownerFile,
        int fileId,
        SerializedFile? targetFile,
        string targetFileName)
    {
        if (fileId == 0)
        {
            return ReferenceEquals(ownerFile, targetFile)
                || (!string.IsNullOrWhiteSpace(targetFileName)
                    && string.Equals(ownerFile.fileName, targetFileName, StringComparison.OrdinalIgnoreCase));
        }

        if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
        {
            var ext = ownerFile.m_Externals[fileId - 1];
            var extName = NormalizeExternalFileNameForInspector(ext?.fileName, ext?.pathName);
            return !string.IsNullOrWhiteSpace(targetFileName)
                && string.Equals(extName, targetFileName, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string NormalizeAssemblyShortName(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return string.Empty;
        }

        var trimmed = Path.GetFileName(assemblyName.Trim());
        return trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? trimmed.Substring(0, trimmed.Length - 4)
            : trimmed;
    }

    public static string NormalizeExternalFileNameForInspector(string? fileName, string? pathName)
    {
        var candidate = !string.IsNullOrWhiteSpace(fileName) ? fileName! : (pathName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return string.Empty;
        }

        var normalized = candidate.Replace('\\', '/').TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
    }

    public static ScriptUsageLookupContext BuildScriptUsageLookupContext(
        AssetsManager assetsManager,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        SQLiteProjectIndexCache sqliteCache,
        ProjectScanResult? scanSnapshot,
        string? cacheFolder,
        bool isLazy,
        Action<AssetItem> ensureLazyAssetReady)
    {
        Action<string, List<AssetReferenceItem>, List<AssetReferenceItem>, int>? semanticLoader = null;
        if (scanSnapshot != null && !string.IsNullOrWhiteSpace(cacheFolder))
        {
            var signature = sqliteCache.GetFolderSignature(scanSnapshot);
            semanticLoader = (uid, usedByOut, usesOut, limit) =>
                sqliteCache.LoadAssetReferencesFromSemanticCache(cacheFolder, signature, uid, usedByOut, usesOut, limit);
        }

        Func<AssetHandle, MonoScript?>? lazyVerifier = null;
        if (isLazy)
        {
            lazyVerifier = handle =>
            {
                if (handle.RealObject is MonoScript cached)
                {
                    return cached;
                }

                var tempItem = new AssetItem(handle, 0);
                ensureLazyAssetReady(tempItem);
                return tempItem.Asset as MonoScript;
            };
        }

        return new ScriptUsageLookupContext
        {
            ProjectIndex = assetsManager.ProjectIndex,
            LoadedFiles = loadedFilesSnapshot,
            SemanticCacheLoader = semanticLoader,
            BoundedLazyMonoScriptLoader = lazyVerifier,
            MaxResults = 250
        };
    }

    public static GhidraExportOptions BuildGhidraExportOptions(
        string outFolder,
        GhidraExportScope scope,
        DiscoveredScriptSources discovered,
        ProjectAnalysisReport? report,
        PreviewSessionViewModel previewSession,
        bool hasSelectedScript)
    {
        var binaryName = !string.IsNullOrWhiteSpace(discovered.GameAssemblyPath)
            ? Path.GetFileName(discovered.GameAssemblyPath)
            : (report?.ScriptingBackend == UnityScriptingBackend.Mono ? "Assembly-CSharp.dll" : "GameAssembly.dll");
        var backendLabel = !string.IsNullOrWhiteSpace(previewSession.ScriptBackendBadge)
            ? previewSession.ScriptBackendBadge
            : (report?.ScriptingBackend.ToString() ?? "Unknown");

        return new GhidraExportOptions
        {
            OutputDirectory = outFolder,
            Scope = scope,
            BinaryName = binaryName,
            BackendLabel = backendLabel,
            ClassTitle = previewSession.ScriptTitle,
            SelectedClassMethods = previewSession.ScriptMethodSymbols,
            ScriptJsonPath = discovered.ScriptJsonPath,
            Il2CppHeaderPath = discovered.Il2CppHeaderPath,
            DecompiledSourceCode = hasSelectedScript ? previewSession.ScriptFullSourceCode : null,
            SuggestedSourceFileName = !string.IsNullOrWhiteSpace(previewSession.ScriptClassName)
                ? $"{AssetExportService.FixFileName(previewSession.ScriptClassName)}.cs"
                : null
        };
    }

    public static string FormatGhidraExportSuccessMessage(GhidraExportResult exportResult)
    {
        return $"{exportResult.SummaryMessage}\n\n"
            + "Generated files:\n"
            + $"• {Path.GetFileName(exportResult.GhidraScriptPath)}\n"
            + $"• {Path.GetFileName(exportResult.SymbolsJsonPath)}\n"
            + (exportResult.HeaderOutputPath != null ? $"• {Path.GetFileName(exportResult.HeaderOutputPath)}\n" : string.Empty)
            + (exportResult.SourceOutputPath != null ? $"• {Path.GetFileName(exportResult.SourceOutputPath)}\n" : string.Empty)
            + $"• {Path.GetFileName(exportResult.ReadmePath)}";
    }

    public static string ResolveDefaultCSharpProjectName(string? projectContextName, string? projectRoot)
    {
        var rawProjectName = !string.IsNullOrWhiteSpace(projectContextName)
            ? projectContextName!
            : (!string.IsNullOrWhiteSpace(projectRoot)
                ? Path.GetFileName(projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : "ExportedScripts");
        return ScriptExportPathSanitizer.SanitizeSegment(rawProjectName, "ExportedScripts");
    }

    public static CSharpProjectExportOptions BuildCSharpProjectExportOptions(
        string outFolder,
        string projectName,
        CSharpProjectExportDialogResult dialogResult,
        DiscoveredScriptSources discovered,
        string? projectRoot,
        string? customScriptsDirectory)
    {
        return new CSharpProjectExportOptions
        {
            OutputDirectory = outFolder,
            ProjectName = projectName,
            LayoutMode = dialogResult.LayoutMode,
            IncludeEngineAndThirdPartyAssemblies = dialogResult.IncludeEngineAndThirdPartyAssemblies,
            SelectedAssemblyNames = dialogResult.SelectedAssemblyNames,
            GenerateUnityMetaFiles = dialogResult.GenerateUnityMetaFiles,
            GenerateAsmdefFiles = dialogResult.GenerateAsmdefFiles,
            CopyReferenceDlls = dialogResult.CopyReferenceDlls,
            EnableConservativeDecompilerFallback = dialogResult.EnableConservativeDecompilerFallback,
            SanitizeStrippedEditorAttributes = dialogResult.SanitizeStrippedEditorAttributes,
            ManagedDirectories = discovered.ManagedDirectories,
            DummyDllDirectories = discovered.DummyDllDirectories,
            DumpCsPath = discovered.DumpCsPath,
            ScriptJsonPath = discovered.ScriptJsonPath,
            GlobalMetadataPath = discovered.GlobalMetadataPath,
            GameAssemblyPath = discovered.GameAssemblyPath,
            ProjectRoot = projectRoot,
            CustomScriptsDirectory = customScriptsDirectory
        };
    }

    public static string FormatCSharpProjectExportSuccessMessage(CSharpProjectExportResult exportResult)
    {
        var details = new StringBuilder();
        details.AppendLine(exportResult.SummaryMessage);
        details.AppendLine();
        details.AppendLine($"Mode: {exportResult.Mode}");
        details.AppendLine($"Exported Assemblies: {exportResult.GameAssembliesCount:N0}");
        details.AppendLine($"Reference DLLs: {exportResult.ReferenceAssembliesCount:N0}");
        details.AppendLine($"Types Exported: {exportResult.TotalTypesExported:N0}");
        if (exportResult.ConservativeFallbackCount > 0)
        {
            details.AppendLine($"Conservative Decompiler Fallbacks: {exportResult.ConservativeFallbackCount:N0}");
        }
        if (exportResult.SanitizedAttributeFilesCount > 0)
        {
            details.AppendLine($"Stripped Editor Attributes Sanitized: {exportResult.SanitizedAttributeFilesCount:N0} file(s)");
        }
        if (exportResult.FailedTypesCount > 0)
        {
            details.AppendLine($"Stub Fallbacks (Decompile Errors): {exportResult.FailedTypesCount:N0}");
        }
        if (exportResult.BrokenCycles.Count > 0)
        {
            details.AppendLine($"Dependency Cycles Broken: {exportResult.BrokenCycles.Count:N0}");
        }
        if (!string.IsNullOrWhiteSpace(exportResult.SolutionPath))
        {
            details.AppendLine($"Solution: {exportResult.SolutionPath}");
        }
        details.AppendLine($"Report: {exportResult.ReportPath}");
        return details.ToString().TrimEnd();
    }
}
