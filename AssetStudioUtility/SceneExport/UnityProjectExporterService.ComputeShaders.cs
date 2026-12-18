#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio;

public sealed class UnityProjectComputeShaderEntry
{
    public string Name { get; init; } = string.Empty;
    public string RelativeAssetPath { get; init; } = string.Empty;
    public string? DisassemblyRelativeAssetPath { get; init; }
    public string DeterministicGuid { get; init; } = string.Empty;
    public string RecoveryKind { get; init; } = "StructuralReconstruction";
    public bool IsIncludeOnly { get; init; }
    public List<string> Platforms { get; init; } = new();
    public int KernelCount { get; init; }
    public int UniqueVariantCount { get; init; }
    public int CounterResourceCount { get; init; }
    public int IndirectArgBufferCount { get; init; }
    public List<string> Diagnostics { get; init; } = new();
}

public sealed partial class UnityProjectExporterService
{
    private const long ComputeShaderMainObjectFileId = 7200000L;
    private const string ComputeShaderRecoveryKind = "StructuralReconstruction";

    private sealed class ExportedComputeShaderAsset
    {
        public required AssetStudio.Object SourceObject { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public string RelativeAssetPath { get; set; } = string.Empty;
        public string? DisassemblyRelativeAssetPath { get; set; }
        public bool Exported { get; set; }
        public bool IsIncludeOnly { get; set; }
        public List<string> Platforms { get; } = new();
        public int KernelCount { get; set; }
        public int UniqueVariantCount { get; set; }
        public int CounterResourceCount { get; set; }
        public int IndirectArgBufferCount { get; set; }
        public List<string> Diagnostics { get; } = new();
    }

    private static ExportedComputeShaderAsset RegisterComputeShaderAsset(AssetStudio.Object computeObj, ExportState state)
    {
        if (state.ComputeShadersByRef.TryGetValue(computeObj, out var byRef))
        {
            return byRef;
        }

        var sfName = computeObj.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, computeObj.m_PathID);
        if (computeObj.m_PathID != 0 && state.ComputeShadersByKey.TryGetValue(key, out var existing))
        {
            state.ComputeShadersByRef[computeObj] = existing;
            return existing;
        }

        var rawName = computeObj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
            ? named.m_Name
            : $"ComputeShader_{Math.Abs(computeObj.m_PathID)}";
        var safeName = state.AllocateUniqueAssetName(
            state.UsedComputeShaderFileNames,
            rawName,
            "ComputeShader",
            computeObj.m_PathID);
        var guid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShader", sfName, computeObj.m_PathID, safeName);

        var asset = new ExportedComputeShaderAsset
        {
            SourceObject = computeObj,
            SafeName = safeName,
            Guid = guid,
            RelativeAssetPath = $"Assets/ComputeShaders/{safeName}.compute"
        };

        state.ComputeShadersByRef[computeObj] = asset;
        if (computeObj.m_PathID != 0)
        {
            state.ComputeShadersByKey[key] = asset;
        }
        state.ComputeShadersToExport.Add(asset);
        return asset;
    }

    private static void DiscoverSceneLevelComputeShaders(
        IReadOnlyList<GameObject> rootGameObjects,
        ExportState state,
        CancellationToken cancellationToken)
    {
        if (!state.Options.ExportComputeShaders)
        {
            return;
        }

        var touchedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rootGameObjects.Count; i++)
        {
            if (rootGameObjects[i]?.assetsFile is { } sf)
            {
                touchedFiles.Add(sf);
            }
        }

        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            if (state.SceneNodes[i].GameObject?.assetsFile is { } sf)
            {
                touchedFiles.Add(sf);
            }
        }

        for (int i = 0; i < state.MaterialsToExport.Count; i++)
        {
            var mat = state.MaterialsToExport[i].Material;
            if (mat.assetsFile != null)
            {
                touchedFiles.Add(mat.assetsFile);
            }

            if (state.Options.NativeObjectFieldProvider != null)
            {
                var matFields = ReadNativeObjectFields(mat, state, recordDiagnostics: false, ownerGameObjectName: mat.m_Name);
                if (matFields != null && matFields.Count > 0)
                {
                    ScanDictionaryForComputeShaderPPtrs(matFields, mat.assetsFile, state, depth: 0);
                }
            }
        }

        for (int i = 0; i < state.VfxAssetsToExport.Count; i++)
        {
            var vfxObj = state.VfxAssetsToExport[i].SourceObject;
            if (vfxObj.assetsFile != null)
            {
                touchedFiles.Add(vfxObj.assetsFile);
            }

            var vfxFields = ReadNativeObjectFields(vfxObj, state, recordDiagnostics: false, ownerGameObjectName: state.VfxAssetsToExport[i].SafeName);
            if (vfxFields != null && vfxFields.Count > 0)
            {
                ScanDictionaryForComputeShaderPPtrs(vfxFields, vfxObj.assetsFile, state, depth: 0);
            }
        }

        foreach (var sf in touchedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (sf.Objects != null)
            {
                for (int i = 0; i < sf.Objects.Count; i++)
                {
                    var obj = sf.Objects[i];
                    if (obj != null && obj.type == ClassIDType.ComputeShader)
                    {
                        RegisterComputeShaderAsset(obj, state);
                    }
                }
            }

            if (sf.m_Objects != null && sf.reader != null)
            {
                var sfName = sf.fileName ?? string.Empty;
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info.classID != (int)ClassIDType.ComputeShader)
                    {
                        continue;
                    }

                    if (state.ComputeShadersByKey.ContainsKey((sfName, info.m_PathID)))
                    {
                        continue;
                    }

                    var resolved = ResolveExternalOrLocalObject(sf, 0, info.m_PathID, state);
                    if (resolved != null && resolved.type == ClassIDType.ComputeShader)
                    {
                        RegisterComputeShaderAsset(resolved, state);
                    }
                }
            }
        }
    }

    private static void ScanDictionaryForComputeShaderPPtrs(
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
            if (resolved != null && resolved.type == ClassIDType.ComputeShader)
            {
                RegisterComputeShaderAsset(resolved, state);
            }
            return;
        }

        foreach (DictionaryEntry entry in dict)
        {
            ScanValueForComputeShaderPPtrs(entry.Value, ownerFile, state, depth + 1);
        }
    }

    private static void ScanValueForComputeShaderPPtrs(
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
            ScanDictionaryForComputeShaderPPtrs(childDict, ownerFile, state, depth);
        }
        else if (value is IEnumerable enumerable && value is not string && value is not byte[])
        {
            foreach (var elem in enumerable)
            {
                ScanValueForComputeShaderPPtrs(elem, ownerFile, state, depth + 1);
            }
        }
    }

    private static void ExportComputeShaders(
        ExportState state,
        string assetsDir,
        CancellationToken cancellationToken)
    {
        if (!state.Options.ExportComputeShaders || state.ComputeShadersToExport.Count == 0)
        {
            return;
        }

        var computeDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "ComputeShaders"));
        var folderMetaPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "ComputeShaders.meta"));
        if (!File.Exists(folderMetaPath))
        {
            WriteFolderMeta(state.RootDirWithSep, folderMetaPath, "ComputeShaders");
        }

        var exportOpts = ComputeShaderExportOptions.Default;

        for (int i = 0; i < state.ComputeShadersToExport.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var csAsset = state.ComputeShadersToExport[i];
            if (csAsset.Exported)
            {
                continue;
            }

            var report = ComputeShaderInspector.TryInspect(csAsset.SourceObject);

            var computePath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(computeDir, csAsset.SafeName + ".compute"));
            using (var fs = new FileStream(computePath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize))
            using (var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" })
            {
                ComputeShaderExporter.WriteReconstructedComputeShader(sw, report, exportOpts, cancellationToken);
            }

            var computeMetaPath = EnsureConfinedPath(state.RootDirWithSep, computePath + ".meta");
            using (var metaFs = new FileStream(computeMetaPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize))
            using (var metaSw = new StreamWriter(metaFs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" })
            {
                ComputeShaderExporter.WriteComputeShaderMeta(metaSw, csAsset.Guid, report);
            }

            csAsset.RelativeAssetPath = $"Assets/ComputeShaders/{csAsset.SafeName}.compute";

            if (state.Options.IncludeComputeShaderDisassembly)
            {
                var disasmFileName = csAsset.SafeName + ".disasm.txt";
                var disasmPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(computeDir, disasmFileName));
                using (var disasmFs = new FileStream(disasmPath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize))
                using (var disasmSw = new StreamWriter(disasmFs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" })
                {
                    ComputeShaderExporter.WriteDisassembly(disasmSw, report, cancellationToken: cancellationToken);
                }

                var disasmGuid = UnityProjectGuidUtility.ComputeAssetGuid(
                    "ComputeShaderDisassembly",
                    csAsset.SourceObject.assetsFile?.fileName,
                    csAsset.SourceObject.m_PathID,
                    disasmFileName);
                var disasmMetaPath = EnsureConfinedPath(state.RootDirWithSep, disasmPath + ".meta");
                WriteComputeShaderDisassemblyMetaFile(disasmMetaPath, disasmGuid);
                csAsset.DisassemblyRelativeAssetPath = $"Assets/ComputeShaders/{disasmFileName}";
            }

            csAsset.IsIncludeOnly = report.IsIncludeOnly;
            csAsset.Platforms.Clear();
            var seenPlatforms = new HashSet<string>(StringComparer.Ordinal);
            int counterCount = 0;
            int indirectCount = 0;

            for (int v = 0; v < report.Variants.Count; v++)
            {
                var variant = report.Variants[v];
                var platformName = ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer);
                if (seenPlatforms.Add(platformName))
                {
                    csAsset.Platforms.Add(platformName);
                }

                for (int p = 0; p < variant.KernelParents.Count; p++)
                {
                    var parent = variant.KernelParents[p];
                    for (int u = 0; u < parent.UniqueVariants.Count; u++)
                    {
                        var uv = parent.UniqueVariants[u];
                        counterCount += uv.CounterResources.Count;
                        indirectCount += uv.IndirectArgumentBuffers.Count;
                    }
                }
            }

            csAsset.KernelCount = report.TotalKernelParentCount;
            csAsset.UniqueVariantCount = report.TotalUniqueVariantCount;
            csAsset.CounterResourceCount = counterCount;
            csAsset.IndirectArgBufferCount = indirectCount;

            csAsset.Diagnostics.Clear();
            CollectComputeShaderDiagnostics(report, csAsset.Diagnostics);

            if (!report.Success)
            {
                string diagMsg = csAsset.Diagnostics.Count > 0
                    ? string.Join("; ", csAsset.Diagnostics)
                    : "ComputeShader inspection failed; wrote diagnostic stub.";
                state.RecordAssetPartial(
                    "ComputeShader",
                    csAsset.SafeName,
                    csAsset.SourceObject.assetsFile?.fileName,
                    csAsset.SourceObject.m_PathID,
                    "ComputeShaderInspectionPartial",
                    csAsset.RelativeAssetPath,
                    diagMsg);
            }

            csAsset.Exported = true;
        }
    }

    private static void CollectComputeShaderDiagnostics(ComputeShaderInspectionReport report, List<string> target)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddDiag(ComputeShaderDiagnostic diag)
        {
            string formatted = string.Create(
                CultureInfo.InvariantCulture,
                $"[{diag.Severity}] {diag.Code}: {diag.Message}");
            if (seen.Add(formatted))
            {
                target.Add(formatted);
            }
        }

        for (int i = 0; i < report.Diagnostics.Count; i++)
        {
            AddDiag(report.Diagnostics[i]);
        }

        for (int v = 0; v < report.Variants.Count; v++)
        {
            var variant = report.Variants[v];
            for (int p = 0; p < variant.KernelParents.Count; p++)
            {
                var parent = variant.KernelParents[p];
                for (int u = 0; u < parent.UniqueVariants.Count; u++)
                {
                    var uv = parent.UniqueVariants[u];
                    for (int d = 0; d < uv.Diagnostics.Count; d++)
                    {
                        AddDiag(uv.Diagnostics[d]);
                    }
                }
            }
        }
    }

    private static void WriteComputeShaderDisassemblyMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid.Trim().ToLowerInvariant());
        sw.WriteLine("TextScriptImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static List<UnityProjectComputeShaderEntry> BuildComputeShaderManifestEntries(ExportState state)
    {
        if (state.ComputeShadersToExport.Count == 0)
        {
            return new List<UnityProjectComputeShaderEntry>();
        }

        return state.ComputeShadersToExport
            .Where(static c => c.Exported)
            .OrderBy(static c => c.RelativeAssetPath, StringComparer.Ordinal)
            .ThenBy(static c => c.SafeName, StringComparer.Ordinal)
            .ThenBy(static c => c.Guid, StringComparer.Ordinal)
            .Select(static c => new UnityProjectComputeShaderEntry
            {
                Name = c.SourceObject is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                    ? named.m_Name
                    : c.SafeName,
                RelativeAssetPath = c.RelativeAssetPath,
                DisassemblyRelativeAssetPath = c.DisassemblyRelativeAssetPath,
                DeterministicGuid = c.Guid,
                RecoveryKind = ComputeShaderRecoveryKind,
                IsIncludeOnly = c.IsIncludeOnly,
                Platforms = new List<string>(c.Platforms),
                KernelCount = c.KernelCount,
                UniqueVariantCount = c.UniqueVariantCount,
                CounterResourceCount = c.CounterResourceCount,
                IndirectArgBufferCount = c.IndirectArgBufferCount,
                Diagnostics = new List<string>(c.Diagnostics)
            })
            .ToList();
    }
}
