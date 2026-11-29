using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI;

public static partial class CliRunner
{
    private const string ObjectExportUsage = "export-object <input> <mipmaps|exr|tiff|atlas|raw|dump|scene-glb|merge-glb|split-glb|prefab|unitypackage> --file <serialized file> --path-id <id> --output <directory> [--assemblies <Managed folder>] [--root <file> <id>] [--clip <file> <id>] [--material <file> <id>] [--texture <file> <id>] [--dependency <serialized file>]";

    private static int RunObjectExport(string[] args, TextWriter stdout, TextWriter stderr, bool useCache, CancellationToken token)
    {
        if (args.Length < 2)
            return InvalidArg(stderr, ObjectExportUsage);
        var mode = args[1];
        bool model = ObjectExportService.IsModel(mode);
        bool hierarchy = ObjectExportService.IsHierarchy(mode);
        if (!hierarchy && mode is not ("mipmaps" or "exr" or "tiff" or "atlas" or "raw" or "dump"))
            return InvalidArg(stderr, $"Unknown export mode '{mode}'.");
        string? file = null, output = null, assemblies = null;
        long? id = null;
        var roots = new List<(string File, long Id)>();
        var clips = new List<(string File, long Id)>();
        var materials = new List<(string File, long Id)>();
        var textures = new List<(string File, long Id)>();
        var dependencies = new List<string>();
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
                case "--dependency" when hierarchy: dependencies.Add(value); break;
                case "--material" when hierarchy:
                case "--texture" when hierarchy:
                case "--root" when model:
                case "--clip" when model:
                    if (++i >= args.Length || !long.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long otherId))
                        return InvalidArg(stderr, $"Expected {option} <serialized file> <PathID>.");
                    var selections = option switch { "--root" => roots, "--clip" => clips, "--material" => materials, _ => textures };
                    selections.Add((value, otherId));
                    break;
                default:
                    return InvalidArg(stderr, $"Invalid or repeated option '{option}' for {mode}.");
            }
        }
        if (file == null || id == null || output == null)
            return InvalidArg(stderr, ObjectExportUsage);
        return ReportExport(output, stdout, stderr, () =>
        {
            using var manager = CreateHeadlessAssetsManager(useCache, args[0], stderr);
            manager.AutoLoadExternalDependencies = mode != "raw";
            LoadPath(manager, args[0]);

            SerializedFile FindFile(string name, long? pathId = null)
            {
                var matches = manager.assetsFileList.Where(f =>
                    string.Equals(f.fileName, name, StringComparison.OrdinalIgnoreCase)
                    && (!pathId.HasValue || f.ObjectInfoDic.ContainsKey(pathId.Value))).Take(2).ToArray();
                if (matches.Length != 1)
                {
                    var target = pathId.HasValue ? $"'{name}' with PathID {pathId}" : $"'{name}'";
                    throw new InvalidDataException($"Expected one serialized file matching {target}, found {(matches.Length == 0 ? "none" : "multiple")}.");
                }
                return matches[0];
            }

            ExportObjectReference Find((string File, long Id) selection) =>
                new(FindFile(selection.File, selection.Id), selection.Id);

            ObjectExportService.Export(manager, Find((file, id.Value)), mode, output, new ObjectExportOptions
            {
                Assemblies = assemblies,
                Roots = roots.Select(Find).ToArray(),
                Clips = clips.Select(Find).ToArray(),
                Materials = materials.Select(Find).ToArray(),
                Textures = textures.Select(Find).ToArray(),
                Dependencies = dependencies.Select(name => FindFile(name)).ToArray()
            }, token);
        });
    }

    private static int RunExtractBundle(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length != 3 || args[1] != "--output" || string.IsNullOrWhiteSpace(args[2]))
            return InvalidArg(stderr, "extract-bundle <input file> --output <directory>");
        return ReportExport(args[2], stdout, stderr, () => ObjectExportService.ExtractBundle(args[0], args[2], token));
    }

    private static int ReportExport(string output, TextWriter stdout, TextWriter stderr, Action export)
    {
        try
        {
            export();
            stdout.WriteLine($"Exported to {Path.GetFullPath(output)}");
            return ExitSuccess;
        }
        catch (OperationCanceledException) { return ExitCancelled; }
        catch (Exception ex)
        {
            stderr.WriteLine($"Export failed: {ex.Message}");
            return ExitRuntimeError;
        }
    }
}
