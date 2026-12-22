#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Editing;
using AssetStudio.UseCases;

namespace AssetStudio.CLI;

public static class CliTransactionalEditCommands
{
    public const string ProbeCommand = "tx-probe";
    public const string RepackCommand = "tx-repack";
    public const string EditFieldCommand = "tx-edit-field";
    public const string EditTransformCommand = "tx-edit-transform";
    public const string VerifyCommand = "tx-verify";
    public const string RecoverCommand = "tx-recover";

    public const string ProbeUsage = "tx-probe <file> [--format text|json]";
    public const string RepackUsage = "tx-repack <file> [--output <copyPath> | --in-place --confirm] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--journal-dir <dir>] [--backup required|optional|disabled] [--format text|json]";
    public const string EditFieldUsage = "tx-edit-field <file> --path-id <id> --field <fieldPath> --value <value> [--type <typeTreeType>] [--file <serializedName>] [--output <copyPath> | --in-place --confirm] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--journal-dir <dir>] [--backup required|optional|disabled] [--format text|json]";
    public const string EditTransformUsage = "tx-edit-transform <file> --path-id <id> [--pos x,y,z] [--rot x,y,z,w] [--scale x,y,z] [--file <serializedName>] [--output <copyPath> | --in-place --confirm] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--journal-dir <dir>] [--backup required|optional|disabled] [--format text|json]";
    public const string VerifyUsage = "tx-verify <originalFile> <modifiedFile> [--no-op] [--expect-path-id <id>] [--format text|json]";
    public const string RecoverUsage = "tx-recover --journal-dir <dir> [--apply] [--format text|json]";

    private enum TxOutputFormat
    {
        Text = 0,
        Json = 1
    }

    private sealed class CommitTargetOptions
    {
        public string? OutputPath { get; set; }
        public bool InPlace { get; set; }
        public bool Confirm { get; set; }
        public UnityFsCompressionMode? Compression { get; set; }
        public string? JournalDir { get; set; }
        public TransactionBackupMode BackupMode { get; set; } = TransactionBackupMode.Required;
        public TxOutputFormat Format { get; set; } = TxOutputFormat.Text;
    }

    private static readonly JsonSerializerOptions TxJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        subArgs ??= Array.Empty<string>();
        exitCode = CliRunner.ExitSuccess;

        if (string.IsNullOrWhiteSpace(command) || !IsKnownCommand(command))
        {
            return false;
        }

        if (subArgs.Any(IsHelpToken))
        {
            TryPrintCommandHelp(command, stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        exitCode = command.ToLowerInvariant() switch
        {
            ProbeCommand => RunProbe(subArgs, stdout, stderr, cancellationToken),
            RepackCommand => RunRepack(subArgs, stdout, stderr, cancellationToken),
            EditFieldCommand => RunEditField(subArgs, stdout, stderr, cancellationToken),
            EditTransformCommand => RunEditTransform(subArgs, stdout, stderr, cancellationToken),
            VerifyCommand => RunVerify(subArgs, stdout, stderr, cancellationToken),
            RecoverCommand => RunRecover(subArgs, stdout, stderr, cancellationToken),
            _ => CliRunner.ExitInvalidArguments
        };

        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);

        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        switch (command.ToLowerInvariant())
        {
            case ProbeCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {ProbeUsage}");
                stdout.WriteLine("Probes container format (UnityFS v6-v9, UnityWeb/UnityRaw, Standalone, .splitN), compression, encryption reversibility, and the 11-dimension per-SerializedFile capability matrix.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  --format text|json                  Output format (default: text).");
                return true;

            case RepackCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {RepackUsage}");
                stdout.WriteLine("Performs a verified no-op container repack with independent post-write round-trip verification.");
                WriteCommonCommitHelp(stdout);
                return true;

            case EditFieldCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {EditFieldUsage}");
                stdout.WriteLine("Edits a TypeTree serialized field on an asset and independently verifies the full container round-trip.");
                stdout.WriteLine("Required options:");
                stdout.WriteLine("  --path-id <id>                      Target object PathID.");
                stdout.WriteLine("  --field <fieldPath>                 Dot/bracket TypeTree field path (e.g. m_LocalPosition.x or names[0]).");
                stdout.WriteLine("  --value <value>                     New scalar or string value.");
                stdout.WriteLine("Optional target selectors:");
                stdout.WriteLine("  --type <typeTreeType>               Expected TypeTree type assertion (e.g. float, int, string).");
                stdout.WriteLine("  --file <serializedName>             SerializedFile entry name inside a multi-file bundle.");
                WriteCommonCommitHelp(stdout);
                return true;

            case EditTransformCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {EditTransformUsage}");
                stdout.WriteLine("Edits Transform or RectTransform local position, rotation, and/or scale with independent round-trip verification.");
                stdout.WriteLine("Required options:");
                stdout.WriteLine("  --path-id <id>                      Target Transform/RectTransform PathID.");
                stdout.WriteLine("  --pos x,y,z                         New local position (finite floats).");
                stdout.WriteLine("  --rot x,y,z,w                       New local rotation quaternion (non-zero finite floats).");
                stdout.WriteLine("  --scale x,y,z                       New local scale (finite floats).");
                stdout.WriteLine("Optional target selectors:");
                stdout.WriteLine("  --file <serializedName>             SerializedFile entry name inside a multi-file bundle.");
                WriteCommonCommitHelp(stdout);
                return true;

            case VerifyCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {VerifyUsage}");
                stdout.WriteLine("Independently verifies a modified container against the original container via isolated AssetsManager loads.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  --no-op                             Require all objects and entries to match bit-for-bit.");
                stdout.WriteLine("  --expect-path-id <id>               PathID expected to have been modified (repeatable).");
                stdout.WriteLine("  --file <serializedName>             Optional SerializedFile name scope for --expect-path-id.");
                stdout.WriteLine("  --format text|json                  Output format (default: text).");
                return true;

            case RecoverCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {RecoverUsage}");
                stdout.WriteLine("Inspects write-ahead transaction journals and optionally recovers incomplete transactions from verified backups.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  --journal-dir <dir>                 Directory containing transaction journal files (required).");
                stdout.WriteLine("  --apply                             Apply automatic rollback recovery to incomplete journals.");
                stdout.WriteLine("  --format text|json                  Output format (default: text).");
                return true;

            default:
                return false;
        }
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine($"  AssetStudio.CLI {ProbeUsage}");
        writer.WriteLine($"  AssetStudio.CLI {RepackUsage}");
        writer.WriteLine($"  AssetStudio.CLI {EditFieldUsage}");
        writer.WriteLine($"  AssetStudio.CLI {EditTransformUsage}");
        writer.WriteLine($"  AssetStudio.CLI {VerifyUsage}");
        writer.WriteLine($"  AssetStudio.CLI {RecoverUsage}");
    }

    private static void WriteCommonCommitHelp(TextWriter stdout)
    {
        stdout.WriteLine("Commit target options (choose one):");
        stdout.WriteLine("  -o, --output <copyPath>             Write verified copy to a new file path.");
        stdout.WriteLine("  --in-place --confirm                Atomically replace the live target file via WAL transaction (requires --confirm).");
        stdout.WriteLine("Transaction & formatting options:");
        stdout.WriteLine("  --compression preserve|none|lzma|lz4|lz4hc|zstd  Container compression mode (default: preserve).");
        stdout.WriteLine("  --journal-dir <dir>                 Write-ahead journal directory for --in-place commits.");
        stdout.WriteLine("  --backup required|optional|disabled Backup retention mode for --in-place commits (default: required).");
        stdout.WriteLine("  --format text|json                  Output format (default: text).");
        stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
    }

    private static bool IsKnownCommand(string command) =>
        string.Equals(command, ProbeCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, RepackCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, EditFieldCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, EditTransformCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, VerifyCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, RecoverCommand, StringComparison.OrdinalIgnoreCase);

    private static bool IsHelpToken(string arg) =>
        string.Equals(arg, "--help", StringComparison.Ordinal)
        || string.Equals(arg, "-h", StringComparison.Ordinal)
        || string.Equals(arg, "-?", StringComparison.Ordinal);

    private static int RunProbe(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? filePath = null;
        TxOutputFormat format = TxOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{ProbeCommand}'.");
            }
            else if (filePath == null)
            {
                filePath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{ProbeCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{ProbeCommand}'.");
        }

        if (!TryValidatePathSyntax(filePath, "input file", stderr, out string fullPath))
        {
            return CliRunner.ExitInvalidArguments;
        }

        if (!File.Exists(fullPath))
        {
            stderr.WriteLine($"Error: input file does not exist: '{fullPath}'.");
            return CliRunner.ExitRuntimeError;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ContainerCapabilityProbe probe = TransactionalEditUseCases.ProbeContainer(fullPath);

            if (format == TxOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = 1,
                    command = ProbeCommand,
                    filePath = probe.FilePath,
                    exists = probe.Exists,
                    fileSizeBytes = probe.FileSizeBytes,
                    fileSha256 = probe.FileSha256,
                    storageKind = probe.StorageKind,
                    compressionKind = probe.CompressionKind,
                    supportedOutputCompressions = probe.SupportedOutputCompressions,
                    bundleFormatVersion = probe.BundleFormatVersion,
                    bundleSignature = probe.BundleSignature,
                    bundleUnityVersion = probe.BundleUnityVersion,
                    bundleUnityRevision = probe.BundleUnityRevision,
                    isLegacyContainer = probe.IsLegacyContainer,
                    isMultiLevelLegacyBundle = probe.IsMultiLevelLegacyBundle,
                    reEncryptProfileId = probe.ReEncryptProfileId,
                    isWritableContainer = probe.IsWritableContainer,
                    canNoOpRepack = probe.CanNoOpRepack,
                    diagnosticReason = probe.DiagnosticReason,
                    serializedFiles = probe.SerializedFiles.Select(static sf => new
                    {
                        fileName = sf.FileName,
                        unityVersion = sf.UnityVersion,
                        formatVersion = sf.FormatVersion,
                        targetPlatform = sf.TargetPlatform,
                        isLittleEndian = sf.IsLittleEndian,
                        endianness = sf.Endianness,
                        hasTypeTrees = sf.HasTypeTrees,
                        hasEmbeddedTypeTrees = sf.HasEmbeddedTypeTrees,
                        hasExternalOrLearnedSchemas = sf.HasExternalOrLearnedSchemas,
                        hasExternalResources = sf.HasExternalResources,
                        externalTypeTreeCount = sf.ExternalTypeTreeCount,
                        objectCount = sf.ObjectCount,
                        textAssetSupport = sf.TextAssetSupport,
                        transformSupport = sf.TransformSupport,
                        genericFieldSupport = sf.GenericFieldSupport,
                        monoBehaviourSupport = sf.MonoBehaviourSupport,
                        classCapabilities = sf.ClassCapabilities.Select(static c => new
                        {
                            className = c.DisplayName,
                            classId = (int)c.ClassId,
                            supportLevel = c.SupportLevel,
                            requiresTypeTree = c.RequiresTypeTree,
                            hasRequiredSchema = c.HasRequiredSchema,
                            supportsExternalResources = c.SupportsExternalResources,
                            reason = c.Reason,
                            invariantRequirements = c.InvariantRequirements
                        }).ToArray()
                    }).ToArray()
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, TxJsonOptions));
            }
            else
            {
                stdout.WriteLine(probe.Summary);
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Probe cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error probing '{filePath}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunRepack(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? filePath = null;
        var commitOpts = new CommitTargetOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (TryParseCommonCommitOption(args, ref i, arg, commitOpts, stderr, out int? optionError))
            {
                if (optionError.HasValue)
                {
                    return optionError.Value;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{RepackCommand}'.");
            }
            else if (filePath == null)
            {
                filePath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{RepackCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{RepackCommand}'.");
        }

        if (!TryValidateCommitTargetOptions(RepackCommand, filePath, commitOpts, stderr, out string fullInputPath, out string? fullOutputPath, out string? fullJournalDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        return ExecuteStagedCommit(
            RepackCommand,
            fullInputPath,
            Array.Empty<TransactionalEditOperation>(),
            commitOpts,
            fullOutputPath,
            fullJournalDir,
            stdout,
            stderr,
            cancellationToken);
    }

    private static int RunEditField(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? filePath = null;
        long? pathId = null;
        string? fieldPath = null;
        string? valueText = null;
        string? typeTreeType = null;
        string? serializedFileName = null;
        var commitOpts = new CommitTargetOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--path-id", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawId)
                    || !long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                {
                    return CliRunner.InvalidArg(stderr, "Invalid --path-id value.");
                }

                pathId = parsedId;
            }
            else if (string.Equals(arg, "--field", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out fieldPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--value", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out valueText))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--type", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out typeTreeType))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--file", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out serializedFileName))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (TryParseCommonCommitOption(args, ref i, arg, commitOpts, stderr, out int? optionError))
            {
                if (optionError.HasValue)
                {
                    return optionError.Value;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{EditFieldCommand}'.");
            }
            else if (filePath == null)
            {
                filePath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{EditFieldCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{EditFieldCommand}'.");
        }

        if (!pathId.HasValue)
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --path-id <id> option for '{EditFieldCommand}'.");
        }

        if (string.IsNullOrWhiteSpace(fieldPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --field <fieldPath> option for '{EditFieldCommand}'.");
        }

        if (valueText == null)
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --value <value> option for '{EditFieldCommand}'.");
        }

        if (!TryValidateCommitTargetOptions(EditFieldCommand, filePath, commitOpts, stderr, out string fullInputPath, out string? fullOutputPath, out string? fullJournalDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        TransactionalEditOperation op = TransactionalEditOperation.GenericSerializedField(
            pathId: pathId.Value,
            fieldPath: fieldPath,
            valueText: valueText,
            expectedTypeTreeType: typeTreeType,
            serializedFileName: serializedFileName);

        return ExecuteStagedCommit(
            EditFieldCommand,
            fullInputPath,
            new[] { op },
            commitOpts,
            fullOutputPath,
            fullJournalDir,
            stdout,
            stderr,
            cancellationToken);
    }

    private static int RunEditTransform(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? filePath = null;
        long? pathId = null;
        Vector3? localPos = null;
        Quaternion? localRot = null;
        Vector3? localScale = null;
        string? serializedFileName = null;
        var commitOpts = new CommitTargetOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--path-id", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawId)
                    || !long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                {
                    return CliRunner.InvalidArg(stderr, "Invalid --path-id value.");
                }

                pathId = parsedId;
            }
            else if (string.Equals(arg, "--pos", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawPos)
                    || !TryParseVector3(rawPos!, "--pos", stderr, out Vector3 parsedPos))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                localPos = parsedPos;
            }
            else if (string.Equals(arg, "--rot", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawRot)
                    || !TryParseQuaternion(rawRot!, "--rot", stderr, out Quaternion parsedRot))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                localRot = parsedRot;
            }
            else if (string.Equals(arg, "--scale", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawScale)
                    || !TryParseVector3(rawScale!, "--scale", stderr, out Vector3 parsedScale))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                localScale = parsedScale;
            }
            else if (string.Equals(arg, "--file", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out serializedFileName))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (TryParseCommonCommitOption(args, ref i, arg, commitOpts, stderr, out int? optionError))
            {
                if (optionError.HasValue)
                {
                    return optionError.Value;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{EditTransformCommand}'.");
            }
            else if (filePath == null)
            {
                filePath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{EditTransformCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{EditTransformCommand}'.");
        }

        if (!pathId.HasValue)
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --path-id <id> option for '{EditTransformCommand}'.");
        }

        if (!localPos.HasValue && !localRot.HasValue && !localScale.HasValue)
        {
            return CliRunner.InvalidArg(stderr, $"At least one of --pos, --rot, or --scale is required for '{EditTransformCommand}'.");
        }

        if (!TryValidateCommitTargetOptions(EditTransformCommand, filePath, commitOpts, stderr, out string fullInputPath, out string? fullOutputPath, out string? fullJournalDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        var spec = new TransformEditSpec
        {
            LocalPosition = localPos,
            LocalRotation = localRot,
            LocalScale = localScale
        };

        TransactionalEditOperation op = TransactionalEditOperation.ModifyTransform(
            pathId: pathId.Value,
            spec: spec,
            serializedFileName: serializedFileName);

        return ExecuteStagedCommit(
            EditTransformCommand,
            fullInputPath,
            new[] { op },
            commitOpts,
            fullOutputPath,
            fullJournalDir,
            stdout,
            stderr,
            cancellationToken);
    }

    private static int RunVerify(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? originalFile = null;
        string? modifiedFile = null;
        bool isNoOp = false;
        string? serializedFileFilter = null;
        var expectedPathIds = new List<long>();
        TxOutputFormat format = TxOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--no-op", StringComparison.Ordinal))
            {
                isNoOp = true;
            }
            else if (string.Equals(arg, "--expect-path-id", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawId)
                    || !long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                {
                    return CliRunner.InvalidArg(stderr, "Invalid --expect-path-id value.");
                }

                expectedPathIds.Add(parsedId);
            }
            else if (string.Equals(arg, "--file", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out serializedFileFilter))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{VerifyCommand}'.");
            }
            else if (originalFile == null)
            {
                originalFile = arg;
            }
            else if (modifiedFile == null)
            {
                modifiedFile = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{VerifyCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(originalFile) || string.IsNullOrWhiteSpace(modifiedFile))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <originalFile> <modifiedFile> arguments for '{VerifyCommand}'.");
        }

        if (isNoOp && expectedPathIds.Count > 0)
        {
            return CliRunner.InvalidArg(stderr, "--no-op cannot be combined with --expect-path-id.");
        }

        if (!TryValidatePathSyntax(originalFile, "original file", stderr, out string fullOrigPath)
            || !TryValidatePathSyntax(modifiedFile, "modified file", stderr, out string fullModPath))
        {
            return CliRunner.ExitInvalidArguments;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<EditedObjectExpectation>? expectations = expectedPathIds.Count > 0
                ? expectedPathIds
                    .Distinct()
                    .Select(id => new EditedObjectExpectation
                    {
                        SerializedFileName = string.IsNullOrWhiteSpace(serializedFileFilter) ? null : serializedFileFilter.Trim(),
                        PathId = id,
                        ExpectedClassId = ClassIDType.UnknownType
                    })
                    .ToArray()
                : null;

            EditRoundTripVerificationReport report = TransactionalEditUseCases.VerifyRoundTrip(
                fullOrigPath,
                fullModPath,
                isNoOp: isNoOp,
                expectations: expectations);

            if (format == TxOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = 1,
                    command = VerifyCommand,
                    passed = report.Passed,
                    isNoOpVerification = report.IsNoOpVerification,
                    originalFilePath = report.OriginalFilePath,
                    writtenFilePath = report.WrittenFilePath,
                    originalSerializedFileCount = report.OriginalSerializedFileCount,
                    writtenSerializedFileCount = report.WrittenSerializedFileCount,
                    bundleDirectoryNodesVerified = report.BundleDirectoryNodesVerified,
                    untouchedNonSerializedEntriesVerified = report.UntouchedNonSerializedEntriesVerified,
                    totalObjectsVerified = report.TotalObjectsVerified,
                    untouchedObjectsVerified = report.UntouchedObjectsVerified,
                    editedObjectsVerified = report.EditedObjectsVerified,
                    untouchedPPtrReferencesVerified = report.UntouchedPPtrReferencesVerified,
                    editedObjectDetails = report.EditedObjectDetails,
                    issues = report.Issues
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, TxJsonOptions));
            }
            else
            {
                stdout.WriteLine(report.ToSummaryString());
                if (!report.Passed)
                {
                    stderr.WriteLine($"Error: round-trip verification failed with {report.Issues.Count} issue(s).");
                }
            }

            return report.Passed ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Verification cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error verifying round-trip: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunRecover(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? journalDir = null;
        bool applyRecovery = false;
        TxOutputFormat format = TxOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--journal-dir", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out journalDir))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--apply", StringComparison.Ordinal))
            {
                applyRecovery = true;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{RecoverCommand}'.");
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{RecoverCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(journalDir))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --journal-dir <dir> option for '{RecoverCommand}'.");
        }

        if (!TryValidatePathSyntax(journalDir, "journal directory", stderr, out string fullJournalDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            JournalInspectionAndRecoveryResult result = TransactionalEditUseCases
                .InspectAndRecoverJournalsAsync(fullJournalDir, applyRecovery, cancellationToken)
                .GetAwaiter()
                .GetResult();

            if (format == TxOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = 1,
                    command = RecoverCommand,
                    journalRootDirectory = result.JournalRootDirectory,
                    directoryExists = result.DirectoryExists,
                    recoveryApplied = result.RecoveryApplied,
                    totalJournalCount = result.TotalJournalCount,
                    terminalJournalCount = result.TerminalJournalCount,
                    incompleteJournalCount = result.IncompleteJournalCount,
                    corruptedJournalCount = result.CorruptedJournalCount,
                    summary = result.Summary,
                    journals = result.Journals,
                    recoveryReport = result.RecoveryReport
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, TxJsonOptions));
            }
            else
            {
                stdout.WriteLine(result.Summary);
                foreach (JournalInspectionItem item in result.Journals)
                {
                    string stateLabel = item.IsCorrupted ? "Corrupted" : item.State?.ToString() ?? "Unknown";
                    stdout.WriteLine($"  - {item.TransactionId} [{stateLabel}] entries={item.EntryCount} file={item.JournalFilePath}");
                    if (!string.IsNullOrWhiteSpace(item.FailureReason))
                    {
                        stdout.WriteLine($"      reason: {item.FailureReason}");
                    }

                    if (!string.IsNullOrWhiteSpace(item.ReadError))
                    {
                        stdout.WriteLine($"      readError: {item.ReadError}");
                    }

                    foreach (string instr in item.ManualRecoveryInstructions)
                    {
                        stdout.WriteLine($"      manualRecovery: {instr}");
                    }
                }
            }

            if (applyRecovery && result.RecoveryReport != null && result.RecoveryReport.HasManualRecoveryRequired)
            {
                if (format == TxOutputFormat.Text)
                {
                    stderr.WriteLine($"Error: {result.RecoveryReport.RecoveryRequiredCount} transaction(s) require manual recovery.");
                }

                return result.RecoveryReport.RecoveredCount > 0
                    ? CliRunner.ExitPartialFailure
                    : CliRunner.ExitRuntimeError;
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Journal recovery cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, $"Error inspecting/recovering journals in '{journalDir}'"));
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int ExecuteStagedCommit(
        string commandName,
        string fullInputPath,
        IReadOnlyList<TransactionalEditOperation> operations,
        CommitTargetOptions commitOpts,
        string? fullOutputPath,
        string? fullJournalDir,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(fullInputPath))
        {
            stderr.WriteLine($"Error: input file does not exist: '{fullInputPath}'.");
            return CliRunner.ExitRuntimeError;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using TransactionalEditPreview preview = TransactionalEditUseCases.StageAndPreviewEdits(
                fullInputPath,
                operations,
                commitOpts.Compression);

            cancellationToken.ThrowIfCancellationRequested();
            TransactionalEditCommitResult commitResult;
            if (commitOpts.InPlace)
            {
                string effectiveJournalDir = fullJournalDir
                    ?? Path.Combine(Path.GetDirectoryName(fullInputPath)!, ".assetstudio-tx");
                commitResult = TransactionalEditUseCases
                    .CommitTransactionalInPlaceAsync(
                        preview,
                        effectiveJournalDir,
                        commitOpts.BackupMode,
                        faultInjector: null,
                        cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            else
            {
                commitResult = TransactionalEditUseCases.CommitVerifiedCopy(
                    preview,
                    fullOutputPath!,
                    cancellationToken);
            }

            WriteCommitOutput(commandName, preview, commitResult, commitOpts.Format, stdout, stderr);
            return commitResult.IsSuccess ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine($"Command '{commandName}' cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, $"Error running '{commandName}'"));
            return CliRunner.ExitRuntimeError;
        }
    }

    private static void WriteCommitOutput(
        string commandName,
        TransactionalEditPreview preview,
        TransactionalEditCommitResult commitResult,
        TxOutputFormat format,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (format == TxOutputFormat.Json)
        {
            EditRoundTripVerificationReport? vr = commitResult.VerificationReport;
            var payload = new
            {
                schemaVersion = 1,
                command = commandName,
                isSuccess = commitResult.IsSuccess,
                isInPlace = commitResult.IsInPlace,
                sourceFilePath = commitResult.SourceFilePath,
                targetFilePath = commitResult.TargetFilePath,
                sourceSha256 = preview.SourceFingerprint.Sha256,
                targetSha256 = commitResult.TargetSha256,
                sourceByteLength = preview.SourceFingerprint.Length,
                targetByteLength = commitResult.TargetByteLength,
                byteSizeDelta = preview.ByteSizeDelta,
                appliedCommandCount = preview.AppliedCommandCount,
                appliedCompression = preview.AppliedCompression,
                reEncryptedProfileId = preview.ReEncryptedProfileId,
                writtenSidecarPaths = commitResult.WrittenSidecarPaths,
                journalPath = commitResult.JournalPath,
                backupDirectory = commitResult.BackupDirectory,
                transactionStatus = commitResult.TransactionResult?.Status,
                failureReason = commitResult.FailureReason,
                verification = vr == null
                    ? null
                    : new
                    {
                        passed = vr.Passed,
                        isNoOpVerification = vr.IsNoOpVerification,
                        originalSerializedFileCount = vr.OriginalSerializedFileCount,
                        writtenSerializedFileCount = vr.WrittenSerializedFileCount,
                        bundleDirectoryNodesVerified = vr.BundleDirectoryNodesVerified,
                        untouchedNonSerializedEntriesVerified = vr.UntouchedNonSerializedEntriesVerified,
                        totalObjectsVerified = vr.TotalObjectsVerified,
                        untouchedObjectsVerified = vr.UntouchedObjectsVerified,
                        editedObjectsVerified = vr.EditedObjectsVerified,
                        untouchedPPtrReferencesVerified = vr.UntouchedPPtrReferencesVerified,
                        editedObjectDetails = vr.EditedObjectDetails,
                        issues = vr.Issues
                    }
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, TxJsonOptions));
            return;
        }

        string modeLabel = commitResult.IsInPlace ? "in-place transaction" : "verified copy";
        stdout.WriteLine($"{commandName} ({modeLabel}): {(commitResult.IsSuccess ? "SUCCEEDED" : "FAILED")}");
        stdout.WriteLine($"  Source:      {commitResult.SourceFilePath} ({preview.SourceFingerprint.Length} bytes, sha256={preview.SourceFingerprint.Sha256})");
        stdout.WriteLine($"  Target:      {commitResult.TargetFilePath} ({commitResult.TargetByteLength} bytes, sha256={commitResult.TargetSha256 ?? "<none>"})");
        stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Delta:       {preview.ByteSizeDelta:+#;-#;0} bytes | Commands: {preview.AppliedCommandCount}"));

        if (preview.AppliedCompression.HasValue)
        {
            stdout.WriteLine($"  Compression: {preview.AppliedCompression.Value}");
        }

        if (!string.IsNullOrEmpty(commitResult.JournalPath))
        {
            stdout.WriteLine($"  Journal:     {commitResult.JournalPath}");
        }

        if (!string.IsNullOrEmpty(commitResult.BackupDirectory))
        {
            stdout.WriteLine($"  Backup:      {commitResult.BackupDirectory}");
        }

        if (commitResult.VerificationReport != null)
        {
            stdout.WriteLine($"  {commitResult.VerificationReport.ToSummaryString()}");
        }

        if (!commitResult.IsSuccess && !string.IsNullOrWhiteSpace(commitResult.FailureReason))
        {
            stderr.WriteLine($"Error: {commitResult.FailureReason}");
        }
    }

    private static bool TryParseCommonCommitOption(
        string[] args,
        ref int index,
        string arg,
        CommitTargetOptions options,
        TextWriter stderr,
        out int? errorExitCode)
    {
        errorExitCode = null;

        if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, arg, stderr, out string? val))
            {
                errorExitCode = CliRunner.ExitInvalidArguments;
                return true;
            }

            options.OutputPath = val;
            return true;
        }

        if (string.Equals(arg, "--in-place", StringComparison.Ordinal))
        {
            options.InPlace = true;
            return true;
        }

        if (string.Equals(arg, "--confirm", StringComparison.Ordinal))
        {
            options.Confirm = true;
            return true;
        }

        if (string.Equals(arg, "--compression", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, arg, stderr, out string? rawComp)
                || !TryParseCompression(rawComp!, stderr, out UnityFsCompressionMode? parsedComp))
            {
                errorExitCode = CliRunner.ExitInvalidArguments;
                return true;
            }

            options.Compression = parsedComp;
            return true;
        }

        if (string.Equals(arg, "--journal-dir", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, arg, stderr, out string? val))
            {
                errorExitCode = CliRunner.ExitInvalidArguments;
                return true;
            }

            options.JournalDir = val;
            return true;
        }

        if (string.Equals(arg, "--backup", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, arg, stderr, out string? rawBackup)
                || !TryParseBackupMode(rawBackup!, stderr, out TransactionBackupMode parsedBackup))
            {
                errorExitCode = CliRunner.ExitInvalidArguments;
                return true;
            }

            options.BackupMode = parsedBackup;
            return true;
        }

        if (string.Equals(arg, "--format", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, arg, stderr, out string? rawFmt)
                || !TryParseFormat(rawFmt!, stderr, out TxOutputFormat parsedFmt))
            {
                errorExitCode = CliRunner.ExitInvalidArguments;
                return true;
            }

            options.Format = parsedFmt;
            return true;
        }

        return false;
    }

    private static bool TryValidateCommitTargetOptions(
        string commandName,
        string rawInputPath,
        CommitTargetOptions options,
        TextWriter stderr,
        out string fullInputPath,
        out string? fullOutputPath,
        out string? fullJournalDir)
    {
        fullInputPath = string.Empty;
        fullOutputPath = null;
        fullJournalDir = null;

        if (!TryValidatePathSyntax(rawInputPath, "input file", stderr, out fullInputPath))
        {
            return false;
        }

        if (options.InPlace && !options.Confirm)
        {
            stderr.WriteLine($"Error: '{commandName}' with --in-place modifies the live target file directly and requires explicit --confirm.");
            return false;
        }

        if (options.Confirm && !options.InPlace)
        {
            stderr.WriteLine($"Error: --confirm can only be used together with --in-place in '{commandName}'.");
            return false;
        }

        bool hasOutput = !string.IsNullOrWhiteSpace(options.OutputPath);
        if (options.InPlace && hasOutput)
        {
            stderr.WriteLine($"Error: --output and --in-place are mutually exclusive in '{commandName}'.");
            return false;
        }

        if (!options.InPlace && !hasOutput)
        {
            stderr.WriteLine($"Error: '{commandName}' requires either --output <copyPath> or --in-place --confirm.");
            return false;
        }

        if (hasOutput)
        {
            if (!TryValidatePathSyntax(options.OutputPath!, "output file", stderr, out string validatedOut))
            {
                return false;
            }

            fullOutputPath = validatedOut;
        }

        if (!string.IsNullOrWhiteSpace(options.JournalDir))
        {
            if (!TryValidatePathSyntax(options.JournalDir!, "journal directory", stderr, out string validatedJournal))
            {
                return false;
            }

            fullJournalDir = validatedJournal;
        }

        return true;
    }

    private static bool TryParseFormat(string raw, TextWriter stderr, out TxOutputFormat format)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "text":
                format = TxOutputFormat.Text;
                return true;
            case "json":
                format = TxOutputFormat.Json;
                return true;
            default:
                format = TxOutputFormat.Text;
                stderr.WriteLine($"Error: unsupported format '{raw}'. Supported: text, json.");
                return false;
        }
    }

    private static bool TryParseCompression(string raw, TextWriter stderr, out UnityFsCompressionMode? mode)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            mode = null;
            stderr.WriteLine("Error: empty --compression value. Supported: preserve, none, lzma, lz4, lz4hc, zstd.");
            return false;
        }

        if (CliEditTarget.TryParseCompressionOption(raw, out mode))
        {
            return true;
        }

        stderr.WriteLine($"Error: unsupported --compression value '{raw}'. Supported: preserve, none, lzma, lz4, lz4hc, zstd.");
        return false;
    }

    private static bool TryParseBackupMode(string raw, TextWriter stderr, out TransactionBackupMode mode)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "required":
                mode = TransactionBackupMode.Required;
                return true;
            case "optional":
                mode = TransactionBackupMode.Optional;
                return true;
            case "disabled":
                mode = TransactionBackupMode.Disabled;
                return true;
            default:
                mode = TransactionBackupMode.Required;
                stderr.WriteLine($"Error: unsupported --backup value '{raw}'. Supported: required, optional, disabled.");
                return false;
        }
    }

    private static bool TryParseVector3(string raw, string optionName, TextWriter stderr, out Vector3 value)
    {
        value = default;
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)
            || !float.IsFinite(x)
            || !float.IsFinite(y)
            || !float.IsFinite(z))
        {
            stderr.WriteLine($"Error: invalid {optionName} value '{raw}'. Expected three finite comma-separated numbers (x,y,z).");
            return false;
        }

        value = new Vector3(x, y, z);
        return true;
    }

    private static bool TryParseQuaternion(string raw, string optionName, TextWriter stderr, out Quaternion value)
    {
        value = default;
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4
            || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)
            || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float w)
            || !float.IsFinite(x)
            || !float.IsFinite(y)
            || !float.IsFinite(z)
            || !float.IsFinite(w))
        {
            stderr.WriteLine($"Error: invalid {optionName} value '{raw}'. Expected four finite comma-separated numbers (x,y,z,w).");
            return false;
        }

        float normSq = x * x + y * y + z * z + w * w;
        if (normSq <= 1e-12f)
        {
            stderr.WriteLine($"Error: invalid {optionName} value '{raw}'. Quaternion cannot have zero length.");
            return false;
        }

        value = new Quaternion(x, y, z, w);
        return true;
    }

    private static bool TryValidatePathSyntax(
        string rawPath,
        string role,
        TextWriter stderr,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            stderr.WriteLine($"Error: {role} path cannot be empty.");
            return false;
        }

        for (int i = 0; i < rawPath.Length; i++)
        {
            char ch = rawPath[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                stderr.WriteLine($"Error: {role} path contains control characters.");
                return false;
            }
        }

        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            stderr.WriteLine($"Error: invalid {role} path '{rawPath}': {ex.Message}");
            return false;
        }

        string fileName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrEmpty(fileName) && SafePathValidator.IsWindowsReservedDeviceName(fileName))
        {
            stderr.WriteLine($"Error: {role} path '{rawPath}' uses reserved device name '{fileName}'.");
            return false;
        }

        return true;
    }
}
