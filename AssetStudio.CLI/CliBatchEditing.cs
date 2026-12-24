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
        "edit-batch <input> <batch-spec.json> <new-output-directory> [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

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

        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 3; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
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

            EditedCopyFiles.PrepareNewOutputDirectory(output);

            var parsedItems = ParseBatchSpecFile(specPath, input);
            if (parsedItems.Count == 0)
            {
                throw new InvalidDataException("Batch specification must contain at least one operation in 'operations'.");
            }

            try
            {
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded(Path.GetDirectoryName(input));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(
                    ex,
                    AssetOperationStage.Read,
                    "Warning: failed to load local decryption profiles/plugins"));
            }

            bool isBundle = DetectIsUnityBundle(input, parsedItems);
            var resolvedOps = ResolveExternalTypeTrees(input, parsedItems);
            token.ThrowIfCancellationRequested();

            var result = AssetEditUseCases.EditBatch(
                new EditedCopyTarget
                {
                    SourceFilePath = input,
                    ExactOutputDirectory = output,
                    TreatAsBundle = isBundle,
                    Compression = compression,
                    CatalogPath = catalogPath,
                    CatalogBundleName = bundleName,
                    AlwaysUpdateCatalog = true
                },
                resolvedOps,
                parsedItems.Select(static item => item.AssetName).ToArray(),
                token);
            var batchResult = result.Batch;

            stdout.WriteLine(
                $"Applied batch edit ({batchResult.AppliedOperationCount} operation(s), {batchResult.ModifiedEntryCount} modified entry(ies)) -> {result.EditedFilePath}");
            foreach (var opSummary in batchResult.AppliedOperations)
            {
                string entryPart = string.IsNullOrWhiteSpace(opSummary.SerializedEntryName)
                    ? string.Empty
                    : $" ({opSummary.SerializedEntryName})";
                stdout.WriteLine($"  - [{opSummary.AssetType}] PathID {opSummary.PathId}{entryPart}: {opSummary.Summary}");
            }
            if (!string.IsNullOrWhiteSpace(result.ReEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {result.ReEncryptedProfileId}");
            }
            if (result.CatalogUpdate is { } catalogResult)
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

    private static bool DetectIsUnityBundle(string inputPath, IReadOnlyList<ParsedBatchItem> items)
    {
        ContainerCapabilityProbeResult probe = EditedCopyFiles.ProbeContainer(inputPath);
        if (EditedCopyFiles.IsBundleContainer(probe))
        {
            return true;
        }
        if (probe.StorageKind is ContainerStorageKind.StandaloneSerializedFile
            || (probe.StorageKind == ContainerStorageKind.SplitArchive && string.IsNullOrEmpty(probe.BundleSignature)))
        {
            return false;
        }

        using (var fs = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, inputPath, out _, out var barrier);
            Stream effective = decrypted ?? fs;
            try
            {
                effective.Position = 0;
                Span<byte> prefix = stackalloc byte[16];
                int read = effective.Read(prefix);
                if (read >= 8
                    && UnityHeaderProbe.TryProbeUnityBundleSignature(prefix[..read], out var sigKind, out _, out _)
                    && sigKind is UnityBundleSignatureKind.UnityFS or UnityBundleSignatureKind.UnityWeb or UnityBundleSignatureKind.UnityRaw)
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
                        try
                        {
                            probeManager.LoadExternalTypeTreeSchema(schemaPath);
                            probeManager.LoadFiles(stagedBackupPath);
                            probeManagers[schemaPath] = probeManager;
                        }
                        catch
                        {
                            probeManager.Dispose();
                            throw;
                        }
                    }

                    TypeTree? externalTree = TypeTreeSchemaUseCases.FindObjectTypeTree(probeManager, mbOp.SerializedEntryName, mbOp.PathId);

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

    private static List<ParsedBatchItem> ParseBatchSpecFile(string specPath, string targetContainerPath)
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
        var audioLayoutCache = new AssetEditUseCases.AudioTargetLayoutCache();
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
                    items.Add(new ParsedBatchItem(ParseAudioOperation(opEl, baseDir, targetContainerPath, entry, pathId, index, audioLayoutCache), assetName, null));
                    break;

                case "animation":
                case "animationclip":
                    items.Add(new ParsedBatchItem(ParseAnimationOperation(opEl, baseDir, entry, pathId, index), assetName, null));
                    break;

                case "transform":
                case "recttransform":
                    var transform = new TransformEditSpec
                    {
                        LocalPosition = ReadTransformVector("localPosition"),
                        LocalScale = ReadTransformVector("localScale"),
                        LocalRotation = TryGetPropertyIgnoreCase(opEl, "localRotation", out var rotation)
                            ? ReadRotation(rotation, index) : null
                    };
                    items.Add(new ParsedBatchItem(new BatchTransformEdit(entry, pathId, transform), assetName, null));
                    break;

                case "gameobject":
                    var gameObject = new GameObjectEditSpec
                    {
                        IsActive = TryGetPropertyIgnoreCase(opEl, "isActive", out var active) ? active.GetBoolean() : null,
                        Layer = TryGetPropertyIgnoreCase(opEl, "layer", out var layer) ? layer.GetInt32() : null,
                        Name = TryGetPropertyIgnoreCase(opEl, "newName", out var newName)
                            ? newName.GetString() ?? throw new InvalidDataException($"'newName' at index {index} must be a string.")
                            : null
                    };
                    items.Add(new ParsedBatchItem(new BatchGameObjectEdit(entry, pathId, gameObject), assetName, null));
                    break;

                default:
                    throw new InvalidDataException($"Unsupported batch operation type '{opType}' at index {index}.");
            }

            Vector3? ReadTransformVector(string name)
            {
                if (!TryGetPropertyIgnoreCase(opEl, name, out var vector))
                    return null;
                RequireComponents(vector, name, 3, index);
                return new Vector3(vector[0].GetSingle(), vector[1].GetSingle(), vector[2].GetSingle());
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

        if (hasFile)
        {
            string fullPath = ResolveRelativePath(baseDir, fileRel!);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Referenced batch payload file not found: '{fullPath}'.", fullPath);
            }

            return BatchTextAssetEdit.FromFile(entry, pathId, fullPath);
        }

        byte[] payload = Encoding.UTF8.GetBytes(textEl.GetString() ?? string.Empty);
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
            fileSpec = EditPatchFiles.ParseMaterialEditSpecFromJsonFile(patchFullPath);
        }

        MaterialEditSpec inlineSpec = ParseMaterialSpecFromJsonElement(opEl, index);
        MaterialEditSpec merged = fileSpec != null ? EditPatchFiles.MergeMaterialSpecs(fileSpec, inlineSpec) : inlineSpec;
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
        string? resSFile = null;
        if (TryGetPropertyIgnoreCase(opEl, "resSFile", out var resource))
        {
            if (streamed == false || resource.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(resource.GetString()))
                throw new InvalidDataException($"Mesh operation at index {index} requires a valid 'resSFile' and streamed storage.");
            resSFile = resource.GetString();
        }

        string glbPath = ResolveRelativePath(baseDir, fileRel!);
        var spec = GltfMeshImporter.LoadFromFile(glbPath, meshIndex, mergeMeshes, streamed, resSFile);
        return new BatchMeshEdit(entry, pathId, spec);
    }

    private static BatchAudioClipEdit ParseAudioOperation(
        JsonElement opEl,
        string baseDir,
        string targetContainerPath,
        string? entry,
        long pathId,
        int index,
        AssetEditUseCases.AudioTargetLayoutCache audioLayoutCache)
    {
        if (!TryGetNonEmptyString(opEl, "file", out string? fileRel))
        {
            throw new InvalidDataException($"Audio operation at index {index} is missing required 'file' property.");
        }

        bool? streamed = ReadOptionalBool(opEl, "streamed", index);
        string audioPath = ResolveRelativePath(baseDir, fileRel!);
        if (!File.Exists(audioPath))
        {
            throw new FileNotFoundException($"Referenced batch payload file not found: '{audioPath}'.", audioPath);
        }

        AudioClipReplacementSpec spec = AssetEditUseCases.LoadAudioReplacementSpecForTarget(
            targetContainerPath,
            entry,
            pathId,
            audioPath,
            streamed,
            audioLayoutCache);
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

    private static Quaternion ReadRotation(JsonElement rotation, int index)
    {
        RequireComponents(rotation, "localRotation", 4, index);
        return new Quaternion(rotation[0].GetSingle(), rotation[1].GetSingle(), rotation[2].GetSingle(), rotation[3].GetSingle());
    }

    private static void RequireComponents(JsonElement value, string name, int count, int index)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != count)
            throw new InvalidDataException($"'{name}' at index {index} must be an array of {count} numbers.");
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
}
