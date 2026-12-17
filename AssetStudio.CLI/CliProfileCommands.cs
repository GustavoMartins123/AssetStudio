#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Profiles;

namespace AssetStudio.CLI;

public static class CliProfileCommands
{
    private enum OutputFormat
    {
        Text = 0,
        Json = 1,
        Ndjson = 2
    }

    private static readonly JsonSerializerOptions ProfileJsonOptions = new()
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
        exitCode = (int)CliExitCode.Success;
        if (!string.Equals(command, "profiles", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        subArgs ??= Array.Empty<string>();

        if (subArgs.Length == 0)
        {
            stderr.WriteLine("Error: missing 'profiles' subcommand. Expected: list, inspect, validate, or test.");
            PrintHelp(stderr);
            exitCode = (int)CliExitCode.InvalidArguments;
            return true;
        }

        string action = subArgs[0];
        string[] actionArgs = subArgs.Skip(1).ToArray();

        if (IsHelpToken(action) || string.Equals(action, "help", StringComparison.OrdinalIgnoreCase) || actionArgs.Any(IsHelpToken))
        {
            PrintHelp(stdout);
            exitCode = (int)CliExitCode.Success;
            return true;
        }

        try
        {
            exitCode = action.ToLowerInvariant() switch
            {
                "list" => RunList(actionArgs, stdout, stderr, cancellationToken),
                "inspect" => RunInspect(actionArgs, stdout, stderr, cancellationToken),
                "validate" => RunValidate(actionArgs, stdout, stderr, cancellationToken),
                "test" => RunTest(actionArgs, stdout, stderr, cancellationToken),
                _ => InvalidUsage(stderr, $"Unknown 'profiles' subcommand '{action}'. Expected: list, inspect, validate, or test.")
            };
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Cancelled.");
            exitCode = (int)CliExitCode.Cancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            exitCode = (int)CliExitCode.RuntimeError;
        }

        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (!string.Equals(command, "profiles", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        PrintHelp(stdout);
        return true;
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine("  AssetStudio.CLI profiles <list|inspect|validate|test> [options]");
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI profiles - Inspect, validate, and probe declarative external game-variant profiles");
        writer.WriteLine("Usage:");
        writer.WriteLine("  AssetStudio.CLI profiles list [--dir <path>] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI profiles inspect <profileId-or-file> [--dir <path>] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI profiles validate <profile.json> [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI profiles test <profile.json|profileId> --input <file> [--dir <path>] [--format text|json|ndjson]");
    }

    private static int RunList(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var dirs = new List<string>();
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return (int)CliExitCode.InvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--json")
            {
                format = OutputFormat.Json;
            }
            else
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'profiles list'.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (dirs.Count == 0)
        {
            dirs.Add(ExternalVariantProfileRegistry.GetDefaultProfilesDirectory());
        }

        var registry = new ExternalVariantProfileRegistry();
        var loadDiagnostics = new List<ExternalVariantProfileDiagnostic>();

        for (int i = 0; i < dirs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ExternalVariantProfileValidationResult> loaded = registry.LoadFromDirectory(dirs[i]);
            for (int r = 0; r < loaded.Count; r++)
            {
                if (!loaded[r].IsValid)
                {
                    loadDiagnostics.AddRange(loaded[r].Diagnostics);
                }
            }
        }

        IReadOnlyList<RegisteredExternalVariantProfile> profiles = registry.GetAll();

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "profiles list",
                count = profiles.Count,
                directories = dirs.Select(static d => Path.GetFullPath(d).Replace('\\', '/')).ToArray(),
                profiles = profiles.Select(ToSummaryDto).ToArray(),
                diagnostics = loadDiagnostics
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, ProfileJsonOptions));
            return (int)CliExitCode.Success;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            for (int i = 0; i < profiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("profile", ToSummaryDto(profiles[i]));
            }
            for (int i = 0; i < loadDiagnostics.Count; i++)
            {
                writer.WriteRecord("diagnostic", loadDiagnostics[i]);
            }
            writer.WriteSummary(
                new
                {
                    count = profiles.Count,
                    diagnosticCount = loadDiagnostics.Count
                },
                command: "profiles list",
                status: "Completed",
                exitCode: (int)CliExitCode.Success);
            return (int)CliExitCode.Success;
        }

        if (profiles.Count == 0)
        {
            stdout.WriteLine("No external variant profiles discovered.");
            return (int)CliExitCode.Success;
        }

        stdout.WriteLine($"Discovered {profiles.Count} profile(s):");
        for (int i = 0; i < profiles.Count; i++)
        {
            ExternalVariantProfile p = profiles[i].Profile;
            string algo = p.StreamTransform?.Algorithm ?? "none";
            stdout.WriteLine($"  {p.Id}  v{p.Version}  enabled={p.Enabled}  priority={p.Priority}  algorithm={algo}  name={p.Name}");
        }

        return (int)CliExitCode.Success;
    }

    private static int RunInspect(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? target = null;
        var dirs = new List<string>();
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return (int)CliExitCode.InvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--json")
            {
                format = OutputFormat.Json;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'profiles inspect'.");
            }
            else if (target is null)
            {
                target = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'profiles inspect'.");
            }
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return InvalidUsage(stderr, "Missing required <profileId-or-file> argument for 'profiles inspect'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!TryResolveProfile(target, dirs, out RegisteredExternalVariantProfile? resolved, out CliExitCode resolveExit, out string? error))
        {
            stderr.WriteLine($"Error: {error}");
            return (int)resolveExit;
        }

        object dto = ToDetailedDto(resolved!);
        if (format == OutputFormat.Json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(dto, ProfileJsonOptions));
            return (int)CliExitCode.Success;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            writer.WriteRecord("profile", dto);
            writer.WriteSummary(
                new { profileId = resolved!.Profile.Id, isValid = resolved.Validation.IsValid },
                command: "profiles inspect",
                status: "Completed",
                exitCode: (int)CliExitCode.Success);
            return (int)CliExitCode.Success;
        }

        ExternalVariantProfile p = resolved!.Profile;
        stdout.WriteLine($"Profile ID:    {p.Id}");
        stdout.WriteLine($"Name:          {p.Name}");
        stdout.WriteLine($"Version:       {p.Version}");
        stdout.WriteLine($"SchemaVersion: {p.SchemaVersion}");
        stdout.WriteLine($"Enabled:       {p.Enabled}");
        stdout.WriteLine($"Priority:      {p.Priority}");
        if (!string.IsNullOrWhiteSpace(p.Description))
        {
            stdout.WriteLine($"Description:   {p.Description}");
        }
        if (p.StreamTransform is not null)
        {
            stdout.WriteLine($"Algorithm:     {p.StreamTransform.Algorithm}");
            stdout.WriteLine($"OffsetShift:   {p.StreamTransform.OffsetShift}");
            if (p.StreamTransform.HeaderMask is not null)
            {
                stdout.WriteLine($"HeaderMask:    {p.StreamTransform.HeaderMask.Type} (length={p.StreamTransform.HeaderMask.Length}, applyBeforeCipher={p.StreamTransform.HeaderMask.ApplyBeforeCipher})");
            }
        }
        if (p.CompressionRules is not null)
        {
            stdout.WriteLine($"Compression:   hint={p.CompressionRules.DefaultBlockHint ?? "(default)"}, customSig={p.CompressionRules.CustomBundleSignature ?? "(standard)"}");
        }
        if (p.TypeTreeOverrides is { Count: > 0 })
        {
            stdout.WriteLine($"TypeTrees:     {string.Join(", ", p.TypeTreeOverrides)}");
        }
        if (p.AddressablesCatalog is not null)
        {
            stdout.WriteLine($"Catalog:       layout={p.AddressablesCatalog.LayoutHint}, path={p.AddressablesCatalog.CatalogPath ?? "(auto)"}");
        }

        return (int)CliExitCode.Success;
    }

    private static int RunValidate(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? profileFile = null;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--json")
            {
                format = OutputFormat.Json;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'profiles validate'.");
            }
            else if (profileFile is null)
            {
                profileFile = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'profiles validate'.");
            }
        }

        if (string.IsNullOrWhiteSpace(profileFile))
        {
            return InvalidUsage(stderr, "Missing required <profile.json> argument for 'profiles validate'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullPath = Path.GetFullPath(profileFile);
        if (!File.Exists(fullPath))
        {
            stderr.WriteLine($"Error: profile file does not exist: '{profileFile}'.");
            return (int)CliExitCode.InputNotFound;
        }

        ExternalVariantProfileValidationResult validation;
        ExternalVariantProfile? parsed = null;
        try
        {
            parsed = ExternalVariantProfile.LoadFromFile(fullPath);
            validation = parsed.Validate(Path.GetDirectoryName(fullPath));
        }
        catch (Exception ex)
        {
            validation = new ExternalVariantProfileValidationResult(
                false,
                string.Empty,
                new[]
                {
                    new ExternalVariantProfileDiagnostic(
                        "PROFILE_PARSE_ERROR",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        ex.Message)
                });
        }

        CliExitCode exitCode = validation.IsValid ? CliExitCode.Success : CliExitCode.RuntimeError;

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "profiles validate",
                filePath = fullPath.Replace('\\', '/'),
                profileId = validation.ProfileId,
                isValid = validation.IsValid,
                profileSchemaVersion = parsed?.SchemaVersion,
                diagnosticCount = validation.Diagnostics.Count,
                diagnostics = validation.Diagnostics
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, ProfileJsonOptions));
            return (int)exitCode;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            for (int i = 0; i < validation.Diagnostics.Count; i++)
            {
                writer.WriteRecord("diagnostic", validation.Diagnostics[i]);
            }
            writer.WriteSummary(
                new
                {
                    filePath = fullPath.Replace('\\', '/'),
                    profileId = validation.ProfileId,
                    isValid = validation.IsValid,
                    diagnosticCount = validation.Diagnostics.Count
                },
                command: "profiles validate",
                status: validation.IsValid ? "Valid" : "Invalid",
                exitCode: (int)exitCode);
            return (int)exitCode;
        }

        stdout.WriteLine($"Profile validation: {(validation.IsValid ? "VALID" : "INVALID")} ({fullPath})");
        if (!string.IsNullOrWhiteSpace(validation.ProfileId))
        {
            stdout.WriteLine($"  Profile ID: {validation.ProfileId}");
        }
        for (int i = 0; i < validation.Diagnostics.Count; i++)
        {
            ExternalVariantProfileDiagnostic diag = validation.Diagnostics[i];
            stdout.WriteLine($"  [{diag.Severity}] {diag.Code}: {diag.Message}");
        }

        return (int)exitCode;
    }

    private static int RunTest(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? profileTarget = null;
        string? inputFile = null;
        var dirs = new List<string>();
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--input" || arg == "-i")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out inputFile)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return (int)CliExitCode.InvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--json")
            {
                format = OutputFormat.Json;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'profiles test'.");
            }
            else if (profileTarget is null)
            {
                profileTarget = arg;
            }
            else if (inputFile is null)
            {
                inputFile = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'profiles test'.");
            }
        }

        if (string.IsNullOrWhiteSpace(profileTarget))
        {
            return InvalidUsage(stderr, "Missing required <profile.json|profileId> argument for 'profiles test'.");
        }

        if (string.IsNullOrWhiteSpace(inputFile))
        {
            return InvalidUsage(stderr, "Missing required --input <file> argument for 'profiles test'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullInput = Path.GetFullPath(inputFile);
        if (!File.Exists(fullInput))
        {
            stderr.WriteLine($"Error: input file does not exist: '{inputFile}'.");
            return (int)CliExitCode.InputNotFound;
        }

        if (!TryResolveProfile(profileTarget, dirs, out RegisteredExternalVariantProfile? resolved, out CliExitCode resolveExit, out string? resolveError))
        {
            stderr.WriteLine($"Error: {resolveError}");
            return (int)resolveExit;
        }

        ExternalVariantProfileProbeResult probe = ExternalVariantProfileRegistry.ProbeFile(
            resolved!.Profile,
            fullInput,
            resolved.ProfileRootDirectory);

        CliExitCode exitCode = probe.Matched ? CliExitCode.Success : CliExitCode.RuntimeError;

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "profiles test",
                profileId = probe.ProfileId,
                inputPath = probe.InputPath.Replace('\\', '/'),
                matched = probe.Matched,
                headerKind = probe.HeaderKind,
                bundleSignature = probe.BundleSignature,
                bundleVersion = probe.BundleVersion,
                unityVersion = probe.UnityVersion,
                declaredBundleSize = probe.DeclaredBundleSize,
                isSerializedFile = probe.IsSerializedFile,
                sourceLength = probe.SourceLength,
                transformedLength = probe.TransformedLength,
                appliedStages = probe.AppliedStages,
                elapsedMs = probe.ElapsedMs,
                diagnostics = probe.Diagnostics
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, ProfileJsonOptions));
            return (int)exitCode;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            writer.WriteRecord("probe", new
            {
                profileId = probe.ProfileId,
                inputPath = probe.InputPath.Replace('\\', '/'),
                matched = probe.Matched,
                headerKind = probe.HeaderKind,
                bundleSignature = probe.BundleSignature,
                bundleVersion = probe.BundleVersion,
                unityVersion = probe.UnityVersion,
                declaredBundleSize = probe.DeclaredBundleSize,
                isSerializedFile = probe.IsSerializedFile,
                sourceLength = probe.SourceLength,
                transformedLength = probe.TransformedLength,
                appliedStages = probe.AppliedStages,
                elapsedMs = probe.ElapsedMs
            });
            for (int i = 0; i < probe.Diagnostics.Count; i++)
            {
                writer.WriteRecord("diagnostic", probe.Diagnostics[i]);
            }
            writer.WriteSummary(
                new
                {
                    profileId = probe.ProfileId,
                    matched = probe.Matched,
                    headerKind = probe.HeaderKind,
                    elapsedMs = probe.ElapsedMs
                },
                command: "profiles test",
                status: probe.Matched ? "Matched" : "Unmatched",
                exitCode: (int)exitCode);
            return (int)exitCode;
        }

        stdout.WriteLine($"Profile Test: {(probe.Matched ? "MATCHED" : "UNMATCHED")}");
        stdout.WriteLine($"  Profile:       {probe.ProfileId}");
        stdout.WriteLine($"  Input:         {probe.InputPath}");
        stdout.WriteLine($"  HeaderKind:    {probe.HeaderKind}");
        if (!string.IsNullOrWhiteSpace(probe.BundleSignature))
        {
            stdout.WriteLine($"  Signature:     {probe.BundleSignature} (v{probe.BundleVersion}, Unity {probe.UnityVersion})");
        }
        stdout.WriteLine($"  Stages:        {(probe.AppliedStages.Count == 0 ? "(none)" : string.Join(" -> ", probe.AppliedStages))}");
        stdout.WriteLine($"  Length:        {probe.SourceLength} -> {probe.TransformedLength} bytes ({probe.ElapsedMs} ms)");
        for (int i = 0; i < probe.Diagnostics.Count; i++)
        {
            ExternalVariantProfileDiagnostic d = probe.Diagnostics[i];
            stdout.WriteLine($"  [{d.Severity}] {d.Code}: {d.Message}");
        }

        return (int)exitCode;
    }

    private static bool TryResolveProfile(
        string target,
        List<string> dirs,
        out RegisteredExternalVariantProfile? resolved,
        out CliExitCode exitCode,
        out string? error)
    {
        resolved = null;
        exitCode = CliExitCode.Success;
        error = null;

        if (File.Exists(target))
        {
            string fullPath = Path.GetFullPath(target);
            try
            {
                ExternalVariantProfile profile = ExternalVariantProfile.LoadFromFile(fullPath);
                string? rootDir = Path.GetDirectoryName(fullPath);
                ExternalVariantProfileValidationResult validation = profile.Validate(rootDir);
                if (!validation.IsValid)
                {
                    exitCode = CliExitCode.RuntimeError;
                    error = validation.Diagnostics.Count > 0
                        ? $"Profile '{target}' failed validation: [{validation.Diagnostics[0].Code}] {validation.Diagnostics[0].Message}"
                        : $"Profile '{target}' failed validation.";
                    return false;
                }

                resolved = new RegisteredExternalVariantProfile(profile, fullPath, rootDir, validation);
                return true;
            }
            catch (Exception ex)
            {
                exitCode = CliExitCode.RuntimeError;
                error = $"Failed to load profile '{target}': {ex.Message}";
                return false;
            }
        }

        var registry = new ExternalVariantProfileRegistry();
        if (dirs.Count == 0)
        {
            registry.LoadFromDirectory(ExternalVariantProfileRegistry.GetDefaultProfilesDirectory());
        }
        else
        {
            for (int i = 0; i < dirs.Count; i++)
            {
                registry.LoadFromDirectory(dirs[i]);
            }
        }

        if (registry.TryGet(target, out resolved) && resolved is not null)
        {
            return true;
        }

        exitCode = CliExitCode.InputNotFound;
        error = $"Profile '{target}' was not found.";
        return false;
    }

    private static object ToSummaryDto(RegisteredExternalVariantProfile entry)
    {
        ExternalVariantProfile p = entry.Profile;
        return new
        {
            id = p.Id,
            name = p.Name,
            version = p.Version,
            schemaVersion = p.SchemaVersion,
            enabled = p.Enabled,
            priority = p.Priority,
            algorithm = p.StreamTransform?.Algorithm ?? "none",
            hasHeaderMask = p.StreamTransform?.HeaderMask is not null,
            offsetShift = p.StreamTransform?.OffsetShift ?? 0,
            typeTreeOverrideCount = p.TypeTreeOverrides?.Count ?? 0,
            hasAddressablesHint = p.AddressablesCatalog is not null,
            sourcePath = entry.SourcePath?.Replace('\\', '/')
        };
    }

    private static object ToDetailedDto(RegisteredExternalVariantProfile entry)
    {
        ExternalVariantProfile p = entry.Profile;
        return new
        {
            schemaVersion = CliStructuredJson.CurrentSchemaVersion,
            id = p.Id,
            name = p.Name,
            version = p.Version,
            profileSchemaVersion = p.SchemaVersion,
            description = p.Description,
            enabled = p.Enabled,
            priority = p.Priority,
            unityVersionRange = p.UnityVersionRange,
            matchers = p.Matchers,
            streamTransform = p.StreamTransform is null
                ? null
                : new
                {
                    offsetShift = p.StreamTransform.OffsetShift,
                    algorithm = p.StreamTransform.Algorithm,
                    hasKey = !string.IsNullOrWhiteSpace(p.StreamTransform.XorKeyHex)
                        || !string.IsNullOrWhiteSpace(p.StreamTransform.KeyHex)
                        || !string.IsNullOrEmpty(p.StreamTransform.KeyUtf8),
                    hasIvOrNonce = !string.IsNullOrWhiteSpace(p.StreamTransform.IvHex)
                        || !string.IsNullOrWhiteSpace(p.StreamTransform.NonceHex)
                        || !string.IsNullOrEmpty(p.StreamTransform.IvUtf8)
                        || p.StreamTransform.IvFromStreamPrefix,
                    ivFromStreamPrefix = p.StreamTransform.IvFromStreamPrefix,
                    padding = p.StreamTransform.Padding,
                    rangeStart = p.StreamTransform.RangeStart,
                    rangeLength = p.StreamTransform.RangeLength,
                    validateUnityHeader = p.StreamTransform.ValidateUnityHeader,
                    headerMask = p.StreamTransform.HeaderMask is null
                        ? null
                        : new
                        {
                            type = p.StreamTransform.HeaderMask.Type,
                            length = p.StreamTransform.HeaderMask.Length,
                            applyBeforeCipher = p.StreamTransform.HeaderMask.ApplyBeforeCipher
                        }
                },
            compressionRules = p.CompressionRules,
            typeTreeOverrides = p.TypeTreeOverrides ?? new List<string>(),
            addressablesCatalog = p.AddressablesCatalog,
            sourcePath = entry.SourcePath?.Replace('\\', '/'),
            isValid = entry.Validation.IsValid
        };
    }

    private static bool TryReadOptionValue(string[] args, ref int index, string optionName, TextWriter stderr, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            stderr.WriteLine($"Error: option '{optionName}' requires a value.");
            return false;
        }

        value = args[++index];
        return true;
    }

    private static bool TryReadFormat(string[] args, ref int index, TextWriter stderr, out OutputFormat format)
    {
        format = OutputFormat.Text;
        if (!TryReadOptionValue(args, ref index, "--format", stderr, out string raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "text":
                format = OutputFormat.Text;
                return true;
            case "json":
                format = OutputFormat.Json;
                return true;
            case "ndjson":
                format = OutputFormat.Ndjson;
                return true;
            default:
                stderr.WriteLine($"Error: unsupported --format '{raw}'. Supported: text, json, ndjson.");
                return false;
        }
    }

    private static int InvalidUsage(TextWriter stderr, string message)
    {
        stderr.WriteLine($"Error: {message}");
        return (int)CliExitCode.InvalidArguments;
    }

    private static bool IsHelpToken(string token)
        => string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase);
}
