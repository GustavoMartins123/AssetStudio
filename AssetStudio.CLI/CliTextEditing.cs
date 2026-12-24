#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliTextEditing
{
    internal const string Usage = "edit-text <input> [<path-id> | --path-id <id> | --name <text-asset-name>] <replacement-file> <new-output-directory> [--entry <serialized-entry>] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args == null || args.Length < 4)
            return CliRunner.InvalidArg(stderr, Usage);

        string? entry = null;
        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;
        long? explicitPathId = null;
        string? explicitName = null;
        string? explicitReplacement = null;
        string? explicitOutput = null;
        var positionals = new List<string>(4);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if ((arg == "--entry" || arg == "--file") && i + 1 < args.Length)
            {
                entry = args[++i];
                if (string.IsNullOrWhiteSpace(entry)) return CliRunner.InvalidArg(stderr, Usage);
            }
            else if (arg == "--path-id" && i + 1 < args.Length)
            {
                if (!long.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                    return CliRunner.InvalidArg(stderr, Usage);
                explicitPathId = parsedId;
            }
            else if (arg == "--name" && i + 1 < args.Length)
            {
                explicitName = args[++i];
                if (string.IsNullOrWhiteSpace(explicitName)) return CliRunner.InvalidArg(stderr, Usage);
            }
            else if (arg == "--replacement" && i + 1 < args.Length)
            {
                explicitReplacement = args[++i];
                if (string.IsNullOrWhiteSpace(explicitReplacement)) return CliRunner.InvalidArg(stderr, Usage);
            }
            else if ((arg == "--output" || arg == "-o") && i + 1 < args.Length)
            {
                explicitOutput = args[++i];
                if (string.IsNullOrWhiteSpace(explicitOutput)) return CliRunner.InvalidArg(stderr, Usage);
            }
            else if (arg == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, Usage);
            }
            else if (arg == "--catalog" && i + 1 < args.Length)
            {
                catalogPath = args[++i];
            }
            else if (arg == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else if (arg.StartsWith('-') && !long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return CliRunner.InvalidArg(stderr, Usage);
            }
            else
            {
                positionals.Add(arg);
            }
        }

        if (explicitPathId.HasValue && !string.IsNullOrWhiteSpace(explicitName))
            return CliRunner.InvalidArg(stderr, Usage);

        string inputPath;
        long? pathId = explicitPathId;
        string? targetName = explicitName;
        string replacementFile;
        string outputDirectory;

        int cursor = 0;
        if (cursor >= positionals.Count)
            return CliRunner.InvalidArg(stderr, Usage);
        inputPath = positionals[cursor++];

        if (!pathId.HasValue && string.IsNullOrWhiteSpace(targetName))
        {
            if (cursor >= positionals.Count
                || !long.TryParse(positionals[cursor++], NumberStyles.Integer, CultureInfo.InvariantCulture, out long posPathId))
                return CliRunner.InvalidArg(stderr, Usage);
            pathId = posPathId;
        }

        if (!string.IsNullOrWhiteSpace(explicitReplacement))
        {
            replacementFile = explicitReplacement;
        }
        else
        {
            if (cursor >= positionals.Count)
                return CliRunner.InvalidArg(stderr, Usage);
            replacementFile = positionals[cursor++];
        }

        if (!string.IsNullOrWhiteSpace(explicitOutput))
        {
            outputDirectory = explicitOutput;
        }
        else
        {
            if (cursor >= positionals.Count)
                return CliRunner.InvalidArg(stderr, Usage);
            outputDirectory = positionals[cursor++];
        }

        if (cursor != positionals.Count)
            return CliRunner.InvalidArg(stderr, Usage);

        try
        {
            token.ThrowIfCancellationRequested();
            string fullInput = Path.GetFullPath(inputPath);
            if (!File.Exists(fullInput))
                throw new FileNotFoundException($"Source file not found: '{fullInput}'.", fullInput);

            try
            {
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded(Path.GetDirectoryName(fullInput));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(
                    ex,
                    AssetOperationStage.Read,
                    "Warning: failed to load local decryption profiles/plugins"));
            }

            (long resolvedPathId, string? resolvedEntry, string? resolvedName) = ResolveTargetTextAsset(
                fullInput,
                entry,
                pathId,
                targetName,
                token);

            var result = AssetEditUseCases.EditTextAsset(
                CliEditTarget.Create(fullInput, outputDirectory, resolvedEntry, resolvedPathId, compression, catalogPath, bundleName, resolvedName),
                replacementFile,
                token);

            stdout.WriteLine($"Created {result.EditedFilePath} and its .bak backup.");
            if (!string.IsNullOrWhiteSpace(result.ReEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {result.ReEncryptedProfileId}");
            }
            if (result.CatalogUpdate is { } catalogResult)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static (long PathId, string? Entry, string? AssetName) ResolveTargetTextAsset(
        string fullInput,
        string? requestedEntry,
        long? requestedPathId,
        string? requestedName,
        CancellationToken token)
    {
        bool needsNameLookup = !string.IsNullOrWhiteSpace(requestedName);
        ContainerCapabilityProbeResult probe = EditedCopyFiles.ProbeContainer(fullInput);
        bool isBundle = EditedCopyFiles.IsBundleContainer(probe)
            || (probe.StorageKind == ContainerStorageKind.Unknown && EditedCopyFiles.ProbeIsUnityBundle(fullInput));

        if (!needsNameLookup && (!isBundle || !string.IsNullOrWhiteSpace(requestedEntry)))
        {
            return (requestedPathId!.Value, requestedEntry, null);
        }

        using UnitySplitArchive? split = UnitySplitArchive.IsFragment(fullInput)
            ? UnitySplitArchive.Open(fullInput)
            : null;
        using var manager = new AssetsManager
        {
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false,
            ReportInputFailures = false,
            LazyLoading = true
        };
        manager.LoadFiles(new string?[] { split?.LogicalPath ?? fullInput }, token);

        IEnumerable<SerializedFile> candidateFiles = manager.assetsFileList;
        if (!string.IsNullOrWhiteSpace(requestedEntry))
        {
            string trimmedEntry = requestedEntry.Trim();
            candidateFiles = candidateFiles.Where(sf =>
                string.Equals(sf.fileName, trimmedEntry, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(sf.fileName), trimmedEntry, StringComparison.OrdinalIgnoreCase));
        }

        SerializedFile[] files = candidateFiles.ToArray();
        if (needsNameLookup)
        {
            string needle = requestedName!.Trim();
            var exactMatches = new List<(SerializedFile File, long PathId, string Name)>();
            var stemMatches = new List<(SerializedFile File, long PathId, string Name)>();

            foreach (SerializedFile sf in files)
            {
                token.ThrowIfCancellationRequested();
                using var localReader = sf.reader?.Clone();
                for (int i = 0; i < sf.m_Objects.Count; i++)
                {
                    if ((i & 0x3FF) == 0)
                    {
                        token.ThrowIfCancellationRequested();
                    }

                    ObjectInfo info = sf.m_Objects[i];
                    if (ClassIDTypeHelper.FromClassId(info.classID) != ClassIDType.TextAsset)
                    {
                        continue;
                    }

                    string assetName;
                    if (sf.TryGetObject(info.m_PathID, out var loadedObj) && loadedObj is TextAsset loadedText)
                    {
                        assetName = loadedText.m_Name ?? string.Empty;
                    }
                    else if (localReader != null)
                    {
                        assetName = AssetHandle.TryReadObjectName(new ObjectReader(localReader, sf, info)) ?? string.Empty;
                    }
                    else
                    {
                        continue;
                    }

                    if (string.Equals(assetName, needle, StringComparison.OrdinalIgnoreCase))
                    {
                        exactMatches.Add((sf, info.m_PathID, assetName));
                    }
                    else if (string.Equals(Path.GetFileNameWithoutExtension(assetName), needle, StringComparison.OrdinalIgnoreCase))
                    {
                        stemMatches.Add((sf, info.m_PathID, assetName));
                    }
                }
            }

            List<(SerializedFile File, long PathId, string Name)> matches = exactMatches.Count > 0 ? exactMatches : stemMatches;
            if (matches.Count == 0)
            {
                throw new InvalidDataException($"No TextAsset named '{needle}' was found in '{Path.GetFileName(fullInput)}'.");
            }

            if (matches.Count > 1)
            {
                string candidates = string.Join(", ", matches.Select(static m => $"{m.File.fileName}#{m.PathId}"));
                throw new InvalidDataException(
                    $"Multiple TextAssets match name '{needle}' ({candidates}); specify --entry and/or --path-id to disambiguate.");
            }

            var match = matches[0];
            string? resolvedEntry = !string.IsNullOrWhiteSpace(requestedEntry)
                ? requestedEntry
                : (isBundle ? ResolveBundleDirectoryEntryPath(split?.LogicalPath ?? fullInput, match.File.fileName) : null);
            return (match.PathId, resolvedEntry, match.Name);
        }

        // Bundle input with PathID and omitted --entry: resolve unique containing SerializedFile entry.
        long targetId = requestedPathId!.Value;
        SerializedFile[] matchingFiles = files.Where(sf => sf.ObjectInfoDic.ContainsKey(targetId)).ToArray();
        if (matchingFiles.Length == 1)
        {
            return (targetId, ResolveBundleDirectoryEntryPath(split?.LogicalPath ?? fullInput, matchingFiles[0].fileName), null);
        }

        if (matchingFiles.Length > 1)
        {
            string entryNames = string.Join(", ", matchingFiles.Select(static f => f.fileName));
            throw new InvalidDataException(
                $"PathID {targetId} exists in multiple bundle entries ({entryNames}); specify --entry explicitly.");
        }

        return (targetId, requestedEntry, null);
    }

    private static string ResolveBundleDirectoryEntryPath(string containerPath, string serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return serializedFileName;
        }

        try
        {
            using var reader = new FileReader(containerPath);
            if (reader.FileType != FileType.BundleFile)
            {
                return serializedFileName;
            }

            using var bundle = new BundleFile(reader);
            if (bundle.fileList == null || bundle.fileList.Length == 0)
            {
                return serializedFileName;
            }

            StreamFile? exact = bundle.fileList.FirstOrDefault(f =>
                string.Equals(f.path, serializedFileName, StringComparison.Ordinal));
            if (exact != null)
            {
                return exact.path;
            }

            StreamFile[] byLeaf = bundle.fileList
                .Where(f => string.Equals(f.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName((f.path ?? string.Empty).Replace('\\', '/')), serializedFileName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (byLeaf.Length == 1 && !string.IsNullOrEmpty(byLeaf[0].path))
            {
                return byLeaf[0].path;
            }
        }
        catch
        {
        }

        return serializedFileName;
    }
}
