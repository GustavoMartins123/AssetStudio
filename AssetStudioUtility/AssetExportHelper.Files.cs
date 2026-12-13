using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    public enum Fsb5ExportMode
    {
        PreserveEncoding,
        Decode,
        Wav
    }

    public static partial class AssetExportHelper
    {
        public static string DumpAsset(Object asset, AssemblyLoader? assemblies = null)
        {
            if (asset is MonoBehaviour behaviour && behaviour.serializedType?.m_Type == null && assemblies != null)
            {
                TypeTree? tree;
                lock (assemblies)
                    tree = behaviour.ConvertToTypeTree(assemblies);
                if (tree == null)
                    throw new InvalidDataException($"No assembly type for MonoBehaviour {asset.m_PathID}.");
                return behaviour.Dump(tree) ?? throw new InvalidDataException($"Cannot dump MonoBehaviour {asset.m_PathID}.");
            }
            return asset.Dump() ?? throw new InvalidDataException($"No TypeTree dump available for {asset.type} {asset.m_PathID}.");
        }

        public static string GetTextAssetExtension(string? name, string? container, Func<byte[]?> readData, bool restoreExtension)
        {
            if (restoreExtension)
            {
                if (!string.IsNullOrEmpty(container))
                {
                    var containerExt = Path.GetExtension(container);
                    if (!string.IsNullOrWhiteSpace(containerExt))
                    {
                        return SanitizeExtension(containerExt, ".txt");
                    }
                }

                if (readData() is { Length: > 0 } data)
                {
                    var detected = TextAssetBinaryFormatDetector.Detect(
                        data,
                        name,
                        container,
                        inspectArchiveEntries: false);
                    if (detected.IsBinaryFormat && !string.IsNullOrWhiteSpace(detected.RecommendedExtension))
                    {
                        return SanitizeExtension(detected.RecommendedExtension, ".txt");
                    }
                }

                if (!string.IsNullOrEmpty(name))
                {
                    var nameExt = Path.GetExtension(name);
                    if (!string.IsNullOrWhiteSpace(nameExt))
                    {
                        return SanitizeExtension(nameExt, ".txt");
                    }
                }
            }

            return ".txt";
        }

        public static string SanitizeExtension(string? extension, string fallback)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return fallback;
            }

            var raw = extension.Trim().TrimStart('.');
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            var builder = new StringBuilder(raw.Length);
            foreach (var character in raw)
            {
                if (character < 32 || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' or '.')
                {
                    continue;
                }

                builder.Append(character);
            }

            var sanitized = builder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return fallback;
            }

            if (sanitized.Length > 32)
            {
                sanitized = sanitized.Substring(0, 32);
            }

            return "." + sanitized;
        }

        public static string GetTextAssetBaseName(string fileName, string extension) =>
            extension.Length > 0 && fileName.Length > extension.Length && fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? fileName[..^extension.Length] : fileName;

        public static string GetFontExtension(Font font) =>
            font.m_FontData.AsSpan().StartsWith("OTTO"u8) ? ".otf" : ".ttf";

        public static string GetShaderName(Shader shader) => shader.DisplayName;

        public static string GetAudioExportExtension(AudioClip clip, byte[] header, Fsb5ExportMode mode)
        {
            if (!header.AsSpan().StartsWith("FSB5"u8))
                return new AudioClipConverter(clip).GetExtensionName();

            var codec = UnityAudioDecoder.DetectFsb5Codec(header);
            if (codec == UnityAudioCodec.None)
                throw new InvalidDataException("The FSB5 audio header has no valid codec.");
            return mode switch
            {
                Fsb5ExportMode.Wav => ".wav",
                Fsb5ExportMode.PreserveEncoding => codec == UnityAudioCodec.Vorbis ? ".ogg" : ".fsb",
                Fsb5ExportMode.Decode when IsManagedAudioCodec(codec) => ".wav",
                Fsb5ExportMode.Decode when codec == UnityAudioCodec.Vorbis => ".ogg",
                Fsb5ExportMode.Decode => throw new NotSupportedException($"No audio converter is available for FSB5 codec {codec}."),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        public static (string Extension, byte[] Data) PrepareAudioExport(AudioClip clip, byte[] data, Fsb5ExportMode mode,
            Func<AudioClip, byte[], byte[]?>? transcodeCompressedToWav = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string extension = GetAudioExportExtension(clip, data, mode);
            if (!data.AsSpan().StartsWith("FSB5"u8) || extension == ".fsb")
                return (extension, data);

            var codec = UnityAudioDecoder.DetectFsb5Codec(data);
            byte[]? converted = extension switch
            {
                ".ogg" => UnityAudioDecoder.ConvertToOgg(data, clip.m_SubsoundIndex),
                ".wav" when IsManagedAudioCodec(codec) => UnityAudioDecoder.ConvertToWav(data, clip.m_SubsoundIndex),
                ".wav" when transcodeCompressedToWav != null => transcodeCompressedToWav(clip, data),
                ".wav" => Modding.AudioExportTranscoding.ConvertCompressedClip(clip, data, cancellationToken),
                _ => throw new NotSupportedException($"No {extension} converter is available for FSB5 codec {codec}.")
            };
            return converted is { Length: > 0 } ? (extension, converted) :
                throw new InvalidDataException($"Could not convert FSB5 {codec} subsound {clip.m_SubsoundIndex}.");
        }

        private static bool IsManagedAudioCodec(UnityAudioCodec codec) =>
            codec is UnityAudioCodec.Pcm8 or UnityAudioCodec.Pcm16 or UnityAudioCodec.Pcm24 or UnityAudioCodec.Pcm32
                or UnityAudioCodec.PcmFloat or UnityAudioCodec.ImaAdpcm or UnityAudioCodec.Gcadpcm or UnityAudioCodec.Fadpcm;

        public static string SanitizeExportFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "unnamed";

            var invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);
            foreach (var character in name)
            {
                builder.Append(character < 32
                    || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                    || Array.IndexOf(invalidChars, character) >= 0
                    ? '_'
                    : character);
            }

            name = builder.ToString().Trim().TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            while (name.Contains("..", StringComparison.Ordinal))
            {
                name = name.Replace("..", "_", StringComparison.Ordinal);
            }

            name = name.Trim().TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            if (name.Length > 120)
            {
                name = name.Substring(0, 120).TrimEnd(' ', '.');
                if (string.IsNullOrWhiteSpace(name))
                {
                    return "unnamed";
                }
            }

            var dotIndex = name.IndexOf('.');
            var deviceName = (dotIndex >= 0 ? name.Substring(0, dotIndex) : name).Trim().ToUpperInvariant();
            if (deviceName is "CON" or "PRN" or "AUX" or "NUL"
                or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
                or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            {
                name = "_" + name;
                if (name.Length > 120)
                {
                    name = name.Substring(0, 120).TrimEnd(' ', '.');
                }
            }

            return name;
        }

        public static void TryDeletePartialExport(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch
            {
            }
        }

        public static string ResolveSafeExportPath(string exportRoot, string relativePath, bool validateNoSymlinkEscape = true)
        {
            return SafePathValidator.ResolveSafeOutputPath(exportRoot, relativePath, validateNoSymlinkEscape);
        }

        public static bool TryResolveSafeExportPath(
            string exportRoot,
            string? relativePath,
            out string fullPath,
            out string? error,
            bool validateNoSymlinkEscape = true)
        {
            return SafePathValidator.TryResolveSafeOutputPath(
                exportRoot,
                relativePath,
                out fullPath,
                out error,
                validateNoSymlinkEscape);
        }

        public static string ReserveSafeExportPath(
            string exportRoot,
            string relativePath,
            ISet<string> reservedPaths,
            bool checkExistingOnDisk = false,
            bool? caseSensitive = null)
        {
            return SafePathValidator.ReserveUniqueSafeOutputPath(
                exportRoot,
                relativePath,
                reservedPaths,
                checkExistingOnDisk,
                caseSensitive);
        }

        private static string PrepareSafePathUnderRoot(string exportRoot, string relativePath)
        {
            string resolvedPath = SafePathValidator.ResolveSafeOutputPath(exportRoot, relativePath, validateNoSymlinkEscape: true);
            string? parentDirectory = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(parentDirectory))
            {
                SafePathValidator.ValidateNoSymlinkEscape(exportRoot, parentDirectory, allowEqualToRoot: true);
                Directory.CreateDirectory(parentDirectory);
            }

            SafePathValidator.ValidateNoSymlinkEscape(exportRoot, resolvedPath, allowEqualToRoot: false);
            return resolvedPath;
        }

        public static void WriteBytesExport(string filePath, byte[] data)
        {
            SafePathValidator.ValidateWritableOutputFilePath(filePath);
            try
            {
                using var file = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                file.Write(data, 0, data.Length);
            }
            catch
            {
                TryDeletePartialExport(filePath);
                throw;
            }
        }

        public static string WriteBytesExportUnderRoot(string exportRoot, string relativePath, byte[] data)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            WriteBytesExport(targetPath, data);
            return targetPath;
        }

        public static void WriteTextExport(string filePath, string text)
        {
            SafePathValidator.ValidateWritableOutputFilePath(filePath);
            try
            {
                using var file = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(text);
            }
            catch
            {
                TryDeletePartialExport(filePath);
                throw;
            }
        }

        public static string WriteTextExportUnderRoot(string exportRoot, string relativePath, string text)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            WriteTextExport(targetPath, text);
            return targetPath;
        }

        public static bool ExportMeshToObj(Mesh mesh, string objPath)
        {
            SafePathValidator.ValidateWritableOutputFilePath(objPath);
            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return false;
            }

            var vertexComponentCount = mesh.m_Vertices.Length / mesh.m_VertexCount;
            if (vertexComponentCount < 3)
            {
                return false;
            }

            vertexComponentCount = Math.Min(vertexComponentCount, 4);
            var uvs = mesh.m_UV0;
            var normals = mesh.m_Normals;
            var uvComponentCount = uvs != null && uvs.Length >= mesh.m_VertexCount * 2
                ? Math.Min(uvs.Length / mesh.m_VertexCount, 4)
                : 0;
            var normalComponentCount = normals != null && normals.Length >= mesh.m_VertexCount * 3
                ? Math.Min(normals.Length / mesh.m_VertexCount, 4)
                : 0;
            var hasUvs = uvComponentCount >= 2;
            var hasNormals = normalComponentCount >= 3;

            try
            {
                using var writer = new StreamWriter(
                    objPath,
                    append: false,
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 64 * 1024);
                var groupName = FixObjGroupName(mesh.m_Name);
                writer.WriteLine("g " + groupName);

                for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                {
                    writer.WriteLine(
                        "v {0} {1} {2}",
                        CleanFloat(-mesh.m_Vertices[vertex * vertexComponentCount]),
                        CleanFloat(mesh.m_Vertices[vertex * vertexComponentCount + 1]),
                        CleanFloat(mesh.m_Vertices[vertex * vertexComponentCount + 2]));
                }

                if (hasUvs)
                {
                    for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                    {
                        writer.WriteLine(
                            "vt {0} {1}",
                            CleanFloat(uvs![vertex * uvComponentCount]),
                            CleanFloat(uvs[vertex * uvComponentCount + 1]));
                    }
                }

                if (hasNormals)
                {
                    for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                    {
                        writer.WriteLine(
                            "vn {0} {1} {2}",
                            CleanFloat(-normals![vertex * normalComponentCount]),
                            CleanFloat(normals[vertex * normalComponentCount + 1]),
                            CleanFloat(normals[vertex * normalComponentCount + 2]));
                    }
                }

                var firstIndex = 0;
                for (var subMeshIndex = 0; subMeshIndex < mesh.m_SubMeshes.Length && firstIndex < mesh.m_Indices.Count; subMeshIndex++)
                {
                    writer.WriteLine($"g {groupName}_{subMeshIndex.ToString(CultureInfo.InvariantCulture)}");
                    var requestedIndexCount = (long)mesh.m_SubMeshes[subMeshIndex].indexCount;
                    var availableIndexCount = mesh.m_Indices.Count - firstIndex;
                    var indexCount = (int)Math.Min(requestedIndexCount, availableIndexCount);
                    var faceCount = indexCount / 3;
                    for (var face = 0; face < faceCount; face++)
                    {
                        var faceStart = firstIndex + face * 3;
                        var first = mesh.m_Indices[faceStart + 2];
                        var second = mesh.m_Indices[faceStart + 1];
                        var third = mesh.m_Indices[faceStart];
                        if (first >= mesh.m_VertexCount || second >= mesh.m_VertexCount || third >= mesh.m_VertexCount)
                        {
                            continue;
                        }

                        writer.WriteLine(
                            "f {0} {1} {2}",
                            FormatObjVertexReference(first, hasUvs, hasNormals),
                            FormatObjVertexReference(second, hasUvs, hasNormals),
                            FormatObjVertexReference(third, hasUvs, hasNormals));
                    }
                    firstIndex += indexCount;
                }

                return true;
            }
            catch
            {
                TryDeletePartialExport(objPath);
                throw;
            }
        }

        private static string FormatObjVertexReference(uint zeroBasedIndex, bool hasUvs, bool hasNormals)
        {
            var index = ((ulong)zeroBasedIndex + 1UL).ToString(CultureInfo.InvariantCulture);
            if (hasUvs && hasNormals) return $"{index}/{index}/{index}";
            if (hasUvs) return $"{index}/{index}";
            if (hasNormals) return $"{index}//{index}";
            return index;
        }

        private static string FixObjGroupName(string? name)
        {
            return SanitizeExportFileName(name)
                .Replace(' ', '_')
                .Replace('\t', '_');
        }

        private static string CleanFloat(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value)
                ? "0"
                : value.ToString(CultureInfo.InvariantCulture);
        }

        public static HashSet<Texture2D> BuildKnownNormalMapLookup(IReadOnlyList<SerializedFile> filesSnapshot)
        {
            return BuildKnownNormalMapLookupForMaterials(
                filesSnapshot?.SelectMany(file => file.SnapshotObjects()).OfType<Material>() ?? Enumerable.Empty<Material>());
        }

        internal static HashSet<Texture2D> BuildKnownNormalMapLookupForMaterials(IEnumerable<Material> materials)
        {
            var result = new HashSet<Texture2D>(ReferenceEqualityComparer.Instance);
            foreach (var material in materials)
            {
                if (material.m_SavedProperties?.m_TexEnvs is not { } textures)
                {
                    continue;
                }

                foreach (var entry in textures)
                {
                    if (entry.Key != null
                        && (entry.Key.Contains("Bump", StringComparison.OrdinalIgnoreCase)
                            || entry.Key.Contains("Normal", StringComparison.OrdinalIgnoreCase))
                        && entry.Value?.m_Texture != null
                        && entry.Value.m_Texture.TryGet<Texture2D>(out var texture)
                        && texture != null)
                    {
                        result.Add(texture);
                    }
                }
            }

            return result;
        }

        public static bool ExportMeshToObjUnderRoot(Mesh mesh, string exportRoot, string relativePath, out string writtenPath)
        {
            writtenPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            return ExportMeshToObj(mesh, writtenPath);
        }

        public static bool ExportTextureToFile(Texture2D texture, string path, ImageFormat format,
            bool isKnownNormalMap, int webpQuality = 90, bool webpLossless = false)
        {
            SafePathValidator.ValidateWritableOutputFilePath(path);
            using var image = texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: isKnownNormalMap);
            if (image == null) return false;
            EnsureParentDirectory(path);
            try
            {
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                image.WriteToStream(file, format, webpQuality, webpLossless);
                return true;
            }
            catch
            {
                TryDeletePartialExport(path);
                throw;
            }
        }

        public static bool ExportTextureToFileUnderRoot(
            Texture2D texture,
            string exportRoot,
            string relativePath,
            ImageFormat format,
            bool isKnownNormalMap,
            out string writtenPath,
            int webpQuality = 90,
            bool webpLossless = false)
        {
            writtenPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            return ExportTextureToFile(texture, writtenPath, format, isKnownNormalMap, webpQuality, webpLossless);
        }

        public static int ExportTextureSlices(Texture2DArrayConverter converter, string name, ImageFormat format,
            Func<string, string?> reservePath, int webpQuality = 90, bool webpLossless = false,
            bool dryRun = false, Action<string>? fileExported = null, CancellationToken cancellationToken = default)
        {
            int exported = 0;
            for (int slice = 0; slice < converter.SliceCount; slice++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var image = dryRun ? null : converter.ConvertSliceToImage(slice, flip: true);
                if (!dryRun && image == null) throw new InvalidDataException($"Could not decode '{name}' slice {slice}.");
                string? path = reservePath(converter.GetSliceName(name, slice));
                if (path == null) continue;
                if (!dryRun)
                {
                    SafePathValidator.ValidateWritableOutputFilePath(path);
                    try
                    {
                        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                        image!.WriteToStream(file, format, webpQuality, webpLossless);
                    }
                    catch
                    {
                        TryDeletePartialExport(path);
                        throw;
                    }
                }
                fileExported?.Invoke(path);
                exported++;
            }
            return exported;
        }

        public static void ExportShaderToFile(Shader shader, string path) =>
            ExportShaderToFile(shader, path, CancellationToken.None);

        public static void ExportShaderToFile(Shader shader, string path, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(shader);
            SafePathValidator.ValidateWritableOutputFilePath(path);
            EnsureParentDirectory(path);
            try
            {
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(
                    file,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 64 * 1024);
                shader.Convert(writer, cancellationToken);
            }
            catch
            {
                TryDeletePartialExport(path);
                throw;
            }
        }

        public static string ExportShaderToFileUnderRoot(Shader shader, string exportRoot, string relativePath) =>
            ExportShaderToFileUnderRoot(shader, exportRoot, relativePath, CancellationToken.None);

        public static string ExportShaderToFileUnderRoot(
            Shader shader,
            string exportRoot,
            string relativePath,
            CancellationToken cancellationToken)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            ExportShaderToFile(shader, targetPath, cancellationToken);
            return targetPath;
        }
    }
}
