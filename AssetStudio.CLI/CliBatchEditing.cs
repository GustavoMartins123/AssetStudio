#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliBatchEditing
{
    internal const string Usage =
        "edit-batch <input> <batch-spec.json> <new-output-directory> [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    private sealed record ParsedBatchItem(
        BatchEditOperation Operation,
        string? AssetName,
        string? TypeTreeSchemaPath);

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 3)
        {
            return CliRunner.InvalidArg(stderr, Usage);
        }

        string inputArg = args[0];
        string specArg = args[1];
        string outputArg = args[2];

        var compression = UnityFsCompressionMode.Lz4HC;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 3; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--compression" && i + 1 < args.Length)
            {
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
                {
                    return CliRunner.InvalidArg(stderr, Usage);
                }
            }
            else if (arg == "--catalog" && i + 1 < args.Length)
            {
                catalogPath = args[++i];
            }
            else if (arg == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else
            {
                return CliRunner.InvalidArg(stderr, Usage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();

            string input = Path.GetFullPath(inputArg);
            string specPath = Path.GetFullPath(specArg);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputArg));

            if (!File.Exists(input))
            {
                throw new FileNotFoundException($"Input file not found: '{input}'.", input);
            }
            if (!File.Exists(specPath))
            {
                throw new FileNotFoundException($"Batch specification file not found: '{specPath}'.", specPath);
            }

            PrepareOutputDirectoryParent(output, out string parent);

            try
            {
                DecryptionHelper.LoadLocalProfilesAndPlugins(Path.GetDirectoryName(input));
            }
            catch
            {
            }

            var parsedItems = ParseBatchSpecFile(specPath);
            if (parsedItems.Count == 0)
            {
                throw new InvalidDataException("Batch specification must contain at least one operation in 'operations'.");
            }

            bool isBundle = DetectIsUnityFsBundle(input, parsedItems);

            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            BatchEditResult batchResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                var resolvedOps = ResolveExternalTypeTrees(input, parsedItems);
                token.ThrowIfCancellationRequested();

                batchResult = isBundle
                    ? BatchAssetEditor.WriteBundleBatchEditedCopy(input, resolvedOps, stagedEdited, compression)
                    : BatchAssetEditor.WriteStandaloneBatchEditedCopy(input, resolvedOps, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath,
                        stagedEdited,
                        stagedCatalog,
                        bundleNameMatch: bundleName);
                }

                token.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(output, fileName);
            string finalBackup = finalEdited + ".bak";
            string? reEncryptedProfileId = batchResult.BundleRepackResult?.ReEncryptedProfileId;

            for (int i = 0; i < batchResult.AppliedOperations.Count; i++)
            {
                var opSummary = batchResult.AppliedOperations[i];
                string? assetName = i < parsedItems.Count ? parsedItems[i].AssetName : null;
                CliModdingPhase23.TryRecordCliAssetEdit(
                    assetType: opSummary.AssetType,
                    assetName: assetName,
                    pathId: opSummary.PathId,
                    inputPath: input,
                    outputFilePath: finalEdited,
                    backupFilePath: finalBackup,
                    outputDir: output,
                    catalogUpdated: catalogResult != null,
                    reEncryptedProfileId: reEncryptedProfileId,
                    summary: string.Create(
                        CultureInfo.InvariantCulture,
                        $"[Batch {i + 1}/{batchResult.AppliedOperationCount}] {opSummary.Summary}"));
            }

            stdout.WriteLine(
                $"Applied batch edit ({batchResult.AppliedOperationCount} operation(s), {batchResult.ModifiedEntryCount} modified entry(ies)) -> {finalEdited}");
            foreach (var opSummary in batchResult.AppliedOperations)
            {
                string entryPart = string.IsNullOrWhiteSpace(opSummary.SerializedEntryName)
                    ? string.Empty
                    : $" ({opSummary.SerializedEntryName})";
                stdout.WriteLine($"  - [{opSummary.AssetType}] PathID {opSummary.PathId}{entryPart}: {opSummary.Summary}");
            }
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
            {
                stdout.WriteLine(
                    $"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Batch edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Batch edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static bool DetectIsUnityFsBundle(string inputPath, IReadOnlyList<ParsedBatchItem> items)
    {
        using (var fs = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, inputPath, out _, out var barrier);
            Stream effective = decrypted ?? fs;
            try
            {
                effective.Position = 0;
                Span<byte> prefix = stackalloc byte[8];
                int read = effective.Read(prefix);
                if (read >= 8 && prefix.SequenceEqual("UnityFS\0"u8))
                {
                    return true;
                }

                effective.Position = 0;
                using var reader = new FileReader(inputPath, effective);
                if (reader.FileType == FileType.BundleFile)
                {
                    return true;
                }
                if (reader.FileType == FileType.AssetsFile)
                {
                    return false;
                }
                if (barrier != null || reader.EncryptionBarrier != null)
                {
                    return true;
                }
            }
            finally
            {
                if (decrypted != null && !ReferenceEquals(decrypted, fs))
                {
                    decrypted.Dispose();
                }
            }
        }

        // If the file is neither plaintext SerializedFile nor decryptable with current profiles,
        // route to bundle editor when any operation explicitly names a bundle entry so the user
        // receives the bundle encryption/profile diagnostic.
        return items.Any(static i => !string.IsNullOrWhiteSpace(i.Operation.SerializedEntryName));
    }

    private static IReadOnlyList<BatchEditOperation> ResolveExternalTypeTrees(
        string stagedBackupPath,
        IReadOnlyList<ParsedBatchItem> parsedItems)
    {
        bool needsExternalSchema = parsedItems.Any(static item => !string.IsNullOrWhiteSpace(item.TypeTreeSchemaPath));
        if (!needsExternalSchema)
        {
            return parsedItems.Select(static item => item.Operation).ToArray();
        }

        var probeManagers = new Dictionary<string, AssetsManager>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var resolved = new List<BatchEditOperation>(parsedItems.Count);
            foreach (var item in parsedItems)
            {
                if (item.Operation is BatchMonoBehaviourEdit mbOp && !string.IsNullOrWhiteSpace(item.TypeTreeSchemaPath))
                {
                    string schemaPath = Path.GetFullPath(item.TypeTreeSchemaPath);
                    if (!probeManagers.TryGetValue(schemaPath, out var probeManager))
                    {
                        probeManager = new AssetsManager();
                        probeManager.LoadExternalTypeTreeSchema(schemaPath);
                        probeManager.LoadFiles(stagedBackupPath);
                        probeManagers[schemaPath] = probeManager;
                    }

                    TypeTree? externalTree = null;
                    foreach (var sf in probeManager.assetsFileList)
                    {
                        if (!string.IsNullOrWhiteSpace(mbOp.SerializedEntryName)
                            && !string.Equals(sf.fileName, mbOp.SerializedEntryName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (sf.ObjectInfoDic.TryGetValue(mbOp.PathId, out var info)
                            && info.serializedType?.m_Type is { m_Nodes.Count: > 0 } tree)
                        {
                            externalTree = tree;
                            break;
                        }
                    }

                    resolved.Add(mbOp with { ExternalTypeTree = externalTree });
                }
                else
                {
                    resolved.Add(item.Operation);
                }
            }

            return resolved;
        }
        finally
        {
            foreach (var mgr in probeManagers.Values)
            {
                mgr.Dispose();
            }
        }
    }

    private static List<ParsedBatchItem> ParseBatchSpecFile(string specPath)
    {
        string baseDir = Path.GetDirectoryName(specPath) ?? string.Empty;
        using var doc = JsonDocument.Parse(File.ReadAllText(specPath), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Batch specification root must be a JSON object.");
        }

        if (!TryGetPropertyIgnoreCase(doc.RootElement, "operations", out var opsEl)
            || opsEl.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Batch specification must contain an 'operations' JSON array.");
        }

        var items = new List<ParsedBatchItem>();
        int index = 0;
        foreach (var opEl in opsEl.EnumerateArray())
        {
            if (opEl.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"Batch operation at index {index} must be a JSON object.");
            }

            if (!TryGetPropertyIgnoreCase(opEl, "type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"Batch operation at index {index} is missing a string 'type' property.");
            }

            string opType = (typeEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            long pathId = ReadRequiredPathId(opEl, index);

            string? entry = null;
            if (TryGetPropertyIgnoreCase(opEl, "entry", out var entryEl) && entryEl.ValueKind == JsonValueKind.String)
            {
                string? rawEntry = entryEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawEntry))
                {
                    entry = rawEntry.Trim();
                }
            }

            string? assetName = null;
            if ((TryGetPropertyIgnoreCase(opEl, "assetName", out var nameEl) || TryGetPropertyIgnoreCase(opEl, "name", out nameEl))
                && nameEl.ValueKind == JsonValueKind.String)
            {
                string? rawName = nameEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawName))
                {
                    assetName = rawName.Trim();
                }
            }

            switch (opType)
            {
                case "text":
                case "textasset":
                    items.Add(new ParsedBatchItem(ParseTextOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "material":
                    items.Add(new ParsedBatchItem(ParseMaterialOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "monobehaviour":
                case "monobehavior":
                    items.Add(ParseMonoBehaviourOperation(opEl, baseDir, entry, pathId, assetName, index));
                    break;

                case "texture":
                case "texture2d":
                    items.Add(new ParsedBatchItem(ParseTextureOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "mesh":
                    items.Add(new ParsedBatchItem(ParseMeshOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "audio":
                case "audioclip":
                    items.Add(new ParsedBatchItem(ParseAudioOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "animation":
                case "animationclip":
                    items.Add(new ParsedBatchItem(ParseAnimationOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                default:
                    throw new InvalidDataException($"Unsupported batch operation type '{opType}' at index {index}.");
            }

            index++;
        }

        return items;
    }

    private static BatchTextAssetEdit ParseTextOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        bool hasFile = TryGetNonEmptyString(opEl, "file", out string? fileRel);
        bool hasText = TryGetPropertyIgnoreCase(opEl, "text", out var textEl) && textEl.ValueKind == JsonValueKind.String;

        if (hasFile && hasText)
        {
            throw new InvalidDataException($"Text operation at index {index} cannot specify both 'file' and inline 'text'.");
        }
        if (!hasFile && !hasText)
        {
            throw new InvalidDataException($"Text operation at index {index} must specify either 'file' or inline 'text'.");
        }

        byte[] payload;
        if (hasFile)
        {
            string fullPath = ResolveRelativePath(baseDir, fileRel!);
            payload = ReadBoundedPayload(fullPath);
        }
        else
        {
            payload = Encoding.UTF8.GetBytes(textEl.GetString() ?? string.Empty);
        }

        return new BatchTextAssetEdit(entry, pathId, payload);
    }

    private static BatchMaterialEdit ParseMaterialOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        MaterialEditSpec? fileSpec = null;
        if (TryGetNonEmptyString(opEl, "patchFile", out string? patchFileRel))
        {
            string patchFullPath = ResolveRelativePath(baseDir, patchFileRel!);
            fileSpec = CliModdingPhase23.ParseMaterialEditSpecFromJsonFile(patchFullPath);
        }

        MaterialEditSpec inlineSpec = ParseMaterialSpecFromJsonElement(opEl, index);
        MaterialEditSpec merged = fileSpec != null ? MergeMaterialSpecs(fileSpec, inlineSpec) : inlineSpec;
        return new BatchMaterialEdit(entry, pathId, merged);
    }

    private static ParsedBatchItem ParseMonoBehaviourOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        string? assetName,
        int index)
    {
        var patchByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var orderedPaths = new List<string>();

        void AddPatch(string fieldPath, string valueText)
        {
            string trimmed = fieldPath.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new InvalidDataException($"MonoBehaviour operation at index {index} contains an empty field path.");
            }
            if (!patchByPath.ContainsKey(trimmed))
            {
                orderedPaths.Add(trimmed);
            }
            patchByPath[trimmed] = valueText;
        }

        if (TryGetNonEmptyString(opEl, "patchFile", out string? patchFileRel))
        {
            string patchPath = ResolveRelativePath(baseDir, patchFileRel!);
            if (!File.Exists(patchPath))
            {
                throw new FileNotFoundException($"MonoBehaviour patch file not found: '{patchPath}'.", patchPath);
            }

            foreach (var patch in ParseMonoBehaviourPatchFile(patchPath, index))
            {
                AddPatch(patch.FieldPath, patch.ValueText);
            }
        }

        if (TryGetPropertyIgnoreCase(opEl, "fields", out var fieldsEl))
        {
            if (fieldsEl.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"MonoBehaviour operation at index {index} 'fields' must be a JSON object.");
            }
            foreach (var prop in fieldsEl.EnumerateObject())
            {
                AddPatch(prop.Name, ConvertJsonFieldValueToString(prop.Value, prop.Name, index));
            }
        }

        if (orderedPaths.Count == 0)
        {
            throw new InvalidDataException(
                $"MonoBehaviour operation at index {index} must specify at least one field in 'fields' or 'patchFile'.");
        }

        var patches = orderedPaths
            .Select(path => new MonoBehaviourFieldPatch(path, patchByPath[path]))
            .ToArray();

        string? typeTreePath = null;
        if (TryGetNonEmptyString(opEl, "typeTree", out string? ttRel))
        {
            typeTreePath = ResolveRelativePath(baseDir, ttRel!);
        }

        return new ParsedBatchItem(
            new BatchMonoBehaviourEdit(entry, pathId, patches),
            assetName,
            typeTreePath);
    }

    private static BatchTexture2DEdit ParseTextureOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        if (!TryGetNonEmptyString(opEl, "file", out string? fileRel))
        {
            throw new InvalidDataException($"Texture operation at index {index} is missing required 'file' property.");
        }

        bool mipmaps = ReadOptionalBool(opEl, "mipmaps", index) ?? false;
        bool? streamed = ReadOptionalBool(opEl, "streamed", index);

        string imagePath = ResolveRelativePath(baseDir, fileRel!);
        var spec = Texture2DImageLoader.LoadFromImageFile(imagePath, mipmaps, streamed);
        return new BatchTexture2DEdit(entry, pathId, spec);
    }

    private static BatchMeshEdit ParseMeshOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        if (!TryGetNonEmptyString(opEl, "file", out string? fileRel))
        {
            throw new InvalidDataException($"Mesh operation at index {index} is missing required 'file' property.");
        }

        int meshIndex = 0;
        if (TryGetPropertyIgnoreCase(opEl, "meshIndex", out var meshIdxEl) && meshIdxEl.ValueKind != JsonValueKind.Null)
        {
            if (meshIdxEl.ValueKind != JsonValueKind.Number || !meshIdxEl.TryGetInt32(out meshIndex) || meshIndex < 0)
            {
                throw new InvalidDataException($"Mesh operation at index {index} has invalid 'meshIndex'.");
            }
        }

        bool mergeMeshes = ReadOptionalBool(opEl, "mergeMeshes", index) ?? false;
        bool? streamed = ReadOptionalBool(opEl, "streamed", index);

        string glbPath = ResolveRelativePath(baseDir, fileRel!);
        var spec = GltfMeshImporter.LoadFromFile(glbPath, meshIndex, mergeMeshes, streamed);
        return new BatchMeshEdit(entry, pathId, spec);
    }

    private static BatchAudioClipEdit ParseAudioOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        if (!TryGetNonEmptyString(opEl, "file", out string? fileRel))
        {
            throw new InvalidDataException($"Audio operation at index {index} is missing required 'file' property.");
        }

        bool? streamed = ReadOptionalBool(opEl, "streamed", index);
        string audioPath = ResolveRelativePath(baseDir, fileRel!);
        byte[] audioBytes = ReadBoundedPayload(audioPath);

        bool isFsb5 = audioBytes.Length >= 4
            && audioBytes[0] == 'F'
            && audioBytes[1] == 'S'
            && audioBytes[2] == 'B'
            && audioBytes[3] == '5';

        var spec = isFsb5
            ? AudioClipReplacementSpec.FromFsb5Bytes(audioBytes, streamed)
            : AudioClipReplacementSpec.FromWavBytes(audioBytes, streamed);
        return new BatchAudioClipEdit(entry, pathId, spec);
    }

    private static BatchAnimationClipEdit ParseAnimationOperation(
        JsonElement opEl,
        string baseDir,
        string? entry,
        long pathId,
        int index)
    {
        if (!TryGetNonEmptyString(opEl, "file", out string? fileRel))
        {
            throw new InvalidDataException($"Animation operation at index {index} is missing required 'file' property.");
        }

        string animPath = ResolveRelativePath(baseDir, fileRel!);
        var spec = AnimationClipReplacementSpec.FromUnityAnimFile(animPath);
        return new BatchAnimationClipEdit(entry, pathId, spec);
    }

    private static List<MonoBehaviourFieldPatch> ParseMonoBehaviourPatchFile(string patchPath, int opIndex)
    {
        string text = File.ReadAllText(patchPath);
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"MonoBehaviour patch file '{patchPath}' must be a JSON object.");
            }

            JsonElement fieldsObj = root;
            if (TryGetPropertyIgnoreCase(root, "fields", out var nestedFields) && nestedFields.ValueKind == JsonValueKind.Object)
            {
                fieldsObj = nestedFields;
            }

            var patches = new List<MonoBehaviourFieldPatch>();
            foreach (var prop in fieldsObj.EnumerateObject())
            {
                patches.Add(new MonoBehaviourFieldPatch(
                    prop.Name.Trim(),
                    ConvertJsonFieldValueToString(prop.Value, prop.Name, opIndex)));
            }
            return patches;
        }

        var linePatches = new List<MonoBehaviourFieldPatch>();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                throw new InvalidDataException($"Invalid key=value line in MonoBehaviour patch file '{patchPath}': '{line}'.");
            }
            linePatches.Add(new MonoBehaviourFieldPatch(line[..eq].Trim(), line[(eq + 1)..]));
        }
        return linePatches;
    }

    private static string ConvertJsonFieldValueToString(JsonElement value, string fieldName, int opIndex)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => throw new InvalidDataException(
                $"MonoBehaviour operation at index {opIndex} has unsupported JSON value kind '{value.ValueKind}' for field '{fieldName}'.")
        };
    }

    private static MaterialEditSpec ParseMaterialSpecFromJsonElement(JsonElement root, int opIndex)
    {
        Dictionary<string, Color>? colors = null;
        Dictionary<string, float>? floats = null;
        Dictionary<string, int>? ints = null;
        List<MaterialTexturePatch>? textures = null;
        List<string>? removeProps = null;
        List<string>? addKeywords = null;
        List<string>? removeKeywords = null;
        (int FileId, long PathId)? shaderPPtr = null;
        int? renderQueue = null;
        bool? instancing = null;
        bool? doubleSidedGi = null;

        foreach (var prop in root.EnumerateObject())
        {
            switch (prop.Name.ToLowerInvariant())
            {
                case "colors":
                    colors = new Dictionary<string, Color>(StringComparer.Ordinal);
                    foreach (var c in prop.Value.EnumerateObject())
                    {
                        colors[c.Name] = ReadJsonColor(c.Value, c.Name, opIndex);
                    }
                    break;

                case "floats":
                    floats = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (var f in prop.Value.EnumerateObject())
                    {
                        floats[f.Name] = f.Value.GetSingle();
                    }
                    break;

                case "ints":
                    ints = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var iv in prop.Value.EnumerateObject())
                    {
                        ints[iv.Name] = iv.Value.GetInt32();
                    }
                    break;

                case "textures":
                    textures = new List<MaterialTexturePatch>();
                    foreach (var t in prop.Value.EnumerateObject())
                    {
                        var o = t.Value;
                        int? fId = TryGetPropertyIgnoreCase(o, "fileId", out var fe) && fe.ValueKind != JsonValueKind.Null ? fe.GetInt32() : null;
                        long? pId = TryGetPropertyIgnoreCase(o, "pathId", out var pe) && pe.ValueKind != JsonValueKind.Null ? ReadInt64(pe, opIndex) : null;
                        Vector2? scale = TryGetPropertyIgnoreCase(o, "scale", out var se) && se.ValueKind != JsonValueKind.Null ? ReadJsonVec2(se) : null;
                        Vector2? offset = TryGetPropertyIgnoreCase(o, "offset", out var oe) && oe.ValueKind != JsonValueKind.Null ? ReadJsonVec2(oe) : null;
                        textures.Add(new MaterialTexturePatch(t.Name, fId, pId, scale, offset));
                    }
                    break;

                case "removeproperties":
                    removeProps = prop.Value.EnumerateArray()
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;

                case "addvalidkeywords":
                    addKeywords = prop.Value.EnumerateArray()
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;

                case "removevalidkeywords":
                    removeKeywords = prop.Value.EnumerateArray()
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;

                case "shader":
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (!TryGetPropertyIgnoreCase(prop.Value, "fileId", out var sfEl)
                            || !TryGetPropertyIgnoreCase(prop.Value, "pathId", out var spEl))
                        {
                            throw new InvalidDataException($"Material operation at index {opIndex} 'shader' object must define 'fileId' and 'pathId'.");
                        }
                        shaderPPtr = (sfEl.GetInt32(), ReadInt64(spEl, opIndex));
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string raw = prop.Value.GetString() ?? string.Empty;
                        int colon = raw.IndexOf(':');
                        if (colon <= 0
                            || !int.TryParse(raw[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fId)
                            || !long.TryParse(raw[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pId))
                        {
                            throw new InvalidDataException($"Material operation at index {opIndex} has invalid shader PPtr '{raw}'.");
                        }
                        shaderPPtr = (fId, pId);
                    }
                    else
                    {
                        throw new InvalidDataException($"Material operation at index {opIndex} has invalid 'shader' property.");
                    }
                    break;

                case "customrenderqueue":
                    renderQueue = prop.Value.GetInt32();
                    break;

                case "enableinstancingvariants":
                    instancing = prop.Value.GetBoolean();
                    break;

                case "doublesidedgi":
                    doubleSidedGi = prop.Value.GetBoolean();
                    break;
            }
        }

        return new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            Ints = ints,
            Textures = textures,
            RemoveProperties = removeProps,
            ShaderPPtr = shaderPPtr,
            CustomRenderQueue = renderQueue,
            EnableInstancingVariants = instancing,
            DoubleSidedGI = doubleSidedGi,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    private static MaterialEditSpec MergeMaterialSpecs(MaterialEditSpec baseSpec, MaterialEditSpec overrides)
    {
        Dictionary<string, Color>? colors = null;
        if (baseSpec.Colors != null || overrides.Colors != null)
        {
            colors = new Dictionary<string, Color>(StringComparer.Ordinal);
            if (baseSpec.Colors != null) foreach (var kv in baseSpec.Colors) colors[kv.Key] = kv.Value;
            if (overrides.Colors != null) foreach (var kv in overrides.Colors) colors[kv.Key] = kv.Value;
        }

        Dictionary<string, float>? floats = null;
        if (baseSpec.Floats != null || overrides.Floats != null)
        {
            floats = new Dictionary<string, float>(StringComparer.Ordinal);
            if (baseSpec.Floats != null) foreach (var kv in baseSpec.Floats) floats[kv.Key] = kv.Value;
            if (overrides.Floats != null) foreach (var kv in overrides.Floats) floats[kv.Key] = kv.Value;
        }

        Dictionary<string, int>? ints = null;
        if (baseSpec.Ints != null || overrides.Ints != null)
        {
            ints = new Dictionary<string, int>(StringComparer.Ordinal);
            if (baseSpec.Ints != null) foreach (var kv in baseSpec.Ints) ints[kv.Key] = kv.Value;
            if (overrides.Ints != null) foreach (var kv in overrides.Ints) ints[kv.Key] = kv.Value;
        }

        List<MaterialTexturePatch>? textures = null;
        if (baseSpec.Textures != null || overrides.Textures != null)
        {
            textures = new List<MaterialTexturePatch>();
            var overrideNames = overrides.Textures != null
                ? new HashSet<string>(overrides.Textures.Select(static t => t.PropertyName), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            if (baseSpec.Textures != null)
            {
                foreach (var t in baseSpec.Textures)
                {
                    if (!overrideNames.Contains(t.PropertyName))
                    {
                        textures.Add(t);
                    }
                }
            }
            if (overrides.Textures != null)
            {
                textures.AddRange(overrides.Textures);
            }
        }

        List<string>? removeProps = CombineStringLists(baseSpec.RemoveProperties, overrides.RemoveProperties);
        List<string>? addKeywords = CombineStringLists(baseSpec.AddValidKeywords, overrides.AddValidKeywords);
        List<string>? removeKeywords = CombineStringLists(baseSpec.RemoveValidKeywords, overrides.RemoveValidKeywords);

        return new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            Ints = ints,
            Textures = textures,
            RemoveProperties = removeProps,
            ShaderPPtr = overrides.ShaderPPtr ?? baseSpec.ShaderPPtr,
            CustomRenderQueue = overrides.CustomRenderQueue ?? baseSpec.CustomRenderQueue,
            EnableInstancingVariants = overrides.EnableInstancingVariants ?? baseSpec.EnableInstancingVariants,
            DoubleSidedGI = overrides.DoubleSidedGI ?? baseSpec.DoubleSidedGI,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    private static List<string>? CombineStringLists(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        if (first == null && second == null) return null;
        var list = new List<string>();
        if (first != null) list.AddRange(first);
        if (second != null) list.AddRange(second);
        return list;
    }

    private static Color ReadJsonColor(JsonElement el, string propName, int opIndex)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var vals = el.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            if (vals.Length != 4)
            {
                throw new InvalidDataException($"Material operation at index {opIndex} color '{propName}' must have 4 components [r,g,b,a].");
            }
            return new Color(vals[0], vals[1], vals[2], vals[3]);
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            return new Color(
                el.GetProperty("r").GetSingle(),
                el.GetProperty("g").GetSingle(),
                el.GetProperty("b").GetSingle(),
                el.GetProperty("a").GetSingle());
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            var parts = (el.GetString() ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4
                && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
                && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
                && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b)
                && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float a))
            {
                return new Color(r, g, b, a);
            }
        }

        throw new InvalidDataException($"Material operation at index {opIndex} has invalid color value for '{propName}'.");
    }

    private static Vector2 ReadJsonVec2(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var vals = el.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            if (vals.Length != 2)
            {
                throw new InvalidDataException("Vector2 JSON array must have 2 elements.");
            }
            return new Vector2(vals[0], vals[1]);
        }
        return new Vector2(el.GetProperty("x").GetSingle(), el.GetProperty("y").GetSingle());
    }

    private static long ReadRequiredPathId(JsonElement opEl, int index)
    {
        if (!TryGetPropertyIgnoreCase(opEl, "pathId", out var pathIdEl))
        {
            throw new InvalidDataException($"Batch operation at index {index} is missing required 'pathId' property.");
        }
        return ReadInt64(pathIdEl, index);
    }

    private static long ReadInt64(JsonElement el, int index)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long numeric))
        {
            return numeric;
        }
        if (el.ValueKind == JsonValueKind.String
            && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }
        throw new InvalidDataException($"Batch operation at index {index} has invalid 64-bit integer value '{el.GetRawText()}'.");
    }

    private static bool? ReadOptionalBool(JsonElement obj, string name, int index)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        throw new InvalidDataException($"Batch operation at index {index} property '{name}' must be a boolean.");
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string name, out string? value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            string? raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                value = raw.Trim();
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ResolveRelativePath(string baseDir, string path)
    {
        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(baseDir, path));
    }

    private static byte[] ReadBoundedPayload(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Referenced batch payload file not found: '{path}'.", path);
        }

        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException($"Payload file '{Path.GetFileName(path)}' exceeds 128 MiB limit.");
        }

        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void PrepareOutputDirectoryParent(string output, out string parent)
    {
        if (Directory.Exists(output) || File.Exists(output))
        {
            throw new IOException($"Destination already exists: '{output}'.");
        }
        parent = Path.GetDirectoryName(output)
            ?? throw new DirectoryNotFoundException("Output parent directory must exist.");
        if (!Directory.Exists(parent))
        {
            throw new DirectoryNotFoundException("Output parent directory must exist.");
        }
    }

    private static void CopyExactBackup(string inputPath, string backupPath)
    {
        using var source = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB limit.");
        }
        using var copy = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(copy);
        copy.Flush(flushToDisk: true);
    }
}
