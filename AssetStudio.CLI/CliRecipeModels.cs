#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.CLI
{
    public enum CliRecipeStepStatus
    {
        Planned = 0,
        Succeeded = 1,
        SkippedResumed = 2,
        WouldSkipResumed = 3,
        BlockedPrecondition = 4,
        SkippedDependencyFailed = 5,
        Failed = 6,
        Cancelled = 7
    }

    public sealed record CliRecipeValidationDiagnostic(
        string Severity,
        string Code,
        string Message,
        string? StepId = null,
        string? Field = null);

    public sealed record CliRecipeValidationResult(
        bool IsValid,
        string RecipeId,
        IReadOnlyList<string> ExecutionOrder,
        IReadOnlyList<CliRecipeValidationDiagnostic> Diagnostics);

    public sealed class CliRecipeStepPreconditions
    {
        [JsonPropertyName("requireInputsExist")]
        public List<string>? RequireInputsExist { get; set; }

        [JsonPropertyName("requireOutputsAbsent")]
        public List<string>? RequireOutputsAbsent { get; set; }

        [JsonPropertyName("requirePreviousStepsSucceeded")]
        public bool RequirePreviousStepsSucceeded { get; set; } = true;

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class CliRecipeStep
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("dependsOn")]
        public List<string>? DependsOn { get; set; }

        [JsonPropertyName("preconditions")]
        public CliRecipeStepPreconditions? Preconditions { get; set; }

        [JsonPropertyName("inputs")]
        public List<string>? Inputs { get; set; }

        [JsonPropertyName("outputs")]
        public List<string>? Outputs { get; set; }

        [JsonPropertyName("options")]
        public Dictionary<string, string>? Options { get; set; }

        [JsonPropertyName("args")]
        public List<string>? Args { get; set; }

        [JsonPropertyName("continueOnError")]
        public bool? ContinueOnError { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class CliRecipeDocument
    {
        public const int CurrentSchemaVersion = 1;
        public const int MaxRecipeJsonBytes = 8 * 1024 * 1024;

        public static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("workingDirectory")]
        public string? WorkingDirectory { get; set; }

        [JsonPropertyName("stopOnError")]
        public bool StopOnError { get; set; } = true;

        [JsonPropertyName("variables")]
        public Dictionary<string, string>? Variables { get; set; }

        [JsonPropertyName("steps")]
        public List<CliRecipeStep> Steps { get; set; } = new();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }

        public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

        public static CliRecipeDocument FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Recipe JSON cannot be empty.");
            }

            if (Encoding.UTF8.GetByteCount(json) > MaxRecipeJsonBytes)
            {
                throw new InvalidDataException($"Recipe JSON exceeds maximum allowed size of {MaxRecipeJsonBytes} bytes.");
            }

            CliRecipeDocument? doc = JsonSerializer.Deserialize<CliRecipeDocument>(json, SerializerOptions);
            if (doc is null)
            {
                throw new InvalidDataException("Recipe JSON deserialized to null.");
            }

            return doc;
        }

        public static CliRecipeDocument LoadFromFile(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
            {
                throw new FileNotFoundException($"Recipe file not found: '{fullPath}'.", fullPath);
            }

            if (fi.Length > MaxRecipeJsonBytes)
            {
                throw new InvalidDataException($"Recipe file '{fullPath}' exceeds maximum allowed size of {MaxRecipeJsonBytes} bytes.");
            }

            return FromJson(File.ReadAllText(fullPath, Encoding.UTF8));
        }
    }

    public sealed class CliRecipeStepResult
    {
        public string StepId { get; init; } = string.Empty;
        public string Action { get; init; } = string.Empty;
        public CliRecipeStepStatus Status { get; init; }
        public int ExitCode { get; init; }
        public long ElapsedMs { get; init; }
        public long ManagedMemoryBeforeBytes { get; init; }
        public long ManagedMemoryAfterBytes { get; init; }
        public long ManagedMemoryDeltaBytes { get; init; }
        public long AllocatedBytesDelta { get; init; }
        public bool ResumedFromManifest { get; init; }
        public string? ResumeReason { get; init; }
        public string StepDefinitionSha256 { get; init; } = string.Empty;
        public SortedDictionary<string, string> InputHashes { get; init; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> OutputHashes { get; init; } = new(StringComparer.Ordinal);
        public string? Error { get; init; }
    }

    public sealed class CliRecipeRunManifest
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string RecipeId { get; init; } = string.Empty;
        public string RecipeName { get; init; } = string.Empty;
        public string RecipeSha256 { get; init; } = string.Empty;
        public bool DryRun { get; init; }
        public string? ResumedFromManifestPath { get; init; }
        public CliToolMetadata Tool { get; init; } = CliToolMetadata.Capture();
        public DateTimeOffset StartedUtc { get; init; }
        public DateTimeOffset CompletedUtc { get; init; }
        public long TotalElapsedMs { get; init; }
        public int ExitCode { get; init; }
        public string ExitCodeName { get; init; } = string.Empty;
        public int SucceededSteps { get; init; }
        public int SkippedResumedSteps { get; init; }
        public int PlannedSteps { get; init; }
        public int FailedSteps { get; init; }
        public int BlockedSteps { get; init; }
        public List<CliRecipeStepResult> Steps { get; init; } = new();

        public string ToJson() => JsonSerializer.Serialize(this, CliRecipeDocument.SerializerOptions);

        public static CliRecipeRunManifest FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Recipe run manifest JSON cannot be empty.");
            }

            CliRecipeRunManifest? parsed = JsonSerializer.Deserialize<CliRecipeRunManifest>(json, CliRecipeDocument.SerializerOptions);
            if (parsed is null)
            {
                throw new InvalidDataException("Recipe run manifest JSON deserialized to null.");
            }

            return parsed;
        }
    }
}
