using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI;

public static partial class CliRunner
{
    private const string ObjectExportUsage = "export-object <input> <mipmaps|exr|tiff|atlas|raw|dump|scene-glb|merge-glb|split-glb|prefab|unitypackage> --file <serialized file> --path-id <id> --output <directory> [--assemblies <Managed folder>] [--root <file> <id>] [--clip <file> <id>]";

    private readonly record struct ObjectSelection(string File, long Id)
    {
        public AssetHandle Find(AssetsManager manager)
        {
            var file = File;
            long id = Id;
            var matches = manager.ProjectIndex.GetHandles().Where(h => h.PathID == id
                && string.Equals(h.SerializedFileName, file, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Expected one object for '{file}' and PathID {id}, found {(matches.Length == 0 ? "none" : "multiple")}. Specify the input file or bundle.");
            return matches[0];
        }
    }

    private static int RunObjectExport(string[] args, TextWriter stdout, TextWriter stderr, bool useCache, CancellationToken token)
    {
        if (args.Length < 2)
            return InvalidArg(stderr, ObjectExportUsage);
        var mode = args[1];
        bool model = mode is "merge-glb" or "split-glb";
        if (!model && mode is not ("mipmaps" or "exr" or "tiff" or "atlas" or "raw" or "dump" or "scene-glb" or "prefab" or "unitypackage"))
            return InvalidArg(stderr, $"Unknown export mode '{mode}'.");
        string? file = null, output = null, assemblies = null;
        long? id = null;
        var roots = new List<ObjectSelection>();
        var clips = new List<ObjectSelection>();
        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (!TryReadOptionValue(args, ref i, option, stderr, out var value) || string.IsNullOrWhiteSpace(value))
                return InvalidArg(stderr, $"Expected a value for {option}.");
            switch (option)
            {
                case "--file" when file == null: file = value; break;
                case "--output" when output == null: output = value; break;
                case "--assemblies" when mode == "dump" && assemblies == null: assemblies = value; break;
                case "--path-id" when id == null && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId):
                    id = pathId;
                    break;
                case "--root" when model:
                case "--clip" when model:
                    if (++i >= args.Length || !long.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long otherId))
                        return InvalidArg(stderr, $"Expected {option} <serialized file> <PathID>.");
                    (option == "--root" ? roots : clips).Add(new(value, otherId));
                    break;
                default:
                    return InvalidArg(stderr, $"Invalid or repeated option '{option}' for {mode}.");
            }
        }
        if (file == null || id == null || output == null)
            return InvalidArg(stderr, ObjectExportUsage);
        return RunDirectoryExport(output, stdout, stderr, token, directory =>
        {
            using var manager = CreateHeadlessAssetsManager(useCache, args[0], stderr);
            manager.AutoLoadExternalDependencies = mode != "raw";
            LoadPath(manager, args[0]);
            var selected = new ObjectSelection(file, id.Value);
            var handle = selected.Find(manager);
            if (mode == "raw")
            {
                var source = handle.SourceFile ?? throw new InvalidDataException("Serialized file is unavailable.");
                using var stream = File.Create(Path.Combine(directory, "object.bin"));
                source.WriteRawObject(source.ObjectInfoDic[handle.PathID], stream, token);
                return;
            }
            var asset = manager.ResolveHandle(handle) ?? throw new InvalidDataException($"Cannot read {handle.Type} {handle.PathID}.");
            token.ThrowIfCancellationRequested();
            switch (mode)
            {
                case "dump":
                    AssemblyLoader? loader = null;
                    if (assemblies != null)
                    {
                        if (!Directory.Exists(assemblies)) throw new DirectoryNotFoundException(assemblies);
                        loader = new AssemblyLoader();
                        loader.Load(assemblies);
                    }
                    AssetExportHelper.WriteTextExport(Path.Combine(directory, "object.txt"), AssetExportHelper.DumpAsset(asset, loader));
                    break;
                case "mipmaps" when asset is Texture2D texture:
                    var chain = TextureMipmapService.ExportMipChain(texture, directory, ct: token);
                    int levels = texture.m_MipCount > 0 ? texture.m_MipCount : chain.TotalMipLevels;
                    if (chain.ExportedMipLevels == 0 || chain.ExportedMipLevels != levels)
                        throw new InvalidDataException($"Exported {chain.ExportedMipLevels} of {levels} mip levels.");
                    break;
                case "exr" or "tiff" when asset is Texture2D hdr:
                    if (!HdrTextureExporter.IsHdrFormat(hdr.m_TextureFormat))
                        throw new InvalidDataException($"Expected an HDR texture, found {hdr.m_TextureFormat}.");
                    var result = mode == "exr"
                        ? HdrTextureExporter.ExportTextureToExr(hdr, Path.Combine(directory, "texture.exr"), ExrPixelFormat.Float32)
                        : HdrTextureExporter.ExportTextureToFloat32Tiff(hdr, Path.Combine(directory, "texture.tiff"));
                    if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
                    if (result.Metadata?.PreservedTrueFloatRange != true)
                        throw new InvalidDataException($"The decoder cannot preserve HDR values for {hdr.m_TextureFormat}.");
                    break;
                case "atlas" when asset is SpriteAtlas atlas:
                    var sprites = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, directory, ct: token);
                    if (sprites.FailedImages != 0 || sprites.TotalSprites != sprites.Manifest.PackedSpriteCount)
                        throw new InvalidDataException($"Exported {sprites.ExportedImages} of {sprites.Manifest.PackedSpriteCount} packed sprites.");
                    break;
                case "scene-glb" or "merge-glb" or "split-glb" or "prefab" or "unitypackage" when asset is GameObject root:
                    ExportHierarchy(manager, root, roots, clips, mode, directory, token);
                    break;
                default:
                    throw new InvalidDataException($"Cannot export {handle.Type} as {mode}.");
            }
        });
    }

    private static int RunExtractBundle(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length != 3 || args[1] != "--output" || string.IsNullOrWhiteSpace(args[2]))
            return InvalidArg(stderr, "extract-bundle <input file> --output <directory>");
        return RunDirectoryExport(args[2], stdout, stderr, token, directory =>
        {
            if (BundleExtractor.ExtractSingleFile(args[0], directory, requireAllEntries: true, cancellationToken: token) == 0)
                throw new InvalidDataException("No bundle entries were extracted.");
        });
    }

    private static int RunDirectoryExport(string output, TextWriter stdout, TextWriter stderr, CancellationToken token, Action<string> export)
    {
        string? staging = null;
        try
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (File.Exists(destination))
                throw new IOException($"Output is a file: {destination}");
            var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Output needs a parent directory.");
            staging = Path.Combine(parent, ".assetstudio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            export(staging);
            token.ThrowIfCancellationRequested();
            PublishDirectory(staging, destination);
            stdout.WriteLine($"Exported to {destination}");
            return ExitSuccess;
        }
        catch (OperationCanceledException) { return ExitCancelled; }
        catch (Exception ex)
        {
            stderr.WriteLine($"Export failed: {ex.Message}");
            return ExitRuntimeError;
        }
        finally
        {
            if (staging != null && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void PublishDirectory(string staging, string destination)
    {
        if (!Directory.Exists(destination))
        {
            Directory.Move(staging, destination);
            return;
        }
        var moved = new Stack<(string Source, string Target, bool Directory)>();
        try
        {
            foreach (var entry in new DirectoryInfo(staging).GetFileSystemInfos())
            {
                var target = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo) Directory.Move(entry.FullName, target);
                else File.Move(entry.FullName, target);
                moved.Push((entry.FullName, target, entry is DirectoryInfo));
            }
        }
        catch
        {
            foreach (var entry in moved)
            {
                if (entry.Directory) Directory.Move(entry.Target, entry.Source);
                else File.Move(entry.Target, entry.Source);
            }
            throw;
        }
    }
}
