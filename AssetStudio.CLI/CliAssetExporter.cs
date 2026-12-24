using AssetStudio.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio.CLI
{
    internal sealed class CliAssetExporter : IDisposable
    {
        private static readonly Lazy<IReadOnlyList<ClassIDType>> AllTypesLazy = new(static () =>
            Enum.GetValues<ClassIDType>()
                .Where(CliAssetCatalog.IsLazyExportableType)
                .Distinct()
                .ToArray());

        private static readonly Lazy<string> SupportedTypeListLazy = new(static () =>
            string.Join(", ", AllTypes) + ", all");

        public static IReadOnlyList<ClassIDType> AllTypes => AllTypesLazy.Value;

        public static string SupportedTypeList => SupportedTypeListLazy.Value;

        private readonly string? _assembliesDirectory;
        private readonly TextWriter _stderr;
        private readonly List<ExportDiagnostic> _diagnostics;
        private readonly HashSet<string> _missingDependencies;
        private readonly object _assemblyLoaderLock = new();
        private AssemblyLoader? _assemblyLoader;

        public CliAssetExporter(
            string? assembliesDirectory,
            TextWriter stderr,
            List<ExportDiagnostic> diagnostics,
            HashSet<string> missingDependencies)
        {
            _assembliesDirectory = assembliesDirectory;
            _stderr = stderr;
            _diagnostics = diagnostics;
            _missingDependencies = missingDependencies;
        }

        public static bool TryParseType(string raw, out ClassIDType type) =>
            Enum.TryParse(raw, ignoreCase: true, out type)
            && CliAssetCatalog.IsLazyExportableType(type)
            && string.Equals(type.ToString(), raw, StringComparison.OrdinalIgnoreCase);

        public static bool TryParseModelFormat(string raw, out ModelExportFormat format)
        {
            switch (raw.ToLowerInvariant())
            {
                case "glb":
                    format = ModelExportFormat.Glb;
                    return true;
                case "gltf":
                    format = ModelExportFormat.Gltf;
                    return true;
                case "fbx":
                    format = ModelExportFormat.Fbx;
                    return true;
                default:
                    format = default;
                    return false;
            }
        }

        public static bool ExportComputeShader(
            ComputeShader computeShader,
            string outputPath,
            ComputeShaderExportOptions? options = null,
            bool writeDisassemblyCompanion = false,
            ComputeShaderRenderer? filterRenderer = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(computeShader);
            cancellationToken.ThrowIfCancellationRequested();
            SafePathValidator.ValidateWritableOutputFilePath(outputPath);

            var parentDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var report = ComputeShaderInspector.TryInspect(computeShader);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var effectiveOptions = options ?? (filterRenderer.HasValue
                ? ComputeShaderExportOptions.Default with { PreferredRenderer = filterRenderer }
                : ComputeShaderExportOptions.Default);

            try
            {
                using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var sw = new StreamWriter(fs, utf8NoBom, 64 * 1024) { NewLine = "\n" })
                {
                    ComputeShaderExporter.WriteReconstructedComputeShader(sw, report, effectiveOptions, cancellationToken);
                }

                if (writeDisassemblyCompanion)
                {
                    string disasmPath = Path.ChangeExtension(outputPath, ".disasm.txt");
                    SafePathValidator.ValidateWritableOutputFilePath(disasmPath);
                    using var disasmFs = new FileStream(disasmPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                    using var disasmSw = new StreamWriter(disasmFs, utf8NoBom, 64 * 1024) { NewLine = "\n" };
                    ComputeShaderExporter.WriteDisassembly(disasmSw, report, filterRenderer, cancellationToken);
                }

                return true;
            }
            catch
            {
                AssetExportService.TryDeletePartialExport(outputPath);
                throw;
            }
        }

        public AssemblyLoader? GetAssemblyLoader(AssetItem item, bool dryRun)
        {
            if (dryRun || item.Type != ClassIDType.MonoBehaviour || string.IsNullOrWhiteSpace(_assembliesDirectory))
            {
                return null;
            }

            var existing = Volatile.Read(ref _assemblyLoader);
            if (existing != null)
            {
                return existing;
            }

            lock (_assemblyLoaderLock)
            {
                existing = _assemblyLoader;
                if (existing == null)
                {
                    var created = new AssemblyLoader();
                    created.Load(_assembliesDirectory);
                    Volatile.Write(ref _assemblyLoader, created);
                    return created;
                }

                return existing;
            }
        }

        public void Dispose()
        {
            AssemblyLoader? loader;
            lock (_assemblyLoaderLock)
            {
                loader = _assemblyLoader;
                _assemblyLoader = null;
            }

            loader?.Clear();
        }

        public void RecordSkipped(AssetItem item, Object? asset, Exception? resourceError = null)
        {
            if (AssetExportService.ShouldSkipConvertedAsset(item))
            {
                Add("FbxSubAsset", "This FBX sub-asset is included in the model export.");
                return;
            }

            switch (asset)
            {
                case null:
                    Add("ResolveFailed", "Asset handle could not be resolved from its serialized file.");
                    break;
                case Texture2D texture:
                {
                    var streamPath = texture.m_StreamData?.path ?? string.Empty;
                    var description = $"Texture2D '{item.Name}' ({texture.m_TextureFormat}) could not be decoded.";
                    AddStreamError(streamPath, description, "DecodeFailed");
                    break;
                }
                case Texture2DArray:
                case Cubemap:
                    Add("DecodeFailed", $"Cannot decode {item.TypeString} '{item.Name}'.");
                    break;
                case Sprite:
                    Add("UnreadableSprite", "Sprite texture could not be decoded or resolved.");
                    break;
                case Font:
                    Add("EmptyAsset", "Font has no embedded font data.");
                    break;
                case AudioClip audio:
                    AddStreamError(audio.m_Source,
                        resourceError == null
                            ? "AudioClip contains no audio payload."
                            : CliDiagnosticFormatting.FormatError(resourceError, AssetOperationStage.Read, "AudioClip payload could not be read"),
                        "EmptyAsset");
                    break;
                case VideoClip clip:
                    AddStreamError(clip.m_ExternalResources?.m_Source, "VideoClip has no embedded or streamed media data.", "MissingStreamedResource");
                    break;
                case ComputeShader:
                    Add("ComputeShaderExportSkipped", $"ComputeShader '{item.Name}' produced no exported output.");
                    break;
                case MonoBehaviour behaviour:
                {
                    bool hasAssemblies = Volatile.Read(ref _assemblyLoader) is { Loaded: true };
                    string reason = hasAssemblies
                        ? "no TypeTree in the file and its script was not found in the assemblies"
                        : "no TypeTree in the file (pass --assemblies <Managed folder>)";
                    string scriptLabel = behaviour.m_Script.TryGet(out var script) && !string.IsNullOrWhiteSpace(script.m_ClassName)
                        ? (string.IsNullOrWhiteSpace(script.m_AssemblyName) ? script.m_ClassName : $"{script.m_AssemblyName}:{script.m_ClassName}")
                        : string.Empty;
                    string missingDependency = hasAssemblies
                        ? (scriptLabel.Length > 0 ? scriptLabel : $"MonoScript for PathID {item.PathID}")
                        : "Managed assemblies (--assemblies <Managed folder>)";
                    string message = $"Skipped MonoBehaviour {item.PathID}: {reason}.";
                    Add(hasAssemblies ? "MissingTypeTree" : "MissingAssembly", message, scriptLabel, missingDependency);
                    _stderr.WriteLine(message);
                    break;
                }
                default:
                    Add("NoOutput", $"No file was exported for {item.TypeString} '{item.Name}'.");
                    break;
            }

            void AddStreamError(string? resource, string description, string emptyCode)
            {
                if (string.IsNullOrEmpty(resource))
                {
                    Add(emptyCode, description);
                }
                else
                {
                    Add("MissingStreamedResource", $"{description} Streamed resource: {resource}.", resource, resource);
                }
            }

            void Add(string code, string message, string resource = "", string? missingDependency = null)
            {
                if (!string.IsNullOrEmpty(missingDependency))
                {
                    _missingDependencies.Add(missingDependency);
                }

                _diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Skipped,
                    Code = code,
                    AssetName = item.Name,
                    AssetType = item.TypeString,
                    SourceFile = item.Handle?.SerializedFileName ?? string.Empty,
                    PathId = item.PathID,
                    FieldOrResource = resource,
                    Message = message
                });
            }
        }
    }
}
