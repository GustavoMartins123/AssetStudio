using AssetStudio.Modding;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI
{
    internal sealed class CliExportSettings
    {
        public ImageFormat ImageFormat { get; init; } = ImageFormat.Png;
        public ModelExportFormat ModelFormat { get; init; } = ModelExportFormat.Glb;
        public string? AssembliesDirectory { get; init; }
        public bool DryRun { get; init; }
        public bool SuppressStdoutProgress { get; init; }
    }

    /// <summary>
    /// Export of the asset types that go beyond textures, text and OBJ meshes, using the same converters as the GUI
    /// export (AssetStudioUtility): sprites, audio, fonts, shaders, MonoBehaviour data, video, animation clips and
    /// Animator models.
    /// </summary>
    internal sealed class CliAssetExporter
    {
        public static readonly IReadOnlyList<ClassIDType> AllTypes = new[]
        {
            ClassIDType.Texture2D, ClassIDType.Texture2DArray, ClassIDType.Cubemap, ClassIDType.TextAsset, ClassIDType.Mesh,
            ClassIDType.Sprite, ClassIDType.AudioClip, ClassIDType.Font, ClassIDType.Shader,
            ClassIDType.MonoBehaviour, ClassIDType.VideoClip, ClassIDType.AnimationClip, ClassIDType.Animator,
            ClassIDType.Material, ClassIDType.Avatar, ClassIDType.AnimatorController, ClassIDType.AnimatorOverrideController
        };

        public static string SupportedTypeList { get; } = string.Join(", ", AllTypes) + ", all";

        private readonly AssetsManager _assetsManager;
        private readonly CliExportSettings _settings;
        private readonly TextWriter _stdout;
        private readonly TextWriter _stderr;
        private readonly IList<ExportDiagnostic>? _diagnostics;
        private readonly ISet<string>? _missingDependencies;
        private AssemblyLoader? _assemblyLoader;
        private Dictionary<uint, string>? _bonePathHash;
        private Dictionary<uint, string>? _morphChannelNames;

        public CliAssetExporter(
            AssetsManager assetsManager,
            CliExportSettings settings,
            TextWriter stdout,
            TextWriter stderr,
            IList<ExportDiagnostic>? diagnostics = null,
            ISet<string>? missingDependencies = null)
        {
            _assetsManager = assetsManager;
            _settings = settings;
            _stdout = stdout;
            _stderr = stderr;
            _diagnostics = diagnostics;
            _missingDependencies = missingDependencies;
        }

        private void RecordSkip(AssetHandle handle, string baseName, string code, string message, string fieldOrResource = "", string? missingDependency = null)
        {
            if (!string.IsNullOrWhiteSpace(missingDependency))
            {
                _missingDependencies?.Add(missingDependency);
            }

            _diagnostics?.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Skipped,
                Code = code,
                AssetName = baseName,
                AssetType = handle.Type.ToString(),
                SourceFile = handle.SerializedFileName ?? string.Empty,
                PathId = handle.PathID,
                FieldOrResource = fieldOrResource,
                Message = message
            });
        }

        public static bool TryParseType(string raw, out ClassIDType type)
        {
            foreach (var candidate in AllTypes)
            {
                if (string.Equals(candidate.ToString(), raw, StringComparison.OrdinalIgnoreCase))
                {
                    type = candidate;
                    return true;
                }
            }

            type = ClassIDType.UnknownType;
            return false;
        }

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
                    format = ModelExportFormat.Glb;
                    return false;
            }
        }

        /// <summary>Exports one asset of an additional type. Returns the number of files written (or planned on dry run).</summary>
        public int Export(
            AssetHandle handle,
            Object obj,
            string outputRoot,
            string baseName,
            ISet<string> reservedPaths,
            CancellationToken cancellationToken = default)
        {
            string typeFolder = handle.Type.ToString();
            bool genericName = baseName.StartsWith("Unnamed_", StringComparison.Ordinal)
                || baseName == $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";
            if (genericName && GetDisplayName(obj) is { Length: > 0 } displayName)
            {
                baseName = displayName;
            }

            string Reserve(string extension) => CliRunner.ResolveSafeOutputPath(outputRoot, typeFolder, baseName, extension, reservedPaths);

            int ExportUnityAsset(string extension, Func<string, bool> convert)
            {
                var path = Reserve(extension);
                if (_settings.DryRun) return Planned(handle, path);
                EnsureParentDirectory(path);
                var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    if (!convert(temporaryPath))
                        throw new InvalidDataException($"Could not export {handle.Type} '{baseName}'.");
                    File.Move(temporaryPath, path, overwrite: true);
                }
                finally
                {
                    TryDelete(temporaryPath);
                }
                if (!_settings.SuppressStdoutProgress)
                    _stdout.WriteLine($"Exported: {path}");
                return 1;
            }

            switch (obj)
            {
                case Material material:
                    return ExportUnityAsset(".mat", path => AssetExportHelper.ExportMaterialToFile(
                        material, baseName, Path.GetDirectoryName(path)!, path, _settings.ImageFormat));
                case Avatar avatar:
                    return ExportUnityAsset(".asset", path => AssetExportHelper.ExportAvatar(avatar, path));
                case AnimatorController controller:
                    return ExportUnityAsset(".controller", path => AssetExportHelper.ExportAnimatorController(controller, path));
                case AnimatorOverrideController overrideController:
                    return ExportUnityAsset(".overrideController", path => AssetExportHelper.ExportAnimatorOverrideController(overrideController, path));

                case Sprite sprite:
                {
                    var path = Reserve(_settings.ImageFormat.GetFileExtension());
                    if (_settings.DryRun) return Planned(handle, path);
                    using var image = sprite.GetImage();
                    if (image == null)
                    {
                        RecordSkip(handle, baseName, "UnreadableSprite", "Sprite texture could not be decoded or resolved.");
                        return 0;
                    }
                    return Write(path, stream => image.WriteToStream(stream, _settings.ImageFormat));
                }

                case AudioClip clip:
                    return ExportAudio(handle, clip, baseName, Reserve);

                case Font font:
                {
                    if (font.m_FontData == null || font.m_FontData.Length == 0)
                    {
                        RecordSkip(handle, baseName, "EmptyAsset", "Font has no embedded font data.");
                        return 0;
                    }
                    var path = Reserve(AssetExportHelper.GetFontExtension(font));
                    return _settings.DryRun ? Planned(handle, path) : WriteBytes(path, font.m_FontData);
                }

                case Shader shader:
                {
                    var path = Reserve(".shader");
                    return _settings.DryRun ? Planned(handle, path) : WriteFile(path, () => AssetExportHelper.ExportShaderToFile(shader, path));
                }

                case MonoBehaviour behaviour:
                    return ExportMonoBehaviour(handle, behaviour, baseName, Reserve, cancellationToken);

                case VideoClip video:
                {
                    if (video.m_ExternalResources.m_Size <= 0)
                    {
                        var extSrc = video.m_ExternalResources?.m_Source ?? string.Empty;
                        RecordSkip(
                            handle,
                            baseName,
                            "MissingStreamedResource",
                            string.IsNullOrEmpty(extSrc)
                                ? "VideoClip has no embedded or streamed media data."
                                : $"VideoClip external resource is empty or missing: {extSrc}",
                            fieldOrResource: extSrc,
                            missingDependency: string.IsNullOrEmpty(extSrc) ? null : extSrc);
                        return 0;
                    }
                    var path = Reserve(SafeExtension(Path.GetExtension(video.m_OriginalPath), ".mp4"));
                    if (_settings.DryRun) return Planned(handle, path);
                    return WriteFile(path, () => video.m_VideoData.WriteData(path));
                }

                case AnimationClip animationClip:
                {
                    var path = Reserve(".anim");
                    if (_settings.DryRun) return Planned(handle, path);
                    EnsureAnimationMaps();
                    if (!AssetExportHelper.ExportAnimationClipToFile(animationClip, path, _bonePathHash!, _morphChannelNames!))
                        throw new InvalidDataException($"Could not export animation '{baseName}'.");
                    if (!_settings.SuppressStdoutProgress)
                    {
                        _stdout.WriteLine($"Exported: {path}");
                    }
                    return 1;
                }

                case Animator animator:
                {
                    var path = Reserve(ModelExporter.GetModelFileExtension(_settings.ModelFormat));
                    if (_settings.DryRun) return Planned(handle, path);
                    var convert = new ModelConverter(animator, _settings.ImageFormat);
                    EnsureParentDirectory(path);
                    if (_settings.ModelFormat is ModelExportFormat.Glb or ModelExportFormat.Gltf)
                    {
                        var stats = ModelExporter.ExportGltfWithStats(
                            path,
                            convert,
                            binary: _settings.ModelFormat == ModelExportFormat.Glb,
                            skins: true,
                            animation: false,
                            blendShape: true,
                            scaleFactor: 1f);
                        if (_diagnostics != null && stats.MaterialDiagnostics.Count > 0)
                        {
                            for (int i = 0; i < stats.MaterialDiagnostics.Count; i++)
                            {
                                var matDiag = stats.MaterialDiagnostics[i];
                                if (matDiag.HasApproximations)
                                {
                                    _diagnostics.Add(matDiag.ToExportDiagnostic(handle.SerializedFileName ?? string.Empty, handle.PathID));
                                }
                            }
                        }
                    }
                    else
                    {
                        ModelExporter.ExportModel(path, convert, _settings.ModelFormat,
                            skins: true, animation: false, blendShape: true, castToBone: false,
                            boneSize: 10f, scaleFactor: 1f, versionIndex: 3, isAscii: false);
                    }
                    if (!_settings.SuppressStdoutProgress)
                    {
                        _stdout.WriteLine($"Exported: {path}");
                    }
                    return 1;
                }

                default:
                    return 0;
            }
        }

        // Shaders keep their name in the parsed form; components are named after their GameObject (or script class).
        private static string? GetDisplayName(Object obj)
        {
            switch (obj)
            {
                case Shader shader:
                    return AssetExportHelper.GetShaderName(shader);
                case MonoBehaviour behaviour:
                    if (behaviour.m_GameObject.TryGet(out var owner) && !string.IsNullOrEmpty(owner.m_Name))
                    {
                        return owner.m_Name;
                    }
                    return behaviour.m_Script.TryGet(out var script) ? script.m_ClassName : null;
                case Component component:
                    return component.m_GameObject.TryGet(out var gameObject) ? gameObject.m_Name : null;
                default:
                    return null;
            }
        }

        private int ExportAudio(AssetHandle handle, AudioClip clip, string baseName, Func<string, string> reserve)
        {
            byte[]? data;
            try
            {
                if (_settings.DryRun)
                {
                    var header = new byte[checked((int)Math.Min(28, clip.m_AudioData.Size))];
                    clip.m_AudioData.ReadSegment(0, header, 0, header.Length);
                    if (header.Length > 0)
                        return Planned(handle, reserve(AssetExportHelper.GetAudioExportExtension(clip, header, Fsb5ExportMode.Decode)));
                    data = header;
                }
                else
                    data = clip.m_AudioData.GetData();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
            {
                var resSrc = clip.m_Source ?? string.Empty;
                RecordSkip(
                    handle,
                    baseName,
                    string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                    string.IsNullOrEmpty(resSrc)
                        ? $"AudioClip payload could not be read: {ex.Message}"
                        : $"AudioClip external resource could not be loaded ({resSrc}): {ex.Message}",
                    fieldOrResource: resSrc,
                    missingDependency: string.IsNullOrEmpty(resSrc) ? null : resSrc);
                return 0;
            }
            if (data == null || data.Length == 0)
            {
                var resSrc = clip.m_Source ?? string.Empty;
                RecordSkip(
                    handle,
                    baseName,
                    string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                    string.IsNullOrEmpty(resSrc)
                        ? "AudioClip contains no audio payload."
                        : $"AudioClip external resource could not be loaded: {resSrc}",
                    fieldOrResource: resSrc,
                    missingDependency: string.IsNullOrEmpty(resSrc) ? null : resSrc);
                return 0;
            }

            var audio = AssetExportHelper.PrepareAudioExport(clip, data, Fsb5ExportMode.Decode);
            return WriteBytes(reserve(audio.Extension), audio.Data);
        }

        private int ExportMonoBehaviour(
            AssetHandle handle,
            MonoBehaviour behaviour,
            string baseName,
            Func<string, string> reserve,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_settings.DryRun)
            {
                return Planned(handle, reserve(".json"));
            }

            var loader = GetAssemblyLoader();
            var data = behaviour.ToType();
            if (data == null && loader != null)
            {
                data = behaviour.ToType(behaviour.ConvertToTypeTree(loader));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (data != null)
            {
                string path = reserve(".json");
                long maxExpansionBytes = _assetsManager.MemoryBudget?.Policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export)
                    ?? MemoryBudgetPolicy.DefaultMaxExportMemoryBytes;
                TypeTreeJsonWriter.WriteFile(path, data, cancellationToken, maxExpansionBytes);
                return ReportExport(path);
            }

            string reason = $"no TypeTree in the file{(loader == null ? " (pass --assemblies <Managed folder>)" : " and its script was not found in the assemblies")}";
            string scriptLabel = behaviour.m_Script.TryGet(out var script) && !string.IsNullOrWhiteSpace(script.m_ClassName)
                ? (string.IsNullOrWhiteSpace(script.m_AssemblyName) ? script.m_ClassName : $"{script.m_AssemblyName}:{script.m_ClassName}")
                : string.Empty;
            string missingDep = loader == null
                ? "Managed assemblies (--assemblies <Managed folder>)"
                : (!string.IsNullOrEmpty(scriptLabel) ? scriptLabel : $"MonoScript for PathID {handle.PathID}");

            RecordSkip(
                handle,
                baseName,
                loader == null ? "MissingAssembly" : "MissingTypeTree",
                $"Skipped MonoBehaviour {handle.PathID}: {reason}.",
                fieldOrResource: scriptLabel,
                missingDependency: missingDep);
            _stderr.WriteLine($"Skipped MonoBehaviour {handle.PathID}: {reason}.");
            return 0;
        }

        private AssemblyLoader? GetAssemblyLoader()
        {
            if (_assemblyLoader == null && !string.IsNullOrWhiteSpace(_settings.AssembliesDirectory))
            {
                var loader = new AssemblyLoader();
                loader.Load(_settings.AssembliesDirectory);
                _assemblyLoader = loader;
            }

            return _assemblyLoader;
        }

        // Clip curves store bone paths and blend shape names as hashes; resolve them from the loaded Transforms,
        // Avatars and Meshes the same way the GUI export does, hashing each resolved object immediately so
        // LRU cache eviction on large bundles never drops hashes or mutates an active enumeration.
        private void EnsureAnimationMaps()
        {
            if (_bonePathHash != null)
            {
                return;
            }

            var bonePathHash = new Dictionary<uint, string>();
            var morphChannelNames = new Dictionary<uint, string>();

            var handles = _assetsManager.ProjectIndex.GetHandles()
                .Where(h => h.Type is ClassIDType.Transform or ClassIDType.RectTransform or ClassIDType.Avatar or ClassIDType.Mesh)
                .ToList();
            foreach (var handle in handles)
            {
                var obj = _assetsManager.ResolveHandle(handle);
                if (obj == null)
                {
                    continue;
                }

                AssetExportHelper.CollectBonePathHash(obj, bonePathHash);
                AssetExportHelper.CollectMorphChannelNames(obj, morphChannelNames);
            }

            _bonePathHash = bonePathHash;
            _morphChannelNames = morphChannelNames;
        }

        private int Planned(AssetHandle handle, string path)
        {
            if (!_settings.SuppressStdoutProgress)
            {
                _stdout.WriteLine($"[dry-run] {handle.Type} {handle.PathID} -> {path}");
            }
            return 1;
        }

        private int WriteBytes(string path, byte[] bytes) => WriteFile(path, () => AssetExportHelper.WriteBytesExport(path, bytes));

        private int Write(string path, Action<Stream> writeStream) => WriteFile(path, () =>
        {
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            writeStream(stream);
        });

        private int WriteFile(string path, Action writeFile)
        {
            EnsureParentDirectory(path);
            try
            {
                writeFile();
            }
            catch
            {
                TryDelete(path);
                throw;
            }

            return ReportExport(path);
        }

        private int ReportExport(string path)
        {
            if (!_settings.SuppressStdoutProgress)
            {
                _stdout.WriteLine($"Exported: {path}");
            }
            return 1;
        }

        private static string SafeExtension(string? extension, string fallback)
        {
            if (string.IsNullOrEmpty(extension) || extension.Length > 8 || !extension.Skip(1).All(char.IsLetterOrDigit))
            {
                return fallback;
            }

            return extension.ToLowerInvariant();
        }

        private static void EnsureParentDirectory(string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
