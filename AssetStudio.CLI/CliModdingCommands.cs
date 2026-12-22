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

internal static class CliModdingCommands
{
    internal const string TypeTreeOption = "--type-tree";

    internal const string EditMaterialUsage =
        "edit-material <input> <path-id> <new-output-directory> [--patch-json <file>] [--color <prop=r,g,b,a>] [--float <prop=val>] [--int <prop=val>] [--texture <prop=fileId:pathId[@sx,sy+ox,oy]>] [--remove-prop <prop>] [--shader <fileId:pathId>] [--render-queue <n>] [--instancing true|false] [--double-sided-gi true|false] [--add-keyword <kw>] [--remove-keyword <kw>] [--entry <serialized-entry>] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditAudioUsage =
        "edit-audio <input> <path-id> <replacement-audio-file> <new-output-directory> [--entry <serialized-entry>] [--streamed|--inline] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditAnimationUsage =
        "edit-animation <input> <path-id> <replacement-anim-yaml> <new-output-directory> [--entry <serialized-entry>] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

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
        UnityFsCompressionMode? compression = null;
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
                if (!EditPatchFiles.TryParseKeyValue(args[++i], out string prop, out string val) || !EditPatchFiles.TryParseColor(val, out var color))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                colors[prop] = color;
            }
            else if (arg == "--float" && i + 1 < args.Length)
            {
                if (!EditPatchFiles.TryParseKeyValue(args[++i], out string prop, out string val)
                    || !float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                floats[prop] = f;
            }
            else if (arg == "--int" && i + 1 < args.Length)
            {
                if (!EditPatchFiles.TryParseKeyValue(args[++i], out string prop, out string val)
                    || !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                ints[prop] = iv;
            }
            else if (arg == "--texture" && i + 1 < args.Length)
            {
                if (!EditPatchFiles.TryParseKeyValue(args[++i], out string prop, out string val) || !EditPatchFiles.TryParseTexturePatch(prop, val, out var texPatch))
                    return CliRunner.InvalidArg(stderr, EditMaterialUsage);
                textures.Add(texPatch);
            }
            else if (arg == "--remove-prop" && i + 1 < args.Length)
            {
                removeProps.Add(args[++i]);
            }
            else if (arg == "--shader" && i + 1 < args.Length)
            {
                if (!EditPatchFiles.TryParsePPtr(args[++i], out int fId, out long pId))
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
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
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
            var cliSpec = new MaterialEditSpec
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
            var spec = string.IsNullOrWhiteSpace(patchJsonPath)
                ? cliSpec
                : EditPatchFiles.MergeMaterialSpecs(EditPatchFiles.ParseMaterialEditSpecFromJsonFile(patchJsonPath), cliSpec);

            var result = AssetEditUseCases.EditMaterial(
                CliEditTarget.Create(args[0], args[2], entry, pathId, compression, catalogPath, bundleName),
                spec,
                token);

            stdout.WriteLine($"Edited Material PathID {pathId} ({result.PatchedPropertyCount} change(s)) -> {result.EditedFilePath}");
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
        UnityFsCompressionMode? compression = null;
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
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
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
            var result = AssetEditUseCases.EditAudioClip(
                CliEditTarget.Create(args[0], args[3], entry, pathId, compression, catalogPath, bundleName),
                Path.GetFullPath(args[2]),
                writeToStreamed,
                token);

            stdout.WriteLine($"Edited AudioClip PathID {pathId} ({result.Channels}ch, {result.Frequency} Hz, {result.LengthSeconds:F2}s, {result.CompressionFormat}, streamed={result.IsStreamed}) -> {result.EditedFilePath}");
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
        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--entry" && i + 1 < args.Length)
                entry = args[++i];
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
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
            var result = AssetEditUseCases.EditAnimationClip(
                CliEditTarget.Create(args[0], args[3], entry, pathId, compression, catalogPath, bundleName),
                Path.GetFullPath(args[2]),
                token);

            stdout.WriteLine($"Edited AnimationClip PathID {pathId} ('{result.ClipName}', {result.CurveCount} curve(s), {result.SampleRate:F1} fps, {result.DurationSeconds:F3}s) -> {result.EditedFilePath}");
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
            var manifest = ModPackageUseCases.CreateModPatchPackageFromDiff(originalRoot, modifiedRoot, metadata, outputPath, asZip);
            stdout.WriteLine($"Created mod patch package '{manifest.Name}' ({manifest.Id} v{manifest.Version}): {manifest.Entries.Count} file(s) -> {Path.GetFullPath(outputPath)}");
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod pack cancelled.");
            return CliRunner.ExitCancelled;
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
            var report = ModPackageUseCases.ValidateModPatchPackage(packagePath, targetRoot);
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
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod validate cancelled.");
            return CliRunner.ExitCancelled;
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
            var result = ModPackageUseCases.ApplyModPatchPackage(packagePath, targetRoot, backupDir, allowMismatch);
            stdout.WriteLine($"Applied mod '{result.Manifest.ModName}' ({result.Manifest.ModId} v{result.Manifest.ModVersion}): {result.Manifest.Entries.Count} file(s). Restore manifest: {result.RestoreManifestPath}");
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod apply cancelled.");
            return CliRunner.ExitCancelled;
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
            var result = ModPackageUseCases.RestoreModPatchPackage(restoreManifestPath, targetRoot, deleteBackup);
            stdout.WriteLine($"Restored {result.RestoredFileCount} overridden file(s) and removed {result.RemovedAddedFileCount} added file(s) using {result.RestoreManifestPath}");
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod restore cancelled.");
            return CliRunner.ExitCancelled;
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
                        string containerInfo = !string.IsNullOrWhiteSpace(edit.ContainerSignature)
                            ? $" [{edit.ContainerSignature}{(edit.ContainerFormatVersion.HasValue ? $" v{edit.ContainerFormatVersion.Value}" : string.Empty)}{(!string.IsNullOrWhiteSpace(edit.CompressionMode) ? $"/{edit.CompressionMode}" : string.Empty)}]"
                            : string.Empty;
                        stdout.WriteLine($"  [{edit.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] {edit.AssetType} '{edit.AssetName}' (#{edit.PathId}) [{enc}]{containerInfo} -> {edit.OutputFilePath}");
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
            var conflicts = ModPackageUseCases.DetectModPackageConflicts(packages);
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
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mod conflicts check cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mod conflicts check failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }
}
