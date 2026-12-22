#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.CLI;

public static class CliRecipeRunner
{
    private enum OutputFormat
    {
        Text = 0,
        Json = 1,
        Ndjson = 2
    }

    private static readonly HashSet<string> SupportedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "list",
        "deps",
        "impact",
        "snapshot",
        "compare",
        "diff",
        "validate",
        "export",
        "mod-simulate",
        "profile-test",
        "plugin-run"
    };

    private static readonly HashSet<string> OutputOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "output",
        "outputDir",
        "report",
        "manifest",
        "manifestOut"
    };

    private static readonly HashSet<string> InputPathOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "input",
        "baseline",
        "target",
        "incremental",
        "profile",
        "dir",
        "pluginDir",
        "config",
        "package",
        "targetRoot",
        "assemblies"
    };

    private static readonly HashSet<string> ForbiddenOutputArgFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--output",
        "-o",
        "--manifest",
        "--manifest-out",
        "--report",
        "--backup-dir",
        "--journal-dir",
        "--in-place",
        "--confirm"
    };

    private static readonly HashSet<string> InputArgFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--input",
        "-i",
        "--baseline",
        "--target",
        "-t",
        "--dir",
        "--config",
        "--profiles",
        "--type-tree",
        "--assemblies",
        "--incremental"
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
        if (!string.Equals(command, "recipe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        subArgs ??= Array.Empty<string>();

        if (subArgs.Length == 0)
        {
            stderr.WriteLine("Error: missing 'recipe' subcommand. Expected: validate or run.");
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
                "validate" => RunValidate(actionArgs, stdout, stderr, cancellationToken),
                "run" => RunExecute(actionArgs, stdout, stderr, cancellationToken),
                _ => InvalidUsage(stderr, $"Unknown 'recipe' subcommand '{action}'. Expected: validate or run.")
            };
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Recipe execution cancelled.");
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
        if (!string.Equals(command, "recipe", StringComparison.OrdinalIgnoreCase))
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
        writer.WriteLine("  AssetStudio.CLI recipe validate <recipe.json> [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI recipe run <recipe.json> [--dry-run] [--resume <manifest>] [--manifest <out>] [--format text|json|ndjson]");
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI recipe - Validate and execute declarative multi-step asset pipelines");
        writer.WriteLine("Usage:");
        writer.WriteLine("  AssetStudio.CLI recipe validate <recipe.json> [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI recipe run <recipe.json> [--dry-run] [--resume <manifest>] [--manifest <out>] [--allow-overwrite|--force] [--continue-on-error] [--format text|json|ndjson]");
        writer.WriteLine();
        writer.WriteLine("Supported step actions:");
        writer.WriteLine("  list, deps, impact, snapshot, compare|diff, validate, export, mod-simulate, profile-test, plugin-run");
    }

    public static CliRecipeValidationResult ValidateRecipe(CliRecipeDocument recipe, string recipeRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        string rootDir = Path.GetFullPath(recipeRootDirectory);
        var diagnostics = new List<CliRecipeValidationDiagnostic>();

        CheckAdditionalProperties(recipe.AdditionalProperties, "root", stepId: null, diagnostics);

        if (recipe.SchemaVersion != CliRecipeDocument.CurrentSchemaVersion)
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_SCHEMA_VERSION",
                $"Unsupported recipe schemaVersion {recipe.SchemaVersion}. Expected {CliRecipeDocument.CurrentSchemaVersion}.",
                Field: "schemaVersion"));
        }

        if (!IsValidSlug(recipe.Id))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_INVALID_ID",
                $"Invalid recipe id '{recipe.Id}'. Use lowercase letters, digits, '.', '-', or '_' (1..128 chars, no '..').",
                Field: "id"));
        }

        if (string.IsNullOrWhiteSpace(recipe.Name))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_NAME_REQUIRED",
                "Recipe name is required.",
                Field: "name"));
        }

        string effectiveWorkDir = rootDir;
        if (!string.IsNullOrWhiteSpace(recipe.WorkingDirectory) && recipe.WorkingDirectory.Trim() != ".")
        {
            string expandedWork = ExpandVariables(recipe.WorkingDirectory, recipe.Variables);
            if (!TryResolveContainedDirectoryPath(rootDir, expandedWork, out string resolvedWorkDir, out string? workErr))
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_UNSAFE_WORKDIR",
                    $"Invalid workingDirectory '{recipe.WorkingDirectory}': {workErr}",
                    Field: "workingDirectory"));
            }
            else
            {
                effectiveWorkDir = resolvedWorkDir;
            }
        }

        if (recipe.Steps is null || recipe.Steps.Count == 0)
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_STEPS_EMPTY",
                "Recipe must declare at least one step.",
                Field: "steps"));
            return new CliRecipeValidationResult(false, recipe.Id ?? string.Empty, Array.Empty<string>(), diagnostics);
        }

        var stepById = new Dictionary<string, CliRecipeStep>(StringComparer.Ordinal);
        for (int i = 0; i < recipe.Steps.Count; i++)
        {
            CliRecipeStep step = recipe.Steps[i];
            if (step is null)
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_STEP_NULL",
                    $"Step at index {i} is null.",
                    Field: $"steps[{i}]"));
                continue;
            }

            CheckAdditionalProperties(step.AdditionalProperties, $"steps[{i}]", step.Id, diagnostics);
            if (step.Preconditions is not null)
            {
                CheckAdditionalProperties(step.Preconditions.AdditionalProperties, $"steps[{i}].preconditions", step.Id, diagnostics);
            }

            if (!IsValidStepId(step.Id))
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_INVALID_STEP_ID",
                    $"Invalid step id '{step.Id}' at index {i}.",
                    StepId: step.Id,
                    Field: $"steps[{i}].id"));
                continue;
            }

            if (!stepById.TryAdd(step.Id, step))
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_DUPLICATE_STEP_ID",
                    $"Duplicate step id '{step.Id}'.",
                    StepId: step.Id,
                    Field: $"steps[{i}].id"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(step.Action) || !SupportedActions.Contains(step.Action.Trim()))
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_UNSUPPORTED_ACTION",
                    $"Unsupported action '{step.Action}' in step '{step.Id}'.",
                    StepId: step.Id,
                    Field: $"steps[{i}].action"));
            }

            ValidateStepPaths(step, recipe.Variables, effectiveWorkDir, diagnostics);
        }

        // Validate dependsOn references and compute topological execution order.
        var executionOrder = new List<string>(stepById.Count);
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (CliRecipeStep step in recipe.Steps)
        {
            if (step is null || string.IsNullOrWhiteSpace(step.Id) || !stepById.ContainsKey(step.Id))
            {
                continue;
            }

            inDegree.TryAdd(step.Id, 0);
            dependents.TryAdd(step.Id, new List<string>());
        }

        foreach (CliRecipeStep step in recipe.Steps)
        {
            if (step is null || !stepById.ContainsKey(step.Id) || step.DependsOn is null)
            {
                continue;
            }

            var seenDeps = new HashSet<string>(StringComparer.Ordinal);
            for (int d = 0; d < step.DependsOn.Count; d++)
            {
                string depId = step.DependsOn[d];
                if (string.Equals(depId, step.Id, StringComparison.Ordinal))
                {
                    diagnostics.Add(new CliRecipeValidationDiagnostic(
                        "Error",
                        "RECIPE_SELF_DEPENDENCY",
                        $"Step '{step.Id}' cannot depend on itself.",
                        StepId: step.Id,
                        Field: "dependsOn"));
                    continue;
                }

                if (!stepById.ContainsKey(depId))
                {
                    diagnostics.Add(new CliRecipeValidationDiagnostic(
                        "Error",
                        "RECIPE_UNKNOWN_DEPENDENCY",
                        $"Step '{step.Id}' depends on unknown step '{depId}'.",
                        StepId: step.Id,
                        Field: "dependsOn"));
                    continue;
                }

                if (seenDeps.Add(depId))
                {
                    dependents[depId].Add(step.Id);
                    inDegree[step.Id]++;
                }
            }
        }

        // Preserve recipe declaration order among steps with in-degree 0 for deterministic scheduling.
        var ready = new List<string>();
        for (int i = 0; i < recipe.Steps.Count; i++)
        {
            CliRecipeStep step = recipe.Steps[i];
            if (step is not null && inDegree.TryGetValue(step.Id, out int deg) && deg == 0 && !ready.Contains(step.Id))
            {
                ready.Add(step.Id);
            }
        }

        var declarationIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < recipe.Steps.Count; i++)
        {
            if (recipe.Steps[i] is not null && !declarationIndex.ContainsKey(recipe.Steps[i].Id))
            {
                declarationIndex[recipe.Steps[i].Id] = i;
            }
        }

        while (ready.Count > 0)
        {
            string current = ready[0];
            ready.RemoveAt(0);
            executionOrder.Add(current);

            List<string> nextSteps = dependents[current];
            for (int i = 0; i < nextSteps.Count; i++)
            {
                string next = nextSteps[i];
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    ready.Add(next);
                    ready.Sort((a, b) => declarationIndex[a].CompareTo(declarationIndex[b]));
                }
            }
        }

        if (executionOrder.Count != stepById.Count)
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_DEPENDENCY_CYCLE",
                "Recipe step dependency graph contains a cycle."));
        }

        bool isValid = !diagnostics.Any(static d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase));
        return new CliRecipeValidationResult(isValid, recipe.Id ?? string.Empty, executionOrder, diagnostics);
    }

    private static int RunValidate(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? recipePath = null;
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
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'recipe validate'.");
            }
            else if (recipePath is null)
            {
                recipePath = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'recipe validate'.");
            }
        }

        if (string.IsNullOrWhiteSpace(recipePath))
        {
            return InvalidUsage(stderr, "Missing required <recipe.json> argument for 'recipe validate'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullPath = Path.GetFullPath(recipePath);
        if (!File.Exists(fullPath))
        {
            stderr.WriteLine($"Error: recipe file does not exist: '{recipePath}'.");
            return (int)CliExitCode.InputNotFound;
        }

        CliRecipeValidationResult validation;
        try
        {
            CliRecipeDocument doc = CliRecipeDocument.LoadFromFile(fullPath);
            validation = ValidateRecipe(doc, Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory);
        }
        catch (Exception ex)
        {
            validation = new CliRecipeValidationResult(
                false,
                string.Empty,
                Array.Empty<string>(),
                new[] { new CliRecipeValidationDiagnostic("Error", "RECIPE_PARSE_ERROR", ex.Message) });
        }

        CliExitCode exitCode = validation.IsValid ? CliExitCode.Success : CliExitCode.RuntimeError;

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "recipe validate",
                filePath = fullPath.Replace('\\', '/'),
                recipeId = validation.RecipeId,
                isValid = validation.IsValid,
                executionOrder = validation.ExecutionOrder,
                diagnosticCount = validation.Diagnostics.Count,
                diagnostics = validation.Diagnostics
            };
            stdout.WriteLine(CliStructuredJson.SerializeIndented(payload));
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
                    recipeId = validation.RecipeId,
                    isValid = validation.IsValid,
                    stepCount = validation.ExecutionOrder.Count,
                    executionOrder = validation.ExecutionOrder,
                    diagnosticCount = validation.Diagnostics.Count
                },
                command: "recipe validate",
                status: validation.IsValid ? "Valid" : "Invalid",
                exitCode: (int)exitCode);
            return (int)exitCode;
        }

        stdout.WriteLine($"Recipe validation: {(validation.IsValid ? "VALID" : "INVALID")} ({fullPath})");
        if (!string.IsNullOrWhiteSpace(validation.RecipeId))
        {
            stdout.WriteLine($"  Recipe ID: {validation.RecipeId}");
        }
        if (validation.ExecutionOrder.Count > 0)
        {
            stdout.WriteLine($"  Execution Order: {string.Join(" -> ", validation.ExecutionOrder)}");
        }
        for (int i = 0; i < validation.Diagnostics.Count; i++)
        {
            CliRecipeValidationDiagnostic d = validation.Diagnostics[i];
            stdout.WriteLine($"  [{d.Severity}] {d.Code}: {d.Message}");
        }

        return (int)exitCode;
    }

    private static int RunExecute(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var totalSw = Stopwatch.StartNew();

        string? recipePath = null;
        bool dryRun = false;
        string? resumeManifestPath = null;
        string? outputManifestPath = null;
        bool allowOverwrite = false;
        bool continueOnErrorFlag = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dry-run")
            {
                dryRun = true;
            }
            else if (arg == "--resume")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out resumeManifestPath)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--manifest" || arg == "--manifest-out")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out outputManifestPath)) return (int)CliExitCode.InvalidArguments;
            }
            else if (arg == "--allow-overwrite" || arg == "--force")
            {
                allowOverwrite = true;
            }
            else if (arg == "--continue-on-error")
            {
                continueOnErrorFlag = true;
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
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'recipe run'.");
            }
            else if (recipePath is null)
            {
                recipePath = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'recipe run'.");
            }
        }

        if (string.IsNullOrWhiteSpace(recipePath))
        {
            return InvalidUsage(stderr, "Missing required <recipe.json> argument for 'recipe run'.");
        }

        string fullRecipePath = Path.GetFullPath(recipePath);
        if (!File.Exists(fullRecipePath))
        {
            stderr.WriteLine($"Error: recipe file does not exist: '{recipePath}'.");
            return (int)CliExitCode.InputNotFound;
        }

        if (!dryRun && !string.IsNullOrWhiteSpace(outputManifestPath))
        {
            // Allow updating the same manifest file when --resume and --manifest point to the same path.
            bool sameAsResume = !string.IsNullOrWhiteSpace(resumeManifestPath)
                && string.Equals(Path.GetFullPath(resumeManifestPath), Path.GetFullPath(outputManifestPath), SafePathValidator.PathComparison);
            if (!CliWritePolicy.TryValidateOutputTargets(
                    new (string, string?)[] { ("--manifest", outputManifestPath) },
                    allowOverwrite || sameAsResume,
                    stderr,
                    out CliExitCode writePolicyExit))
            {
                return (int)writePolicyExit;
            }
        }

        CliRecipeDocument recipe;
        string recipeSha256;
        try
        {
            recipeSha256 = CliWritePolicy.ComputeFileSha256(fullRecipePath, cancellationToken);
            recipe = CliRecipeDocument.LoadFromFile(fullRecipePath);
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Recipe loading cancelled.");
            return (int)CliExitCode.Cancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error: failed to load recipe '{recipePath}': {ex.Message}");
            return (int)CliExitCode.RuntimeError;
        }

        string recipeRootDir = Path.GetDirectoryName(fullRecipePath) ?? Environment.CurrentDirectory;
        CliRecipeValidationResult validation = ValidateRecipe(recipe, recipeRootDir);
        if (!validation.IsValid)
        {
            for (int i = 0; i < validation.Diagnostics.Count; i++)
            {
                CliRecipeValidationDiagnostic d = validation.Diagnostics[i];
                stderr.WriteLine($"Error [{d.Code}]: {d.Message}");
            }

            if (format == OutputFormat.Json)
            {
                stdout.WriteLine(CliStructuredJson.SerializeIndented(new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "recipe run",
                    recipeId = recipe.Id,
                    isValid = false,
                    exitCode = (int)CliExitCode.RuntimeError,
                    diagnostics = validation.Diagnostics
                }));
            }
            else if (format == OutputFormat.Ndjson)
            {
                using var errWriter = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
                for (int i = 0; i < validation.Diagnostics.Count; i++)
                {
                    errWriter.WriteRecord("diagnostic", validation.Diagnostics[i]);
                }
                errWriter.WriteSummary(
                    new { recipeId = recipe.Id, isValid = false, diagnosticCount = validation.Diagnostics.Count },
                    command: "recipe run",
                    status: "Invalid",
                    exitCode: (int)CliExitCode.RuntimeError);
            }

            return (int)CliExitCode.RuntimeError;
        }

        string effectiveWorkDir = recipeRootDir;
        if (!string.IsNullOrWhiteSpace(recipe.WorkingDirectory) && recipe.WorkingDirectory.Trim() != ".")
        {
            TryResolveContainedDirectoryPath(recipeRootDir, ExpandVariables(recipe.WorkingDirectory, recipe.Variables), out effectiveWorkDir, out _);
        }

        Dictionary<string, CliRecipeStepResult>? priorSteps = null;
        string? normalizedResumePath = null;
        if (!string.IsNullOrWhiteSpace(resumeManifestPath))
        {
            normalizedResumePath = Path.GetFullPath(resumeManifestPath);
            if (!File.Exists(normalizedResumePath))
            {
                stderr.WriteLine($"Error: resume manifest file does not exist: '{resumeManifestPath}'.");
                return (int)CliExitCode.InputNotFound;
            }

            try
            {
                CliRecipeRunManifest priorManifest = CliRecipeRunManifest.FromJson(File.ReadAllText(normalizedResumePath, Encoding.UTF8));
                if (priorManifest.SchemaVersion != CliRecipeRunManifest.CurrentSchemaVersion)
                {
                    stderr.WriteLine($"Error: unsupported resume manifest schemaVersion {priorManifest.SchemaVersion}.");
                    return (int)CliExitCode.RuntimeError;
                }

                if (!string.Equals(priorManifest.RecipeId, recipe.Id, StringComparison.Ordinal))
                {
                    stderr.WriteLine($"Error: resume manifest recipeId '{priorManifest.RecipeId}' does not match recipe id '{recipe.Id}'.");
                    return (int)CliExitCode.RuntimeError;
                }

                priorSteps = new Dictionary<string, CliRecipeStepResult>(StringComparer.Ordinal);
                for (int i = 0; i < priorManifest.Steps.Count; i++)
                {
                    CliRecipeStepResult ps = priorManifest.Steps[i];
                    priorSteps[ps.StepId] = ps;
                }
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error: failed to read resume manifest '{resumeManifestPath}': {ex.Message}");
                return (int)CliExitCode.RuntimeError;
            }
        }

        var stepMap = recipe.Steps.ToDictionary(static s => s.Id, StringComparer.Ordinal);
        var stepResults = new List<CliRecipeStepResult>(validation.ExecutionOrder.Count);
        var stepStatusById = new Dictionary<string, CliRecipeStepStatus>(StringComparer.Ordinal);
        bool stopOnError = recipe.StopOnError && !continueOnErrorFlag;
        bool aborted = false;

        using CliNdjsonWriter? ndjsonWriter = format == OutputFormat.Ndjson
            ? new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true)
            : null;

        for (int idx = 0; idx < validation.ExecutionOrder.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string stepId = validation.ExecutionOrder[idx];
            CliRecipeStep step = stepMap[stepId];
            string stepDefSha = ComputeStepDefinitionSha256(step, recipe.Variables);

            if (aborted)
            {
                var skipped = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.SkippedDependencyFailed,
                    ExitCode = (int)CliExitCode.RuntimeError,
                    StepDefinitionSha256 = stepDefSha,
                    Error = "Skipped because an earlier step failed under stopOnError policy."
                };
                RecordStepResult(skipped, stepResults, stepStatusById, ndjsonWriter);
                continue;
            }

            // Check dependency statuses.
            string? failedDep = FindFailedDependency(step, stepStatusById);
            if (failedDep is not null)
            {
                var depBlocked = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.SkippedDependencyFailed,
                    ExitCode = (int)CliExitCode.RuntimeError,
                    StepDefinitionSha256 = stepDefSha,
                    Error = $"Dependency step '{failedDep}' did not succeed."
                };
                RecordStepResult(depBlocked, stepResults, stepStatusById, ndjsonWriter);
                continue;
            }

            bool requirePrevSuccess = step.Preconditions?.RequirePreviousStepsSucceeded ?? true;
            if (requirePrevSuccess && stepResults.Any(static r => r.Status is CliRecipeStepStatus.Failed or CliRecipeStepStatus.BlockedPrecondition))
            {
                var prevBlocked = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.BlockedPrecondition,
                    ExitCode = (int)CliExitCode.RuntimeError,
                    StepDefinitionSha256 = stepDefSha,
                    Error = "Precondition requirePreviousStepsSucceeded was not met."
                };
                RecordStepResult(prevBlocked, stepResults, stepStatusById, ndjsonWriter);
                continue;
            }

            // Evaluate deterministic resume eligibility BEFORE preconditions on existing outputs.
            SortedDictionary<string, string> currentInputHashes = CollectDeclaredPathHashes(
                CollectStepInputPaths(step, recipe.Variables, effectiveWorkDir),
                effectiveWorkDir,
                cancellationToken);

            bool canResume = TryEvaluateResume(
                step,
                stepDefSha,
                currentInputHashes,
                priorSteps,
                recipe.Variables,
                effectiveWorkDir,
                cancellationToken,
                out SortedDictionary<string, string> verifiedOutputHashes,
                out string resumeReason);

            if (dryRun)
            {
                if (canResume)
                {
                    var dryResume = new CliRecipeStepResult
                    {
                        StepId = step.Id,
                        Action = step.Action,
                        Status = CliRecipeStepStatus.WouldSkipResumed,
                        ExitCode = (int)CliExitCode.Success,
                        ResumedFromManifest = true,
                        ResumeReason = resumeReason,
                        StepDefinitionSha256 = stepDefSha,
                        InputHashes = currentInputHashes,
                        OutputHashes = verifiedOutputHashes
                    };
                    RecordStepResult(dryResume, stepResults, stepStatusById, ndjsonWriter);
                    continue;
                }

                if (!EvaluateStepPreconditions(step, recipe.Variables, effectiveWorkDir, out string? dryPreErr))
                {
                    var blocked = new CliRecipeStepResult
                    {
                        StepId = step.Id,
                        Action = step.Action,
                        Status = CliRecipeStepStatus.BlockedPrecondition,
                        ExitCode = (int)CliExitCode.RuntimeError,
                        ResumeReason = resumeReason,
                        StepDefinitionSha256 = stepDefSha,
                        InputHashes = currentInputHashes,
                        Error = dryPreErr
                    };
                    RecordStepResult(blocked, stepResults, stepStatusById, ndjsonWriter);
                    continue;
                }

                var planned = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.Planned,
                    ExitCode = (int)CliExitCode.Success,
                    ResumeReason = resumeReason,
                    StepDefinitionSha256 = stepDefSha,
                    InputHashes = currentInputHashes
                };
                RecordStepResult(planned, stepResults, stepStatusById, ndjsonWriter);
                continue;
            }

            if (canResume)
            {
                long memNow = GC.GetTotalMemory(forceFullCollection: false);
                var resumed = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.SkippedResumed,
                    ExitCode = (int)CliExitCode.Success,
                    ElapsedMs = 0,
                    ManagedMemoryBeforeBytes = memNow,
                    ManagedMemoryAfterBytes = memNow,
                    ManagedMemoryDeltaBytes = 0,
                    AllocatedBytesDelta = 0,
                    ResumedFromManifest = true,
                    ResumeReason = resumeReason,
                    StepDefinitionSha256 = stepDefSha,
                    InputHashes = currentInputHashes,
                    OutputHashes = verifiedOutputHashes
                };
                RecordStepResult(resumed, stepResults, stepStatusById, ndjsonWriter);
                continue;
            }

            if (!EvaluateStepPreconditions(step, recipe.Variables, effectiveWorkDir, out string? preconditionError))
            {
                var blocked = new CliRecipeStepResult
                {
                    StepId = step.Id,
                    Action = step.Action,
                    Status = CliRecipeStepStatus.BlockedPrecondition,
                    ExitCode = (int)CliExitCode.RuntimeError,
                    ResumeReason = resumeReason,
                    StepDefinitionSha256 = stepDefSha,
                    InputHashes = currentInputHashes,
                    Error = preconditionError
                };
                RecordStepResult(blocked, stepResults, stepStatusById, ndjsonWriter);
                bool stepContinue = step.ContinueOnError ?? !stopOnError;
                if (!stepContinue)
                {
                    aborted = true;
                }
                continue;
            }

            // Execute the step and measure elapsed time + managed memory delta.
            long memBefore = GC.GetTotalMemory(forceFullCollection: false);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var stepSw = Stopwatch.StartNew();

            (int stepExitCode, string? stepError) = ExecuteSingleStep(
                step,
                recipe.Variables,
                effectiveWorkDir,
                allowOverwrite: allowOverwrite || normalizedResumePath is not null,
                cancellationToken);

            stepSw.Stop();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long memAfter = GC.GetTotalMemory(forceFullCollection: false);

            SortedDictionary<string, string> postOutputHashes = stepExitCode == (int)CliExitCode.Success
                ? CollectDeclaredPathHashes(CollectStepOutputPaths(step, recipe.Variables, effectiveWorkDir), effectiveWorkDir, cancellationToken)
                : new SortedDictionary<string, string>(StringComparer.Ordinal);

            CliRecipeStepStatus finalStatus = stepExitCode == (int)CliExitCode.Success
                ? CliRecipeStepStatus.Succeeded
                : (stepExitCode == (int)CliExitCode.Cancelled ? CliRecipeStepStatus.Cancelled : CliRecipeStepStatus.Failed);

            var executed = new CliRecipeStepResult
            {
                StepId = step.Id,
                Action = step.Action,
                Status = finalStatus,
                ExitCode = stepExitCode,
                ElapsedMs = stepSw.ElapsedMilliseconds,
                ManagedMemoryBeforeBytes = memBefore,
                ManagedMemoryAfterBytes = memAfter,
                ManagedMemoryDeltaBytes = memAfter - memBefore,
                AllocatedBytesDelta = Math.Max(0L, allocAfter - allocBefore),
                ResumedFromManifest = false,
                ResumeReason = resumeReason,
                StepDefinitionSha256 = stepDefSha,
                InputHashes = currentInputHashes,
                OutputHashes = postOutputHashes,
                Error = stepError
            };

            RecordStepResult(executed, stepResults, stepStatusById, ndjsonWriter);

            if (finalStatus == CliRecipeStepStatus.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (finalStatus != CliRecipeStepStatus.Succeeded)
            {
                bool stepContinue = step.ContinueOnError ?? !stopOnError;
                if (!stepContinue)
                {
                    aborted = true;
                }
            }
        }

        totalSw.Stop();

        int succeededCount = stepResults.Count(static r => r.Status == CliRecipeStepStatus.Succeeded);
        int resumedCount = stepResults.Count(static r => r.Status is CliRecipeStepStatus.SkippedResumed or CliRecipeStepStatus.WouldSkipResumed);
        int plannedCount = stepResults.Count(static r => r.Status == CliRecipeStepStatus.Planned);
        int failedCount = stepResults.Count(static r => r.Status is CliRecipeStepStatus.Failed or CliRecipeStepStatus.SkippedDependencyFailed);
        int blockedCount = stepResults.Count(static r => r.Status == CliRecipeStepStatus.BlockedPrecondition);

        CliExitCode overallExit;
        if (failedCount == 0 && blockedCount == 0)
        {
            overallExit = CliExitCode.Success;
        }
        else if (continueOnErrorFlag && (succeededCount > 0 || resumedCount > 0))
        {
            overallExit = CliExitCode.PartialFailure;
        }
        else if (stepResults.Any(static r => r.Status == CliRecipeStepStatus.Failed && r.ExitCode == (int)CliExitCode.OverwriteOrPolicyBlocked))
        {
            overallExit = CliExitCode.OverwriteOrPolicyBlocked;
        }
        else
        {
            overallExit = CliExitCode.RuntimeError;
        }

        var manifest = new CliRecipeRunManifest
        {
            RecipeId = recipe.Id,
            RecipeName = recipe.Name,
            RecipeSha256 = recipeSha256,
            DryRun = dryRun,
            ResumedFromManifestPath = normalizedResumePath?.Replace('\\', '/'),
            StartedUtc = startedUtc,
            CompletedUtc = DateTimeOffset.UtcNow,
            TotalElapsedMs = totalSw.ElapsedMilliseconds,
            ExitCode = (int)overallExit,
            ExitCodeName = overallExit.ToString(),
            SucceededSteps = succeededCount,
            SkippedResumedSteps = resumedCount,
            PlannedSteps = plannedCount,
            FailedSteps = failedCount,
            BlockedSteps = blockedCount,
            Steps = stepResults
        };

        if (!dryRun && !string.IsNullOrWhiteSpace(outputManifestPath))
        {
            CliWritePolicy.WriteTextFile(outputManifestPath, manifest.ToJson(), role: "recipe-manifest", format: "json");
        }

        if (format == OutputFormat.Json)
        {
            stdout.WriteLine(manifest.ToJson());
        }
        else if (format == OutputFormat.Ndjson && ndjsonWriter is not null)
        {
            ndjsonWriter.WriteSummary(
                new
                {
                    recipeId = manifest.RecipeId,
                    recipeName = manifest.RecipeName,
                    recipeSha256 = manifest.RecipeSha256,
                    dryRun = manifest.DryRun,
                    totalElapsedMs = manifest.TotalElapsedMs,
                    totalSteps = stepResults.Count,
                    succeededSteps = succeededCount,
                    skippedResumedSteps = resumedCount,
                    plannedSteps = plannedCount,
                    failedSteps = failedCount,
                    blockedSteps = blockedCount
                },
                command: "recipe run",
                status: overallExit == CliExitCode.Success ? (dryRun ? "Planned" : "Completed") : overallExit.ToString(),
                exitCode: (int)overallExit);
        }
        else
        {
            string modeLabel = dryRun ? "DRY-RUN" : "RUN";
            stdout.WriteLine($"Recipe {modeLabel}: {recipe.Id} ({recipe.Name}) -> {overallExit} ({totalSw.ElapsedMilliseconds} ms)");
            for (int i = 0; i < stepResults.Count; i++)
            {
                CliRecipeStepResult r = stepResults[i];
                string resumeTag = r.ResumedFromManifest ? " [resumed]" : string.Empty;
                stdout.WriteLine($"  [{r.Status}] {r.StepId} ({r.Action}) {r.ElapsedMs} ms, memDelta={r.ManagedMemoryDeltaBytes} B{resumeTag}");
                if (!string.IsNullOrWhiteSpace(r.Error))
                {
                    stderr.WriteLine($"    error ({r.StepId}): {r.Error}");
                }
            }
        }

        return (int)overallExit;
    }

    private static void RecordStepResult(
        CliRecipeStepResult result,
        List<CliRecipeStepResult> results,
        Dictionary<string, CliRecipeStepStatus> statusById,
        CliNdjsonWriter? ndjsonWriter)
    {
        results.Add(result);
        statusById[result.StepId] = result.Status;
        ndjsonWriter?.WriteRecord("step", result);
    }

    private static (int ExitCode, string? Error) ExecuteSingleStep(
        CliRecipeStep step,
        Dictionary<string, string>? variables,
        string workDir,
        bool allowOverwrite,
        CancellationToken cancellationToken)
    {
        string action = step.Action.Trim().ToLowerInvariant();
        var options = ExpandOptions(step.Options, variables);
        var inputs = ExpandList(step.Inputs, variables).Select(p => ResolveStepInputPath(p, workDir)).ToList();
        var outputs = ExpandList(step.Outputs, variables).Select(p => ResolveStepOutputPath(p, workDir)).ToList();
        var extraArgs = ExpandList(step.Args, variables);

        bool noLocalProfiles = GetBoolOption(options, "noLocalProfiles", defaultValue: true);
        bool noDecompCache = GetBoolOption(options, "noDecompressionCache", defaultValue: true);
        bool stepOverwrite = GetBoolOption(options, "allowOverwrite", defaultValue: allowOverwrite);

        var argv = new List<string>();
        string? captureStdoutToFile = null;

        switch (action)
        {
            case "list":
                argv.Add("list");
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                string listInput = ResolvePrimaryInput(options, inputs, workDir);
                argv.Add(listInput);
                AppendOptionIfPresent(argv, "--type", options, "type");
                AppendOptionIfPresent(argv, "--filter", options, "filter");
                AppendOptionIfPresent(argv, "--file", options, "file");
                AppendOptionIfPresent(argv, "--path-id", options, "pathId");
                if (GetBoolOption(options, "exportable", false)) argv.Add("--exportable");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "ndjson");
                captureStdoutToFile = ResolvePrimaryOutput(options, outputs, workDir);
                break;

            case "deps":
                argv.Add("deps");
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                AppendInputs(argv, options, inputs, workDir);
                AppendOptionIfPresent(argv, "--mode", options, "mode");
                AppendOptionIfPresent(argv, "--target", options, "target");
                AppendOptionIfPresent(argv, "--to", options, "to");
                AppendOptionIfPresent(argv, "--grouping", options, "grouping");
                AppendOptionIfPresent(argv, "--min-consumers", options, "minConsumers");
                if (GetBoolOption(options, "includeHeuristics", false)) argv.Add("--include-heuristics");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "ndjson");
                string? depsOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (!string.IsNullOrWhiteSpace(depsOut))
                {
                    argv.Add("--output");
                    argv.Add(depsOut);
                    if (stepOverwrite) argv.Add("--allow-overwrite");
                }
                break;

            case "impact":
                argv.Add("impact");
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                AppendInputs(argv, options, inputs, workDir);
                AppendOptionIfPresent(argv, "--target", options, "target");
                AppendOptionIfPresent(argv, "--name", options, "name");
                AppendOptionIfPresent(argv, "--type", options, "type");
                AppendOptionIfPresent(argv, "--operation", options, "operation");
                if (GetBoolOption(options, "includeHeuristics", false)) argv.Add("--include-heuristics");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "ndjson");
                string? impactOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (!string.IsNullOrWhiteSpace(impactOut))
                {
                    argv.Add("--output");
                    argv.Add(impactOut);
                    if (stepOverwrite) argv.Add("--allow-overwrite");
                }
                break;

            case "snapshot":
                string snapSub = (GetOption(options, "subcommand") ?? "create").Trim().ToLowerInvariant();
                argv.Add("snapshot");
                argv.Add(snapSub);
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                AppendInputs(argv, options, inputs, workDir);
                string? snapOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (!string.IsNullOrWhiteSpace(snapOut))
                {
                    argv.Add("--output");
                    argv.Add(snapOut);
                    if (stepOverwrite) argv.Add("--allow-overwrite");
                }
                if (snapSub == "create")
                {
                    if (GetBoolOption(options, "contentHashes", false)) argv.Add("--content-hashes");
                    if (options.TryGetValue("incremental", out string? incRaw) && !string.IsNullOrWhiteSpace(incRaw))
                    {
                        argv.Add("--incremental");
                        argv.Add(ResolveStepInputPath(incRaw, workDir));
                    }
                    AppendOptionIfPresent(argv, "--read-profile", options, "readProfile");
                }
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "json");
                break;

            case "compare":
            case "diff":
                argv.Add("compare");
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                string baseline = options.TryGetValue("baseline", out string? bRaw) && !string.IsNullOrWhiteSpace(bRaw)
                    ? ResolveStepInputPath(bRaw, workDir)
                    : (inputs.Count > 0 ? inputs[0] : string.Empty);
                string target = options.TryGetValue("target", out string? tRaw) && !string.IsNullOrWhiteSpace(tRaw)
                    ? ResolveStepInputPath(tRaw, workDir)
                    : (inputs.Count > 1 ? inputs[1] : string.Empty);
                argv.Add("--baseline");
                argv.Add(baseline);
                argv.Add("--target");
                argv.Add(target);
                if (GetBoolOption(options, "contentHashes", false)) argv.Add("--content-hashes");
                if (GetBoolOption(options, "onlyChanges", false)) argv.Add("--only-changes");
                AppendOptionIfPresent(argv, "--change-kind", options, "changeKind");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "ndjson");
                string? cmpOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (!string.IsNullOrWhiteSpace(cmpOut))
                {
                    argv.Add("--output");
                    argv.Add(cmpOut);
                    if (stepOverwrite) argv.Add("--allow-overwrite");
                }
                break;

            case "validate":
                string validateKind = (GetOption(options, "kind") ?? "snapshot").Trim().ToLowerInvariant();
                string validateInput = ResolvePrimaryInput(options, inputs, workDir);
                string? validateOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (validateKind == "profile")
                {
                    argv.Add("profiles");
                    argv.Add("validate");
                    argv.Add(validateInput);
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                    captureStdoutToFile = validateOut;
                }
                else if (validateKind == "container")
                {
                    argv.Add("tx-probe");
                    argv.Add(validateInput);
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                    captureStdoutToFile = validateOut;
                }
                else if (validateKind == "mod")
                {
                    argv.Add("mod-validate");
                    argv.Add(validateInput);
                    string targetRoot = options.TryGetValue("targetRoot", out string? tr) && !string.IsNullOrWhiteSpace(tr)
                        ? ResolveStepInputPath(tr, workDir)
                        : (inputs.Count > 1 ? inputs[1] : string.Empty);
                    argv.Add(targetRoot);
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                    captureStdoutToFile = validateOut;
                }
                else
                {
                    argv.Add("snapshot");
                    argv.Add("verify");
                    argv.Add("--input");
                    argv.Add(validateInput);
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                    if (!string.IsNullOrWhiteSpace(validateOut))
                    {
                        argv.Add("--output");
                        argv.Add(validateOut);
                        if (stepOverwrite) argv.Add("--allow-overwrite");
                    }
                }
                break;

            case "export":
                argv.Add("export");
                AppendCommonFlags(argv, noLocalProfiles, noDecompCache);
                argv.Add(ResolvePrimaryInput(options, inputs, workDir));
                string? expOut = ResolvePrimaryOutput(options, outputs, workDir);
                if (!string.IsNullOrWhiteSpace(expOut))
                {
                    argv.Add("--output");
                    argv.Add(expOut);
                }
                AppendOptionIfPresent(argv, "--type", options, "type");
                AppendOptionIfPresent(argv, "--filter", options, "filter");
                AppendOptionIfPresent(argv, "--file", options, "file");
                AppendOptionIfPresent(argv, "--path-id", options, "pathId");
                AppendOptionIfPresent(argv, "--image-format", options, "imageFormat");
                AppendOptionIfPresent(argv, "--model-format", options, "modelFormat");
                AppendOptionIfPresent(argv, "--audio-mode", options, "audioMode");
                if (options.TryGetValue("assemblies", out string? asmRaw) && !string.IsNullOrWhiteSpace(asmRaw))
                {
                    argv.Add("--assemblies");
                    argv.Add(ResolveStepInputPath(asmRaw, workDir));
                }
                if (options.TryGetValue("report", out string? repRaw) && !string.IsNullOrWhiteSpace(repRaw))
                {
                    argv.Add("--report");
                    argv.Add(ResolveStepOutputPath(repRaw, workDir));
                }
                if (GetBoolOption(options, "dryRun", false)) argv.Add("--dry-run");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "json");
                break;

            case "mod-simulate":
                string simMode = (GetOption(options, "mode") ?? "probe").Trim().ToLowerInvariant();
                if (simMode == "validate")
                {
                    argv.Add("mod-validate");
                    string pkg = options.TryGetValue("package", out string? pRaw) && !string.IsNullOrWhiteSpace(pRaw)
                        ? ResolveStepInputPath(pRaw, workDir)
                        : (inputs.Count > 0 ? inputs[0] : string.Empty);
                    string gameRoot = options.TryGetValue("targetRoot", out string? gRaw) && !string.IsNullOrWhiteSpace(gRaw)
                        ? ResolveStepInputPath(gRaw, workDir)
                        : (inputs.Count > 1 ? inputs[1] : string.Empty);
                    argv.Add(pkg);
                    argv.Add(gameRoot);
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                }
                else if (simMode == "conflicts")
                {
                    argv.Add("mod-conflicts");
                    for (int i = 0; i < inputs.Count; i++)
                    {
                        argv.Add(inputs[i]);
                    }
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                }
                else
                {
                    argv.Add("tx-probe");
                    argv.Add(ResolvePrimaryInput(options, inputs, workDir));
                    argv.Add("--format");
                    argv.Add(GetOption(options, "format") ?? "json");
                }
                captureStdoutToFile = ResolvePrimaryOutput(options, outputs, workDir);
                break;

            case "profile-test":
                argv.Add("profiles");
                argv.Add("test");
                string profileArg = options.TryGetValue("profile", out string? profRaw) && !string.IsNullOrWhiteSpace(profRaw)
                    ? ResolveStepInputPath(profRaw, workDir)
                    : (inputs.Count > 0 ? inputs[0] : string.Empty);
                string probeInput = options.TryGetValue("input", out string? pInRaw) && !string.IsNullOrWhiteSpace(pInRaw)
                    ? ResolveStepInputPath(pInRaw, workDir)
                    : (inputs.Count > 1 ? inputs[1] : string.Empty);
                argv.Add(profileArg);
                argv.Add("--input");
                argv.Add(probeInput);
                if (options.TryGetValue("dir", out string? pDir) && !string.IsNullOrWhiteSpace(pDir))
                {
                    argv.Add("--dir");
                    argv.Add(ResolveStepInputPath(pDir, workDir));
                }
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "json");
                captureStdoutToFile = ResolvePrimaryOutput(options, outputs, workDir);
                break;

            case "plugin-run":
                argv.Add("plugins");
                argv.Add("run");
                argv.Add(GetOption(options, "pluginId") ?? string.Empty);
                AppendOptionIfPresent(argv, "--capability", options, "capability");
                argv.Add("--input");
                argv.Add(ResolvePrimaryInput(options, inputs, workDir));
                AppendOptionIfPresent(argv, "--format-id", options, "formatId");
                AppendOptionIfPresent(argv, "--timeout-ms", options, "timeoutMs");
                if (options.TryGetValue("pluginDir", out string? plDir) && !string.IsNullOrWhiteSpace(plDir))
                {
                    argv.Add("--dir");
                    argv.Add(ResolveStepInputPath(plDir, workDir));
                }
                if (options.TryGetValue("config", out string? cfgRaw) && !string.IsNullOrWhiteSpace(cfgRaw))
                {
                    argv.Add("--config");
                    argv.Add(ResolveStepInputPath(cfgRaw, workDir));
                }
                if (options.TryGetValue("outputDir", out string? plOutDir) && !string.IsNullOrWhiteSpace(plOutDir))
                {
                    argv.Add("--output");
                    argv.Add(ResolveStepOutputPath(plOutDir, workDir));
                }
                else if (string.Equals(GetOption(options, "capability"), "exporter", StringComparison.OrdinalIgnoreCase))
                {
                    string? expPlOut = ResolvePrimaryOutput(options, outputs, workDir);
                    if (!string.IsNullOrWhiteSpace(expPlOut))
                    {
                        argv.Add("--output");
                        argv.Add(expPlOut);
                    }
                }
                else
                {
                    captureStdoutToFile = ResolvePrimaryOutput(options, outputs, workDir);
                }
                if (GetBoolOption(options, "noIntegrity", false)) argv.Add("--no-integrity");
                if (GetBoolOption(options, "trustInProcess", false)) argv.Add("--trust-in-process");
                argv.Add("--format");
                argv.Add(GetOption(options, "format") ?? "json");
                break;

            default:
                return ((int)CliExitCode.InvalidArguments, $"Unsupported step action '{step.Action}'.");
        }

        if (!string.IsNullOrWhiteSpace(captureStdoutToFile))
        {
            using var policyErr = new StringWriter();
            if (!CliWritePolicy.TryValidateOutputTargets(
                    new (string, string?)[] { ("output", captureStdoutToFile) },
                    stepOverwrite,
                    policyErr,
                    out CliExitCode writePolicyExit))
            {
                return ((int)writePolicyExit, policyErr.ToString().Trim());
            }
        }

        if (extraArgs.Count > 0)
        {
            argv.AddRange(extraArgs);
        }

        using var stepStdout = new StringWriter();
        using var stepStderr = new StringWriter();
        int exit = CliRunner.Run(argv.ToArray(), stepStdout, stepStderr, cancellationToken);

        if (exit == (int)CliExitCode.Success && !string.IsNullOrWhiteSpace(captureStdoutToFile))
        {
            CliWritePolicy.WriteTextFile(captureStdoutToFile, stepStdout.ToString(), role: "step-output", format: GetOption(options, "format") ?? "text");
        }

        string? errText = exit == (int)CliExitCode.Success
            ? null
            : (!string.IsNullOrWhiteSpace(stepStderr.ToString())
                ? stepStderr.ToString().Trim()
                : $"Step '{step.Id}' exited with code {exit}.");

        return (exit, errText);
    }

    private static bool TryEvaluateResume(
        CliRecipeStep step,
        string currentStepDefSha,
        SortedDictionary<string, string> currentInputHashes,
        Dictionary<string, CliRecipeStepResult>? priorSteps,
        Dictionary<string, string>? variables,
        string workDir,
        CancellationToken cancellationToken,
        out SortedDictionary<string, string> verifiedOutputHashes,
        out string reason)
    {
        verifiedOutputHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (priorSteps is null)
        {
            reason = "no-resume-manifest";
            return false;
        }

        if (!priorSteps.TryGetValue(step.Id, out CliRecipeStepResult? prior))
        {
            reason = "step-not-in-manifest";
            return false;
        }

        if (prior.Status is not (CliRecipeStepStatus.Succeeded or CliRecipeStepStatus.SkippedResumed))
        {
            reason = $"prior-status-{prior.Status.ToString().ToLowerInvariant()}";
            return false;
        }

        if (!string.Equals(prior.StepDefinitionSha256, currentStepDefSha, StringComparison.Ordinal))
        {
            reason = "step-definition-changed";
            return false;
        }

        if (!HashMapsEqual(prior.InputHashes, currentInputHashes))
        {
            reason = "input-hash-mismatch";
            return false;
        }

        List<string> declaredOutputs = CollectStepOutputPaths(step, variables, workDir);
        for (int i = 0; i < declaredOutputs.Count; i++)
        {
            string outPath = declaredOutputs[i];
            if (!File.Exists(outPath) && !Directory.Exists(outPath))
            {
                reason = "output-missing";
                return false;
            }
        }

        SortedDictionary<string, string> currentOutputHashes = CollectDeclaredPathHashes(declaredOutputs, workDir, cancellationToken);
        if (!HashMapsEqual(prior.OutputHashes, currentOutputHashes))
        {
            reason = "output-hash-mismatch";
            return false;
        }

        verifiedOutputHashes = currentOutputHashes;
        reason = "resumed-exact-sha256-match";
        return true;
    }

    private static bool EvaluateStepPreconditions(
        CliRecipeStep step,
        Dictionary<string, string>? variables,
        string workDir,
        out string? error)
    {
        error = null;
        if (step.Preconditions is null)
        {
            return true;
        }

        if (step.Preconditions.RequireInputsExist is not null)
        {
            for (int i = 0; i < step.Preconditions.RequireInputsExist.Count; i++)
            {
                string raw = ExpandVariables(step.Preconditions.RequireInputsExist[i], variables);
                string resolved = ResolveStepInputPath(raw, workDir);
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    error = $"Precondition failed: required input does not exist: '{raw}'.";
                    return false;
                }
            }
        }

        if (step.Preconditions.RequireOutputsAbsent is not null)
        {
            for (int i = 0; i < step.Preconditions.RequireOutputsAbsent.Count; i++)
            {
                string raw = ExpandVariables(step.Preconditions.RequireOutputsAbsent[i], variables);
                string resolved = ResolveStepOutputPath(raw, workDir);
                if (File.Exists(resolved) || Directory.Exists(resolved))
                {
                    error = $"Precondition failed: output already exists: '{raw}'.";
                    return false;
                }
            }
        }

        return true;
    }

    private static List<string> CollectStepInputPaths(CliRecipeStep step, Dictionary<string, string>? variables, string workDir)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(SafePathValidator.PathComparer);

        void AddResolved(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string resolved = ResolveStepInputPath(ExpandVariables(raw, variables), workDir);
            if (seen.Add(resolved))
            {
                paths.Add(resolved);
            }
        }

        if (step.Inputs is not null)
        {
            for (int i = 0; i < step.Inputs.Count; i++)
            {
                AddResolved(step.Inputs[i]);
            }
        }

        if (step.Options is not null)
        {
            foreach (KeyValuePair<string, string> kvp in step.Options)
            {
                if (InputPathOptionKeys.Contains(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    string expandedVal = ExpandVariables(kvp.Value, variables);
                    if (IsScopedAssetKeyTargetOption(step.Action, kvp.Key, expandedVal))
                    {
                        continue;
                    }

                    AddResolved(kvp.Value);
                }
            }
        }

        return paths;
    }

    private static List<string> CollectStepOutputPaths(CliRecipeStep step, Dictionary<string, string>? variables, string workDir)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(SafePathValidator.PathComparer);

        void AddResolved(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string resolved = ResolveStepOutputPath(ExpandVariables(raw, variables), workDir);
            if (seen.Add(resolved))
            {
                paths.Add(resolved);
            }
        }

        if (step.Outputs is not null)
        {
            for (int i = 0; i < step.Outputs.Count; i++)
            {
                AddResolved(step.Outputs[i]);
            }
        }

        if (step.Options is not null)
        {
            foreach (KeyValuePair<string, string> kvp in step.Options)
            {
                if (OutputOptionKeys.Contains(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    AddResolved(kvp.Value);
                }
            }
        }

        return paths;
    }

    private static SortedDictionary<string, string> CollectDeclaredPathHashes(
        IReadOnlyList<string> paths,
        string workDir,
        CancellationToken cancellationToken)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(paths[i]);
            if (File.Exists(full))
            {
                string key = NormalizeHashKey(full, workDir);
                map[key] = CliWritePolicy.ComputeFileSha256(full, cancellationToken);
            }
            else if (Directory.Exists(full))
            {
                string[] files = Directory.GetFiles(full, "*", SearchOption.AllDirectories);
                Array.Sort(files, StringComparer.Ordinal);
                for (int f = 0; f < files.Length; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string key = NormalizeHashKey(files[f], workDir);
                    map[key] = CliWritePolicy.ComputeFileSha256(files[f], cancellationToken);
                }
            }
        }

        return map;
    }

    private static string NormalizeHashKey(string fullPath, string workDir)
    {
        if (SafePathValidator.IsPathWithinRoot(workDir, fullPath, allowEqualToRoot: false))
        {
            return Path.GetRelativePath(workDir, fullPath).Replace('\\', '/');
        }

        return fullPath.Replace('\\', '/');
    }

    private static bool HashMapsEqual(
        SortedDictionary<string, string>? left,
        SortedDictionary<string, string>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (leftCount == 0)
        {
            return true;
        }

        foreach (KeyValuePair<string, string> kvp in left!)
        {
            if (!right!.TryGetValue(kvp.Key, out string? otherVal)
                || !string.Equals(kvp.Value, otherVal, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeStepDefinitionSha256(CliRecipeStep step, Dictionary<string, string>? variables)
    {
        var canonical = new
        {
            id = step.Id,
            action = step.Action.Trim().ToLowerInvariant(),
            dependsOn = step.DependsOn?.OrderBy(static d => d, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>(),
            inputs = ExpandList(step.Inputs, variables),
            outputs = ExpandList(step.Outputs, variables),
            options = new SortedDictionary<string, string>(ExpandOptions(step.Options, variables), StringComparer.Ordinal),
            args = ExpandList(step.Args, variables)
        };

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(canonical, CliStructuredJson.Compact);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexStringLower(digest);
    }

    private static void ValidateStepPaths(
        CliRecipeStep step,
        Dictionary<string, string>? variables,
        string workDir,
        List<CliRecipeValidationDiagnostic> diagnostics)
    {
        if (step.Inputs is not null)
        {
            for (int i = 0; i < step.Inputs.Count; i++)
            {
                ValidateInputPathSyntax(step.Inputs[i], variables, workDir, step.Id, $"inputs[{i}]", diagnostics);
            }
        }

        if (step.Outputs is not null)
        {
            for (int i = 0; i < step.Outputs.Count; i++)
            {
                ValidateOutputPathContainment(step.Outputs[i], variables, workDir, step.Id, $"outputs[{i}]", diagnostics);
            }
        }

        if (step.Preconditions?.RequireInputsExist is not null)
        {
            for (int i = 0; i < step.Preconditions.RequireInputsExist.Count; i++)
            {
                ValidateInputPathSyntax(step.Preconditions.RequireInputsExist[i], variables, workDir, step.Id, $"preconditions.requireInputsExist[{i}]", diagnostics);
            }
        }

        if (step.Preconditions?.RequireOutputsAbsent is not null)
        {
            for (int i = 0; i < step.Preconditions.RequireOutputsAbsent.Count; i++)
            {
                ValidateOutputPathContainment(step.Preconditions.RequireOutputsAbsent[i], variables, workDir, step.Id, $"preconditions.requireOutputsAbsent[{i}]", diagnostics);
            }
        }

        if (step.Options is not null)
        {
            foreach (KeyValuePair<string, string> kvp in step.Options)
            {
                if (OutputOptionKeys.Contains(kvp.Key))
                {
                    ValidateOutputPathContainment(kvp.Value, variables, workDir, step.Id, $"options.{kvp.Key}", diagnostics);
                }
                else if (InputPathOptionKeys.Contains(kvp.Key))
                {
                    string expandedVal = ExpandVariables(kvp.Value ?? string.Empty, variables);
                    if (IsScopedAssetKeyTargetOption(step.Action, kvp.Key, expandedVal))
                    {
                        continue;
                    }

                    ValidateInputPathSyntax(kvp.Value, variables, workDir, step.Id, $"options.{kvp.Key}", diagnostics);
                }
            }
        }

        if (step.Args is not null)
        {
            for (int i = 0; i < step.Args.Count; i++)
            {
                string expanded = ExpandVariables(step.Args[i], variables);
                if (ContainsTraversalOrControl(expanded))
                {
                    diagnostics.Add(new CliRecipeValidationDiagnostic(
                        "Error",
                        "RECIPE_UNSAFE_ARG",
                        $"Step '{step.Id}' argument contains disallowed traversal or control characters: '{step.Args[i]}'.",
                        StepId: step.Id,
                        Field: $"args[{i}]"));
                    continue;
                }

                string flagPart = expanded;
                string? inlineValue = null;
                int eqIdx = expanded.IndexOf('=');
                if (eqIdx > 0 && expanded.StartsWith('-'))
                {
                    flagPart = expanded.Substring(0, eqIdx);
                    inlineValue = expanded.Substring(eqIdx + 1);
                }

                if (ForbiddenOutputArgFlags.Contains(flagPart))
                {
                    diagnostics.Add(new CliRecipeValidationDiagnostic(
                        "Error",
                        "RECIPE_UNSAFE_ARG",
                        $"Output-redirecting or in-place flag '{flagPart}' is disallowed in step.args; declare outputs via step.outputs or step.options.",
                        StepId: step.Id,
                        Field: $"args[{i}]"));
                    continue;
                }

                if (InputArgFlags.Contains(flagPart))
                {
                    string? rawPathArg = inlineValue;
                    string argField = $"args[{i}]";
                    if (rawPathArg is null && i + 1 < step.Args.Count)
                    {
                        rawPathArg = step.Args[++i];
                        argField = $"args[{i}]";
                    }

                    if (!string.IsNullOrWhiteSpace(rawPathArg))
                    {
                        string expandedArgPath = ExpandVariables(rawPathArg, variables);
                        bool isScopedTarget = (string.Equals(flagPart, "--target", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(flagPart, "-t", StringComparison.OrdinalIgnoreCase))
                            && IsScopedAssetKeyTargetAction(step.Action)
                            && expandedArgPath.Contains('#', StringComparison.Ordinal);
                        if (!isScopedTarget)
                        {
                            ValidateInputPathSyntax(rawPathArg, variables, workDir, step.Id, argField, diagnostics);
                        }
                    }
                }
            }
        }
    }

    private static bool IsScopedAssetKeyTargetAction(string? action)
        => string.Equals(action?.Trim(), "deps", StringComparison.OrdinalIgnoreCase)
            || string.Equals(action?.Trim(), "impact", StringComparison.OrdinalIgnoreCase);

    private static bool IsScopedAssetKeyTargetOption(string? action, string optionKey, string expandedValue)
        => string.Equals(optionKey, "target", StringComparison.OrdinalIgnoreCase)
            && IsScopedAssetKeyTargetAction(action)
            && expandedValue.Contains('#', StringComparison.Ordinal);

    private static void ValidateOutputPathContainment(
        string? rawPath,
        Dictionary<string, string>? variables,
        string workDir,
        string stepId,
        string field,
        List<CliRecipeValidationDiagnostic> diagnostics)
    {
        string expanded = ExpandVariables(rawPath ?? string.Empty, variables).Trim();
        if (string.IsNullOrWhiteSpace(expanded))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_EMPTY_OUTPUT_PATH",
                $"Step '{stepId}' has an empty output path at '{field}'.",
                StepId: stepId,
                Field: field));
            return;
        }

        string trimmed = expanded.TrimEnd('/', '\\');
        if (!SafePathValidator.TryResolveSafeOutputPath(workDir, trimmed, out _, out string? err))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_UNSAFE_OUTPUT_PATH",
                $"Output path '{rawPath}' in step '{stepId}' is unsafe or escapes recipe workspace: {err}",
                StepId: stepId,
                Field: field));
        }
    }

    private static void ValidateInputPathSyntax(
        string? rawPath,
        Dictionary<string, string>? variables,
        string workDir,
        string stepId,
        string field,
        List<CliRecipeValidationDiagnostic> diagnostics)
    {
        string expanded = ExpandVariables(rawPath ?? string.Empty, variables).Trim();
        if (string.IsNullOrWhiteSpace(expanded))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_EMPTY_INPUT_PATH",
                $"Step '{stepId}' has an empty input path at '{field}'.",
                StepId: stepId,
                Field: field));
            return;
        }

        if (ContainsTraversalOrControl(expanded))
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_UNSAFE_INPUT_PATH",
                $"Input path '{rawPath}' in step '{stepId}' contains disallowed traversal, UNC/device prefix, or control characters.",
                StepId: stepId,
                Field: field));
            return;
        }

        if (!Path.IsPathRooted(expanded))
        {
            string trimmed = expanded.TrimEnd('/', '\\');
            if (!SafePathValidator.TryResolveSafeOutputPath(workDir, trimmed, out _, out string? err))
            {
                diagnostics.Add(new CliRecipeValidationDiagnostic(
                    "Error",
                    "RECIPE_UNSAFE_INPUT_PATH",
                    $"Relative input path '{rawPath}' in step '{stepId}' escapes recipe workspace: {err}",
                    StepId: stepId,
                    Field: field));
            }
        }
    }

    private static bool TryResolveContainedDirectoryPath(
        string rootDir,
        string relativeDir,
        out string resolvedDir,
        out string? error)
    {
        resolvedDir = rootDir;
        string trimmed = (relativeDir ?? string.Empty).Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0 || trimmed == ".")
        {
            error = null;
            return true;
        }

        return SafePathValidator.TryResolveSafeOutputPath(rootDir, trimmed, out resolvedDir, out error);
    }

    private static string ResolveStepInputPath(string rawPath, string workDir)
    {
        string trimmed = rawPath.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(workDir, trimmed));
    }

    private static string ResolveStepOutputPath(string rawPath, string workDir)
    {
        string trimmed = rawPath.Trim().TrimEnd('/', '\\');
        return SafePathValidator.ResolveSafeOutputPath(workDir, trimmed);
    }

    private static bool ContainsTraversalOrControl(string value)
    {
        if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] < 0x20 || value[i] == 0x7F)
            {
                return true;
            }
        }

        string[] parts = value.Replace('\\', '/').Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "..")
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindFailedDependency(CliRecipeStep step, Dictionary<string, CliRecipeStepStatus> statusById)
    {
        if (step.DependsOn is null || step.DependsOn.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < step.DependsOn.Count; i++)
        {
            string depId = step.DependsOn[i];
            if (!statusById.TryGetValue(depId, out CliRecipeStepStatus depStatus)
                || depStatus is not (CliRecipeStepStatus.Succeeded
                    or CliRecipeStepStatus.SkippedResumed
                    or CliRecipeStepStatus.Planned
                    or CliRecipeStepStatus.WouldSkipResumed))
            {
                return depId;
            }
        }

        return null;
    }

    private static string ExpandVariables(string text, Dictionary<string, string>? variables)
    {
        if (string.IsNullOrEmpty(text) || variables is null || variables.Count == 0)
        {
            return text;
        }

        string result = text;
        foreach (KeyValuePair<string, string> kvp in variables)
        {
            result = result.Replace("{{" + kvp.Key + "}}", kvp.Value ?? string.Empty, StringComparison.Ordinal);
        }

        return result;
    }

    private static List<string> ExpandList(List<string>? items, Dictionary<string, string>? variables)
    {
        if (items is null || items.Count == 0)
        {
            return new List<string>(0);
        }

        var result = new List<string>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            result.Add(ExpandVariables(items[i], variables));
        }

        return result;
    }

    private static Dictionary<string, string> ExpandOptions(
        Dictionary<string, string>? options,
        Dictionary<string, string>? variables)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (options is null)
        {
            return result;
        }

        foreach (KeyValuePair<string, string> kvp in options)
        {
            result[kvp.Key] = ExpandVariables(kvp.Value ?? string.Empty, variables);
        }

        return result;
    }

    private static void AppendCommonFlags(List<string> argv, bool noLocalProfiles, bool noDecompCache)
    {
        if (noLocalProfiles) argv.Add("--no-local-profiles");
        if (noDecompCache) argv.Add("--no-decompression-cache");
    }

    private static void AppendInputs(List<string> argv, Dictionary<string, string> options, List<string> inputs, string workDir)
    {
        if (options.TryGetValue("input", out string? explicitInput) && !string.IsNullOrWhiteSpace(explicitInput))
        {
            argv.Add("--input");
            argv.Add(ResolveStepInputPath(explicitInput, workDir));
        }

        for (int i = 0; i < inputs.Count; i++)
        {
            argv.Add("--input");
            argv.Add(inputs[i]);
        }
    }

    private static string ResolvePrimaryInput(Dictionary<string, string> options, List<string> inputs, string workDir)
    {
        if (options.TryGetValue("input", out string? explicitInput) && !string.IsNullOrWhiteSpace(explicitInput))
        {
            return ResolveStepInputPath(explicitInput, workDir);
        }

        return inputs.Count > 0 ? inputs[0] : string.Empty;
    }

    private static string? ResolvePrimaryOutput(Dictionary<string, string> options, List<string> outputs, string workDir)
    {
        if (options.TryGetValue("output", out string? explicitOut) && !string.IsNullOrWhiteSpace(explicitOut))
        {
            return ResolveStepOutputPath(explicitOut, workDir);
        }

        return outputs.Count > 0 ? outputs[0] : null;
    }

    private static string? GetOption(Dictionary<string, string> options, string key)
        => options.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val) ? val : null;

    private static bool GetBoolOption(Dictionary<string, string> options, string key, bool defaultValue)
    {
        if (!options.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return bool.TryParse(raw.Trim(), out bool parsed) ? parsed : defaultValue;
    }

    private static void AppendOptionIfPresent(List<string> argv, string flag, Dictionary<string, string> options, string key)
    {
        if (options.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
        {
            argv.Add(flag);
            argv.Add(val);
        }
    }

    private static void CheckAdditionalProperties(
        Dictionary<string, JsonElement>? additional,
        string scope,
        string? stepId,
        List<CliRecipeValidationDiagnostic> diagnostics)
    {
        if (additional is null || additional.Count == 0)
        {
            return;
        }

        foreach (string key in additional.Keys)
        {
            diagnostics.Add(new CliRecipeValidationDiagnostic(
                "Error",
                "RECIPE_UNKNOWN_PROPERTY",
                $"Unknown property '{key}' in '{scope}'.",
                StepId: stepId,
                Field: $"{scope}.{key}"));
        }
    }

    private static bool IsValidSlug(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        if (id.StartsWith('.') || id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < id.Length; i++)
        {
            char ch = id[i];
            if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidStepId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        for (int i = 0; i < id.Length; i++)
        {
            char ch = id[i];
            if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch is '.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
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
