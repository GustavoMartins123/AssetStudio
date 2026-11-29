#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliModdingPhase23
{
    internal const string TypeTreeOption = "--type-tree";

    internal const string EditMaterialUsage =
        "edit-material <input> <path-id> <new-output-directory> [--patch-json <file>] [--color <prop=r,g,b,a>] [--float <prop=val>] [--int <prop=val>] [--texture <prop=fileId:pathId[@sx,sy+ox,oy]>] [--remove-prop <prop>] [--shader <fileId:pathId>] [--render-queue <n>] [--instancing true|false] [--double-sided-gi true|false] [--add-keyword <kw>] [--remove-keyword <kw>] [--entry <serialized-entry>] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditAudioUsage =
        "edit-audio <input> <path-id> <replacement-wav-or-fsb5> <new-output-directory> [--entry <serialized-entry>] [--streamed|--inline] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditAnimationUsage =
        "edit-animation <input> <path-id> <replacement-anim-yaml> <new-output-directory> [--entry <serialized-entry>] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string ModPackUsage =
        "mod-pack <original-root> <modified-root> <output-asmod-or-dir> --id <id> --name <name> [--version <ver>] [--author <author>] [--description <desc>] [--unpacked]";

    internal const string ModValidateUsage =
        "mod-validate <package> <target-game-root> [--format text|json]";

    internal const string ModApplyUsage =
        "mod-apply <package> <target-game-root> --backup-dir <dir> [--allow-hash-mismatch]";

    internal const string ModRestoreUsage =
        "mod-restore <restore-manifest.json> <target-game-root> [--delete-backup]";

    internal const string ModConflictsUsage =
        "mod-conflicts <package1> <package2> [...] [--format text|json]";

    internal const string ModHistoryUsage =
        "mod-history [--verify] [--format text|json] [--import-backups <dir>]";

    internal static string? PrepareDecryptionAndProbeReEncryptProfile(string inputPath, bool isBundle)
    {
        try
        {
            DecryptionHelper.LoadLocalProfilesAndPlugins(Path.GetDirectoryName(inputPath));
        }
        catch
        {
        }

        if (!isBundle)
        {
            return null;
        }

        try
        {
            return DecryptionHelper.TryFindMatchingProfile(inputPath, out var profile, out _)
                ? profile?.Id
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static void TryRecordCliAssetEdit(
        string assetType,
        string? assetName,
        long pathId,
        string inputPath,
        string outputFilePath,
        string backupFilePath,
        string outputDir,
        bool catalogUpdated,
        string? reEncryptedProfileId,
        string summary)
    {
        try
        {
            string resolvedName = string.IsNullOrWhiteSpace(assetName)
                ? $"{assetType} #{pathId.ToString(CultureInfo.InvariantCulture)}"
                : assetName.Trim();

            ModHistoryStore.Default.RecordAssetEdit(new ModAssetEditHistoryEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ProjectRoot = Path.GetDirectoryName(inputPath) ?? string.Empty,
                AssetType = assetType,
                AssetName = resolvedName,
                PathId = pathId,
                SourceFilePath = inputPath,
                OutputFilePath = outputFilePath,
                BackupFilePath = backupFilePath,
                OutputDirectory = outputDir,
                CatalogUpdated = catalogUpdated,
                ReEncryptedProfileId = string.IsNullOrWhiteSpace(reEncryptedProfileId) ? null : reEncryptedProfileId,
                Summary = summary
            });
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to record CLI asset edit in history: {ex.Message}");
        }
    }

    internal static bool TryExtractTypeTreeOptions(
        string[] args,
        TextWriter stderr,
        out string[] remaining,
        out List<string> schemaPaths)
    {
        schemaPaths = new List<string>();
        var kept = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], TypeTreeOption, StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    stderr.WriteLine($"Error: {TypeTreeOption} requires a .tpk file, .json schema file, or directory path.");
                    remaining = Array.Empty<string>();
                    return false;
                }
                schemaPaths.Add(args[++i]);
            }
            else
            {
                kept.Add(args[i]);
            }
        }

        remaining = kept.ToArray();
        return true;
    }

    internal static void ApplyTypeTreeSchemas(AssetsManager assetsManager, IReadOnlyList<string> schemaPaths, TextWriter stderr)
    {
        for (int i = 0; i < schemaPaths.Count; i++)
        {
            string fullPath = Path.GetFullPath(schemaPaths[i]);
            int loaded = assetsManager.LoadExternalTypeTreeSchema(fullPath);
            if (loaded == 0)
            {
                stderr.WriteLine($"Warning: external TypeTree schema '{fullPath}' contributed 0 entries.");
            }
        }
    }

    internal static int RunEditMaterial(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditMaterialUsage);

        string? entry = null;
        var compression = UnityFsCompressionMode.Lz4HC;
        string? catalogPath = null;
        string? bundleName = null;
        string? patchJsonPath = null;

        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        var floats = new Dictionary<string, float>(StringComparer.Ordinal);
        var ints = new Dictionary<string, int>(StringComparer.Ordinal);
        var textures = new List<MaterialTexturePatch>();
        var removeProps = new List<string>();
        var addKeywords = new List<string>();
        var removeKeywords = new List<string>();
        (int FileId, long PathId)? shaderPPtr = null;
        int? renderQueue = null;
        bool? instancing = null;
        bool? doubleSidedGi = null;

        for (int i = 3; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--patch-json" && i + 1 < args.Length)
            {
                patchJsonPath = args[++i];
            }
            else if (arg == "--color" && i + 1 < args.Length)
            {
                if (!TryParseKeyValue(args[++i], out string prop, out string val) || !TryParseColor(val, out var color))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                colors[prop] = color;
            }
            else if (arg == "--float" && i + 1 < args.Length)
            {
                if (!TryParseKeyValue(args[++i], out string prop, out string val)
                    || !float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                floats[prop] = f;
            }
            else if (arg == "--int" && i + 1 < args.Length)
            {
                if (!TryParseKeyValue(args[++i], out string prop, out string val)
                    || !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                ints[prop] = iv;
            }
            else if (arg == "--texture" && i + 1 < args.Length)
            {
                if (!TryParseKeyValue(args[++i], out string prop, out string val) || !TryParseTexturePatch(prop, val, out var texPatch))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                textures.Add(texPatch);
            }
            else if (arg == "--remove-prop" && i + 1 < args.Length)
            {
                removeProps.Add(args[++i]);
            }
            else if (arg == "--shader" && i + 1 < args.Length)
            {
                if (!TryParsePPtr(args[++i], out int fId, out long pId))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                shaderPPtr = (fId, pId);
            }
            else if (arg == "--render-queue" && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rq))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                renderQueue = rq;
            }
            else if (arg == "--instancing" && i + 1 < args.Length)
            {
                if (!bool.TryParse(args[++i], out bool b))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                instancing = b;
            }
            else if (arg == "--double-sided-gi" && i + 1 < args.Length)
            {
                if (!bool.TryParse(args[++i], out bool b))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                doubleSidedGi = b;
            }
            else if (arg == "--add-keyword" && i + 1 < args.Length)
            {
                addKeywords.Add(args[++i]);
            }
            else if (arg == "--remove-keyword" && i + 1 < args.Length)
            {
                removeKeywords.Add(args[++i]);
            }
            else if (arg == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
            }
            else if (arg == "--compression" && i + 1 < args.Length)
            {
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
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
                return CliRunner.InvalidArg(stderr, EditMaterialUsage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(patchJsonPath))
            {
                var fromJson = ParseMaterialEditSpecFromJsonFile(patchJsonPath);
                if (fromJson.Colors != null)
                {
                    foreach (var kv in fromJson.Colors)
                        colors.TryAdd(kv.Key, kv.Value);
                }
                if (fromJson.Floats != null)
                {
                    foreach (var kv in fromJson.Floats)
                        floats.TryAdd(kv.Key, kv.Value);
                }
                if (fromJson.Ints != null)
                {
                    foreach (var kv in fromJson.Ints)
                        ints.TryAdd(kv.Key, kv.Value);
                }
                if (fromJson.Textures != null)
                {
                    var cliTexProps = new HashSet<string>(textures.Select(t => t.PropertyName), StringComparer.Ordinal);
                    foreach (var t in fromJson.Textures)
                    {
                        if (!cliTexProps.Contains(t.PropertyName))
                            textures.Add(t);
                    }
                }
                if (fromJson.RemoveProperties != null)
                    removeProps.AddRange(fromJson.RemoveProperties);
                if (fromJson.AddValidKeywords != null)
                    addKeywords.AddRange(fromJson.AddValidKeywords);
                if (fromJson.RemoveValidKeywords != null)
                    removeKeywords.AddRange(fromJson.RemoveValidKeywords);
                shaderPPtr ??= fromJson.ShaderPPtr;
                renderQueue ??= fromJson.CustomRenderQueue;
                instancing ??= fromJson.EnableInstancingVariants;
                doubleSidedGi ??= fromJson.DoubleSidedGI;
            }

            var spec = new MaterialEditSpec
            {
                Colors = colors.Count > 0 ? colors : null,
                Floats = floats.Count > 0 ? floats : null,
                Ints = ints.Count > 0 ? ints : null,
                Textures = textures.Count > 0 ? textures : null,
                RemoveProperties = removeProps.Count > 0 ? removeProps : null,
                ShaderPPtr = shaderPPtr,
                CustomRenderQueue = renderQueue,
                EnableInstancingVariants = instancing,
                DoubleSidedGI = doubleSidedGi,
                AddValidKeywords = addKeywords.Count > 0 ? addKeywords : null,
                RemoveValidKeywords = removeKeywords.Count > 0 ? removeKeywords : null
            };

            string input = Path.GetFullPath(args[0]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            MaterialEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                editResult = !string.IsNullOrWhiteSpace(entry)
                    ? MaterialEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, spec, stagedEdited, compression)
                    : MaterialEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath, stagedEdited, stagedCatalog, bundleNameMatch: bundleName);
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
            TryRecordCliAssetEdit(
                assetType: "Material",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{editResult.PatchedPropertyCount} property change(s)"));

            stdout.WriteLine($"Edited Material PathID {pathId} ({editResult.PatchedPropertyCount} change(s)) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Material edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Material edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunEditAudio(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditAudioUsage);

        string? entry = null;
        bool? writeToStreamed = null;
        var compression = UnityFsCompressionMode.Lz4HC;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--entry" && i + 1 < args.Length)
                entry = args[++i];
            else if (args[i] == "--streamed")
                writeToStreamed = true;
            else if (args[i] == "--inline")
                writeToStreamed = false;
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditAudioUsage);
            }
            else if (args[i] == "--catalog" && i + 1 < args.Length)
                catalogPath = args[++i];
            else if (args[i] == "--bundle-name" && i + 1 < args.Length)
                bundleName = args[++i];
            else
                return CliRunner.InvalidArg(stderr, EditAudioUsage);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            string input = Path.GetFullPath(args[0]);
            string replacementPath = Path.GetFullPath(args[2]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            byte[] audioBytes = File.ReadAllBytes(replacementPath);
            bool isFsb5 = audioBytes.Length >= 4 && audioBytes[0] == 'F' && audioBytes[1] == 'S' && audioBytes[2] == 'B' && audioBytes[3] == '5';
            var spec = isFsb5
                ? AudioClipReplacementSpec.FromFsb5Bytes(audioBytes, writeToStreamed)
                : AudioClipReplacementSpec.FromWavBytes(audioBytes, writeToStreamed);

            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            AudioClipEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                editResult = !string.IsNullOrWhiteSpace(entry)
                    ? AudioClipEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, spec, stagedEdited, compression)
                    : AudioClipEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath, stagedEdited, stagedCatalog, bundleNameMatch: bundleName);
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
            TryRecordCliAssetEdit(
                assetType: "AudioClip",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{editResult.Channels}ch {editResult.Frequency} Hz {editResult.LengthSeconds:F2}s ({editResult.CompressionFormat})"));

            stdout.WriteLine($"Edited AudioClip PathID {pathId} ({editResult.Channels}ch, {editResult.Frequency} Hz, {editResult.LengthSeconds:F2}s, {editResult.CompressionFormat}, streamed={editResult.IsStreamed}) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("AudioClip edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"AudioClip edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunEditAnimation(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditAnimationUsage);

        string? entry = null;
        var compression = UnityFsCompressionMode.Lz4HC;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--entry" && i + 1 < args.Length)
                entry = args[++i];
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditAnimationUsage);
            }
            else if (args[i] == "--catalog" && i + 1 < args.Length)
                catalogPath = args[++i];
            else if (args[i] == "--bundle-name" && i + 1 < args.Length)
                bundleName = args[++i];
            else
                return CliRunner.InvalidArg(stderr, EditAnimationUsage);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            string input = Path.GetFullPath(args[0]);
            string animYamlPath = Path.GetFullPath(args[2]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            var spec = AnimationClipReplacementSpec.FromUnityAnimFile(animYamlPath);
            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            AnimationClipEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                editResult = !string.IsNullOrWhiteSpace(entry)
                    ? AnimationClipEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, spec, stagedEdited, compression)
                    : AnimationClipEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath, stagedEdited, stagedCatalog, bundleNameMatch: bundleName);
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
            TryRecordCliAssetEdit(
                assetType: "AnimationClip",
                assetName: editResult.ClipName,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{editResult.CurveCount} curve(s), {editResult.SampleRate:F1} fps, {editResult.DurationSeconds:F3}s"));

            stdout.WriteLine($"Edited AnimationClip PathID {pathId} ('{editResult.ClipName}', {editResult.CurveCount} curve(s), {editResult.SampleRate:F1} fps, {editResult.DurationSeconds:F3}s) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("AnimationClip edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"AnimationClip edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModPack(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 5)
            return CliRunner.InvalidArg(stderr, ModPackUsage);

        string originalRoot = args[0];
        string modifiedRoot = args[1];
        string outputPath = args[2];
        string? id = null;
        string? name = null;
        string version = "1.0.0";
        string? author = null;
        string? description = null;
        bool asZip = true;

        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--id" && i + 1 < args.Length) id = args[++i];
            else if (args[i] == "--name" && i + 1 < args.Length) name = args[++i];
            else if (args[i] == "--version" && i + 1 < args.Length) version = args[++i];
            else if (args[i] == "--author" && i + 1 < args.Length) author = args[++i];
            else if (args[i] == "--description" && i + 1 < args.Length) description = args[++i];
            else if (args[i] == "--unpacked") asZip = false;
            else return CliRunner.InvalidArg(stderr, ModPackUsage);
        }

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            return CliRunner.InvalidArg(stderr, ModPackUsage);

        try
        {
            token.ThrowIfCancellationRequested();
            var metadata = new ModPatchMetadata(id, name, version, author, description);
            var manifest = ModPatchPackage.CreatePackageFromDirectoryDiff(originalRoot, modifiedRoot, metadata, outputPath, asZip);
            stdout.WriteLine($"Created mod patch package '{manifest.Name}' ({manifest.Id} v{manifest.Version}): {manifest.Entries.Count} file(s) -> {Path.GetFullPath(outputPath)}");
            return CliRunner.ExitSuccess;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod pack failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModValidate(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 2)
            return CliRunner.InvalidArg(stderr, ModValidateUsage);

        string packagePath = args[0];
        string targetRoot = args[1];
        bool json = false;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--format" && i + 1 < args.Length)
            {
                string fmt = args[++i];
                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase)) json = true;
                else if (string.Equals(fmt, "text", StringComparison.OrdinalIgnoreCase)) json = false;
                else return CliRunner.InvalidArg(stderr, ModValidateUsage);
            }
            else return CliRunner.InvalidArg(stderr, ModValidateUsage);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var report = ModPatchManager.ValidateCompatibility(packagePath, targetRoot);
            if (json)
            {
                stdout.WriteLine(JsonSerializer.Serialize(report, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine($"Mod '{report.ModName}' ({report.ModId} v{report.ModVersion}): compatible={report.IsCompatible}, alreadyApplied={report.IsAlreadyApplied}, files={report.FileStatuses.Count}");
                foreach (var st in report.FileStatuses)
                {
                    stdout.WriteLine($"  [{st.Status}] ({st.Operation}) {st.RelativePath}{(string.IsNullOrWhiteSpace(st.Message) ? string.Empty : " — " + st.Message)}");
                }
            }
            return report.IsCompatible || report.IsAlreadyApplied ? CliRunner.ExitSuccess : CliRunner.ExitPartialFailure;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod validate failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModApply(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4)
            return CliRunner.InvalidArg(stderr, ModApplyUsage);

        string packagePath = args[0];
        string targetRoot = args[1];
        string? backupDir = null;
        bool allowMismatch = false;

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--backup-dir" && i + 1 < args.Length) backupDir = args[++i];
            else if (args[i] == "--allow-hash-mismatch") allowMismatch = true;
            else return CliRunner.InvalidArg(stderr, ModApplyUsage);
        }

        if (string.IsNullOrWhiteSpace(backupDir))
            return CliRunner.InvalidArg(stderr, ModApplyUsage);

        try
        {
            token.ThrowIfCancellationRequested();
            var result = ModPatchManager.Apply(packagePath, targetRoot, backupDir, allowMismatch);
            try
            {
                ModHistoryStore.Default.RecordModInstall(result, packagePath);
            }
            catch (Exception historyEx)
            {
                Logger.Warning($"Failed to record CLI mod apply in history: {historyEx.Message}");
            }
            stdout.WriteLine($"Applied mod '{result.Manifest.ModName}' ({result.Manifest.ModId} v{result.Manifest.ModVersion}): {result.Manifest.Entries.Count} file(s). Restore manifest: {result.RestoreManifestPath}");
            return CliRunner.ExitSuccess;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod apply failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModRestore(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 2)
            return CliRunner.InvalidArg(stderr, ModRestoreUsage);

        string restoreManifestPath = args[0];
        string targetRoot = args[1];
        bool deleteBackup = false;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--delete-backup") deleteBackup = true;
            else return CliRunner.InvalidArg(stderr, ModRestoreUsage);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var result = ModPatchManager.Restore(restoreManifestPath, targetRoot, deleteBackup);
            try
            {
                ModHistoryStore.Default.MarkModRestored(restoreManifestPath);
            }
            catch (Exception historyEx)
            {
                Logger.Warning($"Failed to mark CLI mod restore in history: {historyEx.Message}");
            }
            stdout.WriteLine($"Restored {result.RestoredFileCount} overridden file(s) and removed {result.RemovedAddedFileCount} added file(s) using {result.RestoreManifestPath}");
            return CliRunner.ExitSuccess;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod restore failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModHistory(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        bool verify = false;
        bool json = false;
        var importDirs = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--verify")
            {
                verify = true;
            }
            else if (args[i] == "--format" && i + 1 < args.Length)
            {
                string fmt = args[++i];
                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase)) json = true;
                else if (string.Equals(fmt, "text", StringComparison.OrdinalIgnoreCase)) json = false;
                else return CliRunner.InvalidArg(stderr, ModHistoryUsage);
            }
            else if (args[i] == "--import-backups" && i + 1 < args.Length)
            {
                string dir = args[++i];
                if (string.IsNullOrWhiteSpace(dir)) return CliRunner.InvalidArg(stderr, ModHistoryUsage);
                importDirs.Add(dir);
            }
            else
            {
                return CliRunner.InvalidArg(stderr, ModHistoryUsage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var store = ModHistoryStore.Default;

            int importedBackups = 0;
            foreach (string dir in importDirs)
            {
                token.ThrowIfCancellationRequested();
                importedBackups += store.ImportBackupsFromDirectory(dir);
            }

            var doc = store.LoadSnapshot();
            var verifications = new Dictionary<string, ModInstallLiveVerification>(StringComparer.OrdinalIgnoreCase);
            if (verify)
            {
                foreach (var install in doc.ModInstalls)
                {
                    token.ThrowIfCancellationRequested();
                    verifications[install.Id] = store.VerifyInstallOnDisk(install);
                }
            }

            if (json)
            {
                var payload = new
                {
                    schemaVersion = doc.SchemaVersion,
                    storeFilePath = store.StoreFilePath,
                    verified = verify,
                    importedBackups,
                    modInstalls = doc.ModInstalls.Select(install => new
                    {
                        entry = install,
                        liveVerification = verifications.TryGetValue(install.Id, out var v) ? v : null
                    }).ToArray(),
                    assetEdits = doc.AssetEdits
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine($"Mod History Ledger: {store.StoreFilePath}");
                if (importDirs.Count > 0)
                {
                    stdout.WriteLine($"Imported backup manifests: {importedBackups}");
                }
                stdout.WriteLine($"Installed Mods ({doc.ModInstalls.Count}):");
                if (doc.ModInstalls.Count == 0)
                {
                    stdout.WriteLine("  (none)");
                }
                else
                {
                    foreach (var install in doc.ModInstalls)
                    {
                        if (verifications.TryGetValue(install.Id, out var v))
                        {
                            stdout.WriteLine($"  [{v.LiveStatus}] {install.ModName} ({install.ModId} v{install.ModVersion}) | files={install.Files.Count} | canRestore={v.CanRestoreOneClick} | target={install.TargetGameRoot}");
                            stdout.WriteLine($"      verification: {v.Detail}");
                        }
                        else
                        {
                            stdout.WriteLine($"  [{install.Status}] {install.ModName} ({install.ModId} v{install.ModVersion}) | files={install.Files.Count} | target={install.TargetGameRoot}");
                        }
                        stdout.WriteLine($"      manifest: {install.RestoreManifestPath}");
                    }
                }

                stdout.WriteLine($"Verified Asset Edits ({doc.AssetEdits.Count}):");
                if (doc.AssetEdits.Count == 0)
                {
                    stdout.WriteLine("  (none)");
                }
                else
                {
                    foreach (var edit in doc.AssetEdits)
                    {
                        string enc = string.IsNullOrWhiteSpace(edit.ReEncryptedProfileId) ? "Plain" : $"Re-encrypted:{edit.ReEncryptedProfileId}";
                        stdout.WriteLine($"  [{edit.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] {edit.AssetType} '{edit.AssetName}' (#{edit.PathId}) [{enc}] -> {edit.OutputFilePath}");
                        if (!string.IsNullOrWhiteSpace(edit.Summary))
                        {
                            stdout.WriteLine($"      {edit.Summary}");
                        }
                    }
                }
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod history command cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod history failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunModConflicts(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        var packages = new List<string>();
        bool json = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--format" && i + 1 < args.Length)
            {
                string fmt = args[++i];
                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase)) json = true;
                else if (string.Equals(fmt, "text", StringComparison.OrdinalIgnoreCase)) json = false;
                else return CliRunner.InvalidArg(stderr, ModConflictsUsage);
            }
            else if (args[i].StartsWith('-'))
                return CliRunner.InvalidArg(stderr, ModConflictsUsage);
            else
                packages.Add(args[i]);
        }

        if (packages.Count < 2)
            return CliRunner.InvalidArg(stderr, ModConflictsUsage);

        try
        {
            token.ThrowIfCancellationRequested();
            var conflicts = ModPatchManager.DetectPackageConflicts(packages);
            if (json)
            {
                stdout.WriteLine(JsonSerializer.Serialize(conflicts, CliRunner.JsonIndentedOptions));
            }
            else if (conflicts.Count == 0)
            {
                stdout.WriteLine("No file conflicts detected across mod packages.");
            }
            else
            {
                stdout.WriteLine($"Detected {conflicts.Count} conflicting file path(s):");
                foreach (var c in conflicts)
                {
                    string mods = string.Join(", ", c.Packages.Select(p => $"{p.ModId}({p.Operation})"));
                    stdout.WriteLine($"  {c.RelativePath}: {mods}");
                }
            }
            return conflicts.Count == 0 ? CliRunner.ExitSuccess : CliRunner.ExitPartialFailure;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod conflicts check failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static MaterialEditSpec ParseMaterialEditSpecFromJsonFile(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new FileNotFoundException($"Material patch file not found: '{jsonPath}'.", jsonPath);

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Material patch JSON root must be an object.");

        var root = doc.RootElement;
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
                        if (c.Value.ValueKind == JsonValueKind.Array)
                        {
                            var vals = c.Value.EnumerateArray().Select(e => e.GetSingle()).ToArray();
                            if (vals.Length != 4) throw new InvalidDataException($"Color '{c.Name}' must have 4 components [r,g,b,a].");
                            colors[c.Name] = new Color(vals[0], vals[1], vals[2], vals[3]);
                        }
                        else if (c.Value.ValueKind == JsonValueKind.Object)
                        {
                            colors[c.Name] = new Color(
                                c.Value.GetProperty("r").GetSingle(),
                                c.Value.GetProperty("g").GetSingle(),
                                c.Value.GetProperty("b").GetSingle(),
                                c.Value.GetProperty("a").GetSingle());
                        }
                        else if (c.Value.ValueKind == JsonValueKind.String && TryParseColor(c.Value.GetString()!, out var parsedCol))
                        {
                            colors[c.Name] = parsedCol;
                        }
                        else throw new InvalidDataException($"Invalid color value for '{c.Name}'.");
                    }
                    break;
                case "floats":
                    floats = new Dictionary<string, float>(StringComparer.Ordinal);
                    foreach (var f in prop.Value.EnumerateObject())
                        floats[f.Name] = f.Value.GetSingle();
                    break;
                case "ints":
                    ints = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var iv in prop.Value.EnumerateObject())
                        ints[iv.Name] = iv.Value.GetInt32();
                    break;
                case "textures":
                    textures = new List<MaterialTexturePatch>();
                    foreach (var t in prop.Value.EnumerateObject())
                    {
                        var o = t.Value;
                        int? fId = o.TryGetProperty("fileId", out var fe) ? fe.GetInt32() : null;
                        long? pId = o.TryGetProperty("pathId", out var pe) ? pe.GetInt64() : null;
                        Vector2? scale = o.TryGetProperty("scale", out var se) ? ReadJsonVec2(se) : null;
                        Vector2? offset = o.TryGetProperty("offset", out var oe) ? ReadJsonVec2(oe) : null;
                        textures.Add(new MaterialTexturePatch(t.Name, fId, pId, scale, offset));
                    }
                    break;
                case "removeproperties":
                    removeProps = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "addvalidkeywords":
                    addKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "removevalidkeywords":
                    removeKeywords = prop.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList();
                    break;
                case "shader":
                    shaderPPtr = (prop.Value.GetProperty("fileId").GetInt32(), prop.Value.GetProperty("pathId").GetInt64());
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

    private static Vector2 ReadJsonVec2(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            var vals = el.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            if (vals.Length != 2) throw new InvalidDataException("Vector2 JSON array must have 2 elements.");
            return new Vector2(vals[0], vals[1]);
        }
        return new Vector2(el.GetProperty("x").GetSingle(), el.GetProperty("y").GetSingle());
    }

    private static bool TryParseKeyValue(string raw, out string key, out string value)
    {
        int eq = raw.IndexOf('=');
        if (eq <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }
        key = raw[..eq].Trim();
        value = raw[(eq + 1)..].Trim();
        return key.Length > 0 && value.Length > 0;
    }

    private static bool TryParseColor(string raw, out Color color)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 4
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
            && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b)
            && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float a))
        {
            color = new Color(r, g, b, a);
            return true;
        }
        color = default;
        return false;
    }

    private static bool TryParsePPtr(string raw, out int fileId, out long pathId)
    {
        int colon = raw.IndexOf(':');
        if (colon > 0
            && int.TryParse(raw[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out fileId)
            && long.TryParse(raw[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId))
        {
            return true;
        }
        fileId = 0;
        pathId = 0;
        return false;
    }

    private static bool TryParseTexturePatch(string prop, string raw, out MaterialTexturePatch patch)
    {
        patch = null!;
        string pptrPart = raw;
        Vector2? scale = null;
        Vector2? offset = null;

        int atIdx = raw.IndexOf('@');
        if (atIdx >= 0)
        {
            pptrPart = raw[..atIdx].Trim();
            string stPart = raw[(atIdx + 1)..].Trim();
            int plusIdx = stPart.IndexOf('+');
            string scaleStr = plusIdx >= 0 ? stPart[..plusIdx] : stPart;
            string? offsetStr = plusIdx >= 0 ? stPart[(plusIdx + 1)..] : null;
            if (!TryParseVec2(scaleStr, out var s)) return false;
            scale = s;
            if (!string.IsNullOrEmpty(offsetStr))
            {
                if (!TryParseVec2(offsetStr, out var o)) return false;
                offset = o;
            }
        }

        int? fId = null;
        long? pId = null;
        if (!string.IsNullOrEmpty(pptrPart))
        {
            if (!TryParsePPtr(pptrPart, out int f, out long p)) return false;
            fId = f;
            pId = p;
        }

        patch = new MaterialTexturePatch(prop, fId, pId, scale, offset);
        return true;
    }

    private static bool TryParseVec2(string raw, out Vector2 vec)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
        {
            vec = new Vector2(x, y);
            return true;
        }
        vec = default;
        return false;
    }

    private static void PrepareOutputDirectoryParent(string output, out string parent)
    {
        if (Directory.Exists(output) || File.Exists(output))
            throw new IOException($"Destination already exists: '{output}'.");
        parent = Path.GetDirectoryName(output) ?? throw new DirectoryNotFoundException("Output parent directory must exist.");
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("Output parent directory must exist.");
    }

    private static void CopyExactBackup(string inputPath, string backupPath)
    {
        using var source = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
            throw new NotSupportedException("Source file exceeds 128 MiB limit.");
        using var copy = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(copy);
        copy.Flush(flushToDisk: true);
    }
}
