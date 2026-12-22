#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliAddressablesCommands
{
    public const string InspectCommandName = "addressables-inspect";
    public const string VerifyCommandName = "addressables-verify";
    public const string UpdateCommandName = "addressables-update";

    public const string InspectUsage =
        "addressables-inspect <catalog.json|catalog.bin> [--format text|json] [--json]";

    public const string VerifyUsage =
        "addressables-verify <catalog.json|catalog.bin> [--hash <file.hash>] [--format text|json] [--json]";

    public const string UpdateUsage =
        "addressables-update <catalog.json|catalog.bin> <modified-bundle> -o|--output <out-catalog> [--bundle-name <name>] [--update-bundle-hash] [--no-sidecar-hash] [--create-hash] [--no-backup] [--overwrite] [--format text|json] [--json]";

    private enum CommandOutputFormat
    {
        Text = 0,
        Json = 1
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        writer.WriteLine($"  AssetStudio.CLI {InspectUsage}");
        writer.WriteLine($"  AssetStudio.CLI {VerifyUsage}");
        writer.WriteLine($"  AssetStudio.CLI {UpdateUsage}");
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (string.Equals(command, InspectCommandName, StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine("AssetStudio.CLI addressables-inspect - Inspect an Addressables v1 (catalog.json) or v2 binary (catalog.bin) catalog");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {InspectUsage}");
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --format text|json | --json    Emit structured JSON to stdout");
            stdout.WriteLine("Exit codes: 0=ok, 1=corrupt/unrecognized catalog or I/O error, 2=invalid arguments.");
            return true;
        }

        if (string.Equals(command, VerifyCommandName, StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine("AssetStudio.CLI addressables-verify - Verify Addressables catalog structure and sidecar or explicit .hash file");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {VerifyUsage}");
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --hash <file.hash>             Verify against an explicit .hash file instead of the default sidecar");
            stdout.WriteLine("  --format text|json | --json    Emit structured JSON to stdout");
            stdout.WriteLine("Exit codes: 0=valid, 1=hash mismatch/corrupt/error, 2=invalid arguments.");
            return true;
        }

        if (string.Equals(command, UpdateCommandName, StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine("AssetStudio.CLI addressables-update - Atomically update bundle CRC32, size, hash, and sidecar .hash in an Addressables catalog");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {UpdateUsage}");
            stdout.WriteLine("Options:");
            stdout.WriteLine("  -o, --output <out-catalog>     Destination catalog path (required)");
            stdout.WriteLine("  --bundle-name <name>           Explicit bundle identifier or internal name to match");
            stdout.WriteLine("  --update-bundle-hash           Recompute and update the 128-bit MD5 bundle hash entry");
            stdout.WriteLine("  --no-sidecar-hash              Do not update or create the sidecar .hash file");
            stdout.WriteLine("  --create-hash                  Create a sidecar .hash file even if the source catalog lacks one");
            stdout.WriteLine("  --no-backup                    Do not create .bak backups alongside outputs");
            stdout.WriteLine("  --overwrite                    Allow overwriting existing destination catalog/hash/backup files");
            stdout.WriteLine("  --format text|json | --json    Emit structured JSON to stdout");
            stdout.WriteLine("Exit codes: 0=updated and verified, 1=error/verification failed, 2=invalid arguments, 130=cancelled.");
            return true;
        }

        return false;
    }

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        if (string.Equals(command, InspectCommandName, StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunInspect(subArgs, stdout, stderr, cancellationToken);
            return true;
        }

        if (string.Equals(command, VerifyCommandName, StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunVerify(subArgs, stdout, stderr, cancellationToken);
            return true;
        }

        if (string.Equals(command, UpdateCommandName, StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunUpdate(subArgs, stdout, stderr, cancellationToken);
            return true;
        }

        exitCode = CliRunner.ExitSuccess;
        return false;
    }

    private static int RunInspect(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? catalogPath = null;
        var format = CommandOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                format = CommandOutputFormat.Json;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt)
                    || !TryParseFormat(rawFmt!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{InspectCommandName}'.");
            }
            else if (catalogPath == null)
            {
                catalogPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{InspectCommandName}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <catalog.json|catalog.bin> argument for '{InspectCommandName}'.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(catalogPath);
            if (!File.Exists(fullPath))
            {
                return EmitInspectError(stdout, stderr, format, fullPath, $"Catalog file does not exist: '{fullPath}'.");
            }

            byte[]? binaryRaw = null;
            bool isBinary;
            HashStatusInfo hashInfo;
            using (var fs = new FileStream(fullPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 65536,
                Options = FileOptions.SequentialScan
            }))
            {
                if (fs.Length == 0)
                {
                    return EmitInspectError(stdout, stderr, format, fullPath, $"Catalog file is empty: '{fullPath}'.");
                }

                Span<byte> header = stackalloc byte[4];
                int headerRead = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                isBinary = IsBinaryCatalogHeader(header.Slice(0, headerRead));
                fs.Position = 0;

                if (isBinary)
                {
                    binaryRaw = ReadStreamToBytes(fs);
                    hashInfo = EvaluateHashFile(fullPath, binaryRaw, explicitHashPath: null);
                }
                else
                {
                    hashInfo = EvaluateHashFile(fullPath, fs, explicitHashPath: null);
                }
            }

            ParsedAddressablesCatalog? catalog;
            bool parsedOk;
            if (isBinary)
            {
                string catalogDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
                parsedOk = AddressablesCatalogDependencyResolver.TryParseBinaryCatalogBytes(binaryRaw!, fullPath, catalogDir, out catalog);
            }
            else
            {
                parsedOk = AddressablesCatalogDependencyResolver.TryParseJsonCatalog(fullPath, out catalog);
            }

            if (!parsedOk || catalog == null)
            {
                return EmitInspectError(stdout, stderr, format, fullPath, $"Failed to parse Addressables catalog '{fullPath}'.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            int version = catalog.FormatVersion > 0 ? catalog.FormatVersion : (isBinary ? 2 : 1);
            int entryCount = catalog.Bundles.Count + catalog.AssetEntries.Count;

            var bundleRows = catalog.Bundles
                .Select(static b => new
                {
                    internalId = b.InternalId,
                    bundleFileName = b.BundleFileName,
                    bundleName = b.BundleName,
                    primaryKey = b.PrimaryKey,
                    hash = b.Hash,
                    crc = b.Crc,
                    size = b.Size >= 0 ? (long?)b.Size : null,
                    providerId = b.ProviderId,
                    dependencyCount = b.DirectDependencyInternalIds.Count,
                    dependencies = b.DirectDependencyInternalIds
                })
                .ToList();

            if (format == CommandOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    catalogPath = fullPath,
                    format = catalog.Format,
                    version,
                    locatorId = catalog.LocatorId,
                    entryCount,
                    bundleCount = catalog.Bundles.Count,
                    assetEntryCount = catalog.AssetEntries.Count,
                    sceneEntryCount = catalog.SceneEntries.Count,
                    providerCount = catalog.Providers.Count,
                    sidecarHash = new
                    {
                        status = hashInfo.Status,
                        present = hashInfo.Present,
                        path = hashInfo.HashPath,
                        expectedHash = hashInfo.ExpectedHash,
                        actualHash = hashInfo.ActualHash
                    },
                    bundles = bundleRows
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine($"Catalog: {fullPath}");
                stdout.WriteLine($"Format: {catalog.Format} (v{version}) | LocatorId: {catalog.LocatorId}");
                stdout.WriteLine($"Entries: {entryCount} (Bundles: {catalog.Bundles.Count}, Assets: {catalog.AssetEntries.Count}, Scenes: {catalog.SceneEntries.Count}, Providers: {catalog.Providers.Count})");
                stdout.WriteLine($"SidecarHash: {hashInfo.Status} ({(hashInfo.Present ? $"present at {hashInfo.HashPath}" : "not found")}) expected={hashInfo.ExpectedHash}{(hashInfo.ActualHash != null ? $" actual={hashInfo.ActualHash}" : string.Empty)}");
                foreach (var b in bundleRows)
                {
                    string sizeText = b.size.HasValue ? b.size.Value.ToString(CultureInfo.InvariantCulture) : "n/a";
                    string nameText = string.IsNullOrEmpty(b.bundleName) ? b.bundleFileName : b.bundleName;
                    string hashText = string.IsNullOrEmpty(b.hash) ? "n/a" : b.hash;
                    string crcText = string.IsNullOrEmpty(b.crc) ? "n/a" : b.crc;
                    stdout.WriteLine($"  Bundle: {nameText} | file={b.bundleFileName} | hash={hashText} | size={sizeText} | crc={crcText} | deps={b.dependencyCount}");
                }
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Addressables inspect cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            return EmitInspectError(stdout, stderr, format, catalogPath, ex.Message);
        }
    }

    private static int RunVerify(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? catalogPath = null;
        string? explicitHashPath = null;
        var format = CommandOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--hash", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out explicitHashPath) || string.IsNullOrWhiteSpace(explicitHashPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                format = CommandOutputFormat.Json;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt)
                    || !TryParseFormat(rawFmt!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{VerifyCommandName}'.");
            }
            else if (catalogPath == null)
            {
                catalogPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{VerifyCommandName}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <catalog.json|catalog.bin> argument for '{VerifyCommandName}'.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(catalogPath);
            string? fullExplicitHash = !string.IsNullOrWhiteSpace(explicitHashPath)
                ? Path.GetFullPath(explicitHashPath)
                : null;

            bool useSidecar = fullExplicitHash == null;
            bool ok = AddressablesCatalogUpdater.TryVerifyCatalogAndHash(
                fullPath,
                out string? error,
                requireSidecarHashIfPresent: useSidecar);

            string? catalogFormat = null;
            int? version = null;
            int bundleCount = 0;
            int entryCount = 0;
            HashStatusInfo hashInfo = new(Present: false, Status: "missing", HashPath: fullExplicitHash, ExpectedHash: null, ActualHash: null);

            if (File.Exists(fullPath))
            {
                bool hasContent = false;
                bool isBinary = false;
                byte[]? binaryRaw = null;
                using (var fs = new FileStream(fullPath, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    BufferSize = 65536,
                    Options = FileOptions.SequentialScan
                }))
                {
                    if (fs.Length > 0)
                    {
                        hasContent = true;
                        Span<byte> header = stackalloc byte[4];
                        int headerRead = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                        isBinary = IsBinaryCatalogHeader(header.Slice(0, headerRead));
                        fs.Position = 0;

                        if (isBinary)
                        {
                            binaryRaw = ReadStreamToBytes(fs);
                            hashInfo = EvaluateHashFile(fullPath, binaryRaw, fullExplicitHash);
                        }
                        else
                        {
                            hashInfo = EvaluateHashFile(fullPath, fs, fullExplicitHash);
                        }
                    }
                }

                if (hasContent)
                {
                    ParsedAddressablesCatalog? parsed;
                    bool parsedOk = isBinary
                        ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalogBytes(binaryRaw!, fullPath, Path.GetDirectoryName(fullPath) ?? string.Empty, out parsed)
                        : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(fullPath, out parsed);
                    if (parsedOk && parsed != null)
                    {
                        catalogFormat = parsed.Format;
                        version = parsed.FormatVersion > 0 ? parsed.FormatVersion : (isBinary ? 2 : 1);
                        bundleCount = parsed.Bundles.Count;
                        entryCount = parsed.Bundles.Count + parsed.AssetEntries.Count;
                    }
                }
            }

            if (ok && fullExplicitHash != null)
            {
                if (!hashInfo.Present)
                {
                    ok = false;
                    error = $"Explicit hash file not found: '{fullExplicitHash}'.";
                }
                else if (!string.Equals(hashInfo.Status, "valid", StringComparison.Ordinal))
                {
                    ok = false;
                    error = $"Explicit catalog hash mismatch in '{Path.GetFileName(fullExplicitHash)}': expected '{hashInfo.ExpectedHash}', found '{hashInfo.ActualHash}'.";
                }
            }

            if (format == CommandOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    valid = ok,
                    catalogPath = fullPath,
                    format = catalogFormat,
                    version,
                    bundleCount,
                    entryCount,
                    hashPath = hashInfo.HashPath,
                    hashPresent = hashInfo.Present,
                    hashStatus = hashInfo.Status,
                    expectedHash = hashInfo.ExpectedHash,
                    actualHash = hashInfo.ActualHash,
                    error
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else if (ok)
            {
                stdout.WriteLine($"Verified Addressables catalog ({catalogFormat ?? "unknown"} v{version?.ToString(CultureInfo.InvariantCulture) ?? "?"}): {fullPath} | Bundles={bundleCount} | Entries={entryCount} | Hash={hashInfo.Status}");
            }
            else
            {
                stderr.WriteLine($"Addressables verification failed: {error}");
            }

            return ok ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Addressables verify cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            if (format == CommandOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    valid = false,
                    catalogPath = Path.GetFullPath(catalogPath),
                    error = ex.Message
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, "Addressables verification failed"));
            }
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunUpdate(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? catalogPath = null;
        string? bundlePath = null;
        string? outputPath = null;
        string? bundleName = null;
        bool updateBundleHash = false;
        bool updateSidecarHash = true;
        bool createHash = false;
        bool createBackup = true;
        bool overwrite = false;
        var format = CommandOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--bundle-name", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out bundleName) || string.IsNullOrWhiteSpace(bundleName))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--update-bundle-hash", StringComparison.Ordinal))
            {
                updateBundleHash = true;
            }
            else if (string.Equals(arg, "--no-sidecar-hash", StringComparison.Ordinal))
            {
                updateSidecarHash = false;
            }
            else if (string.Equals(arg, "--create-hash", StringComparison.Ordinal))
            {
                createHash = true;
            }
            else if (string.Equals(arg, "--no-backup", StringComparison.Ordinal))
            {
                createBackup = false;
            }
            else if (string.Equals(arg, "--overwrite", StringComparison.Ordinal))
            {
                overwrite = true;
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                format = CommandOutputFormat.Json;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt)
                    || !TryParseFormat(rawFmt!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{UpdateCommandName}'.");
            }
            else if (catalogPath == null)
            {
                catalogPath = arg;
            }
            else if (bundlePath == null)
            {
                bundlePath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{UpdateCommandName}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <catalog.json|catalog.bin> argument for '{UpdateCommandName}'.");
        }
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <modified-bundle> argument for '{UpdateCommandName}'.");
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required -o|--output <out-catalog> option for '{UpdateCommandName}'.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new AddressablesCatalogUpdateOptions
            {
                BundleNameMatch = bundleName,
                UpdateBundleHash = updateBundleHash,
                UpdateSidecarHash = updateSidecarHash,
                CreateSidecarHashIfMissing = createHash,
                CreateBackup = createBackup,
                OverwriteOutput = overwrite
            };

            var result = AddressablesCatalogUpdater.UpdateCatalogForBundle(catalogPath, bundlePath, outputPath, options);
            if (format == CommandOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    success = true,
                    format = result.CatalogFormat,
                    updatedEntryCount = result.UpdatedEntryCount,
                    crc32 = result.NewCrc32,
                    bundleSize = result.NewBundleSize,
                    catalogContentHash = result.CatalogContentHash,
                    updatedBundleHash = result.UpdatedBundleHash,
                    outputCatalogPath = result.OutputCatalogPath,
                    backupCatalogPath = string.IsNullOrEmpty(result.BackupCatalogPath) ? null : result.BackupCatalogPath,
                    outputHashPath = result.OutputHashPath,
                    backupHashPath = result.BackupHashPath
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine(
                    $"Updated Addressables catalog ({result.CatalogFormat}) -> {result.OutputCatalogPath} " +
                    $"| Entries={result.UpdatedEntryCount} | CRC32={result.NewCrc32} | Size={result.NewBundleSize} " +
                    $"| CatalogHash={result.CatalogContentHash ?? "n/a"}");
                if (!string.IsNullOrEmpty(result.UpdatedBundleHash))
                {
                    stdout.WriteLine($"  BundleHash: {result.UpdatedBundleHash}");
                }
                if (!string.IsNullOrEmpty(result.OutputHashPath))
                {
                    stdout.WriteLine($"  OutputHash: {result.OutputHashPath}");
                }
                if (!string.IsNullOrEmpty(result.BackupCatalogPath))
                {
                    stdout.WriteLine($"  BackupCatalog: {result.BackupCatalogPath}");
                }
                if (!string.IsNullOrEmpty(result.BackupHashPath))
                {
                    stdout.WriteLine($"  BackupHash: {result.BackupHashPath}");
                }
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Addressables update cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            if (format == CommandOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    success = false,
                    error = ex.Message
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, "Addressables update failed"));
            }
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int EmitInspectError(TextWriter stdout, TextWriter stderr, CommandOutputFormat format, string catalogPath, string message)
    {
        if (format == CommandOutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                catalogPath,
                error = message
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
        }
        stderr.WriteLine($"Error inspecting Addressables catalog: {message}");
        return CliRunner.ExitRuntimeError;
    }

    private static bool TryParseFormat(string raw, TextWriter stderr, out CommandOutputFormat format)
    {
        if (string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase))
        {
            format = CommandOutputFormat.Json;
            return true;
        }
        if (string.Equals(raw, "text", StringComparison.OrdinalIgnoreCase))
        {
            format = CommandOutputFormat.Text;
            return true;
        }
        format = CommandOutputFormat.Text;
        stderr.WriteLine($"Error: unsupported --format '{raw}'. Supported: text, json.");
        return false;
    }

    private static bool IsBinaryCatalogHeader(ReadOnlySpan<byte> raw) =>
        raw.Length >= 4
        && BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

    private readonly record struct HashStatusInfo(
        bool Present,
        string Status,
        string? HashPath,
        string? ExpectedHash,
        string? ActualHash);

    private static byte[] ReadStreamToBytes(FileStream stream)
    {
        if (stream.Length > Array.MaxLength)
        {
            throw new InvalidDataException($"Binary catalog exceeds maximum in-memory byte array length ({stream.Length} bytes).");
        }

        byte[] buffer = new byte[(int)stream.Length];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static HashStatusInfo EvaluateHashFile(string catalogFullPath, ReadOnlySpan<byte> catalogBytes, string? explicitHashPath)
    {
        string expectedHash = AddressablesCatalogUpdater.ComputeCatalogHash(catalogBytes);
        return EvaluateHashFileCore(catalogFullPath, expectedHash, explicitHashPath);
    }

    private static HashStatusInfo EvaluateHashFile(string catalogFullPath, Stream catalogStream, string? explicitHashPath)
    {
        string expectedHash = Convert.ToHexStringLower(MD5.HashData(catalogStream));
        return EvaluateHashFileCore(catalogFullPath, expectedHash, explicitHashPath);
    }

    private static HashStatusInfo EvaluateHashFileCore(string catalogFullPath, string expectedHash, string? explicitHashPath)
    {
        string? targetHashPath = explicitHashPath;
        if (targetHashPath == null)
        {
            string candidate = Path.ChangeExtension(catalogFullPath, ".hash");
            if (!string.Equals(candidate, catalogFullPath, StringComparison.OrdinalIgnoreCase))
            {
                targetHashPath = candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(targetHashPath) || !File.Exists(targetHashPath))
        {
            return new HashStatusInfo(Present: false, Status: "missing", HashPath: targetHashPath, ExpectedHash: expectedHash, ActualHash: null);
        }

        string actualHash = File.ReadAllText(targetHashPath, Encoding.UTF8).Trim();
        bool matches = string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        return new HashStatusInfo(
            Present: true,
            Status: matches ? "valid" : "mismatch",
            HashPath: targetHashPath,
            ExpectedHash: expectedHash,
            ActualHash: actualHash);
    }
}
