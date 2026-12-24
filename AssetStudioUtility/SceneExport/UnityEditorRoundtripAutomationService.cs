#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.SceneExport.Recovery;

namespace AssetStudio;

public enum UnityEditorExecutionStatus
{
    ExecutedInUnityEditor = 0,
    OfflineValidatedEditorNotInstalled = 1,
    UnityEditorFailed = 2,
    OfflineValidationFailed = 3
}

public enum UnityReconstructionLossCategory
{
    InevitableBuildLoss = 0,
    Approximation = 1,
    MissingReference = 2,
    ImportError = 3,
    CompilationError = 4
}

public sealed class UnityReconstructionLossEntry
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UnityReconstructionLossCategory LossCategory { get; init; }

    public string Severity { get; init; } = "Warning";
    public string Code { get; init; } = string.Empty;
    public string AssetPath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
}

public sealed class UnityEditorInstallationInfo
{
    public string ExecutablePath { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string DiscoverySource { get; init; } = string.Empty;
}

public sealed record UnityEditorProcessInvocation(
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string ProjectDirectory,
    string LogFilePath,
    TimeSpan Timeout);

public sealed record UnityEditorProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false);

public sealed class UnityEditorRoundtripOptions
{
    public required string ProjectDirectory { get; init; }
    public string? ExplicitUnityEditorPath { get; init; }
    public string? VerifierScriptSourcePath { get; init; }
    public string? ReportOutputPath { get; init; }
    public bool AllowOfflineValidationWhenEditorUnavailable { get; init; } = true;
    public bool ValidateCSharpStubCompilation { get; init; } = true;
    public bool ValidateMultiResolutionUi { get; init; } = true;
    public IReadOnlyList<UiViewportResolution>? UiResolutions { get; init; }
    public TimeSpan EditorTimeout { get; init; } = TimeSpan.FromMinutes(10);
    public bool SkipAutoDiscovery { get; init; } = false;
    public Func<UnityEditorProcessInvocation, CancellationToken, UnityEditorProcessResult>? ProcessRunnerOverride { get; init; }
}

public sealed class UnityReconstructionCountComparison
{
    public string Pipeline { get; init; } = "BuiltIn";
    public string ExpectedPipeline { get; init; } = "BuiltIn";
    public string VerifiedPipeline { get; init; } = "BuiltIn";
    public int ExpectedGameObjects { get; init; }
    public int VerifiedGameObjects { get; init; }
    public int ExpectedComponents { get; init; }
    public int VerifiedComponents { get; init; }
    public int ExpectedMeshes { get; init; }
    public int VerifiedMeshes { get; init; }
    public int MissingFbxMeshes { get; init; }
    public int ExpectedMaterials { get; init; }
    public int VerifiedMaterials { get; init; }
    public int PinkErrorMaterials { get; init; }
    public int NullShaderMaterials { get; init; }
    public int ExpectedTextures { get; init; }
    public int VerifiedTextures { get; init; }
    public int NormalMapTextures { get; init; }
    public int LinearNonNormalTextures { get; init; }
    public int SrgbTextures { get; init; }
    public int ExpectedTerrains { get; init; }
    public int VerifiedTerrains { get; init; }
    public int ExpectedPrefabInstances { get; init; }
    public int VerifiedPrefabInstances { get; init; }
    public int ExpectedUiCanvases { get; init; }
    public int VerifiedUiCanvases { get; init; }
    public int ExpectedTmpComponents { get; init; }
    public int VerifiedTmpComponents { get; init; }
    public int ExpectedUiToolkitAssets { get; init; }
    public int VerifiedUiToolkitAssets { get; init; }
    public int UxmlFiles { get; init; }
    public int UssFiles { get; init; }
    public int TssFiles { get; init; }
    public int PanelSettingsAssets { get; init; }
    public int ScriptsRecoveredSource { get; init; }
    public int ScriptsApproximateDecompiled { get; init; }
    public int ScriptsStructuralStub { get; init; }
    public int ScriptsUnavailable { get; init; }
    public int MissingScripts { get; init; }
}

public sealed class UnityReconstructionIntegrityReport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public int SchemaVersion { get; init; } = 1;
    public string GeneratedAtUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public string ProjectDirectory { get; init; } = string.Empty;
    public string UnityVersion { get; init; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UnityEditorExecutionStatus EditorExecutionStatus { get; init; }

    public string? UnityEditorPath { get; init; }
    public string? UnityEditorVersion { get; init; }
    public string? UnityEditorLogPath { get; init; }
    public int? UnityEditorExitCode { get; init; }
    public bool Passed { get; init; }
    public long ElapsedMs { get; init; }
    public UnityReconstructionCountComparison Counts { get; init; } = new();
    public UiMultiResolutionValidationReport? UiValidationReport { get; init; }
    public bool ScriptCompilationChecked { get; init; }
    public bool ScriptCompilationPassed { get; init; }
    public List<string> ScriptCompilationErrors { get; init; } = new();
    public int YamlFilesChecked { get; init; }
    public int MetaFilesChecked { get; init; }
    public int UnresolvedGuidReferences { get; init; }
    public int UxmlFilesValidated { get; init; }
    public int UssFilesValidated { get; init; }
    public List<UnityReconstructionLossEntry> LossRegister { get; init; } = new();
    public SortedDictionary<string, int> LossCountsByCategory { get; init; } = new(StringComparer.Ordinal);
    public string SummaryMessage { get; init; } = string.Empty;

    public string ToJson()
        => JsonSerializer.Serialize(this, ReportJsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal);

    public void WriteReportJson(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(full, ToJson(), Utf8NoBom);
    }
}

/// <summary>
/// Automates real Unity Editor batchmode roundtrip verification (Built-in, URP, HDRP) when a Unity Editor
/// installation is available, and performs honest comprehensive offline project/pipeline/YAML/UXML/USS/UI/C#-stub
/// integrity verification when Unity Editor is not installed on the current host.
/// </summary>
public sealed class UnityEditorRoundtripAutomationService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex UnityCsErrorRegex = new(@"\berror CS\d{4}\b.*", RegexOptions.Compiled);
    private static readonly Regex ExternalGuidRegex = new(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);
    private static readonly Regex Hex32Regex = new(@"^[0-9a-fA-F]{32}$", RegexOptions.Compiled);

    private static readonly HashSet<string> KnownOfficialUnityPackageGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        // Built-in sentinel GUIDs
        "0000000000000000e000000000000000",
        "0000000000000000f000000000000000",
        // URP shaders & pipeline assets
        UnityProjectExporterService.UrpLitShaderGuid,
        UnityProjectExporterService.UrpSimpleLitShaderGuid,
        UnityProjectExporterService.UrpUnlitShaderGuid,
        UnityProjectExporterService.UrpBakedLitShaderGuid,
        UnityProjectExporterService.UrpComplexLitShaderGuid,
        UnityProjectExporterService.UrpTerrainLitShaderGuid,
        UnityProjectExporterService.UrpParticlesLitShaderGuid,
        UnityProjectExporterService.UrpParticlesSimpleLitShaderGuid,
        UnityProjectExporterService.UrpParticlesUnlitShaderGuid,
        UnityProjectExporterService.UrpSpriteLitShaderGuid,
        UnityProjectExporterService.UrpSpriteUnlitShaderGuid,
        UnityProjectExporterService.UrpSpriteMaskShaderGuid,
        UnityProjectExporterService.UrpSpeedTree7ShaderGuid,
        UnityProjectExporterService.UrpSpeedTree7BillboardShaderGuid,
        UnityProjectExporterService.UrpSpeedTree8ShaderGuid,
        UnityProjectExporterService.UrpAssetVersionScriptGuid,
        UnityProjectExporterService.UrpPipelineAssetScriptGuid,
        UnityProjectExporterService.UrpRendererDataScriptGuid,
        UnityProjectExporterService.UrpDefaultPostProcessDataGuid,
        // HDRP shaders & pipeline assets
        UnityProjectExporterService.HdrpLitShaderGuid,
        UnityProjectExporterService.HdrpLitTessellationShaderGuid,
        UnityProjectExporterService.HdrpLayeredLitShaderGuid,
        UnityProjectExporterService.HdrpLayeredLitTessellationShaderGuid,
        UnityProjectExporterService.HdrpUnlitShaderGuid,
        UnityProjectExporterService.HdrpTerrainLitShaderGuid,
        UnityProjectExporterService.HdrpDecalShaderGuid,
        UnityProjectExporterService.HdrpAxfShaderGuid,
        UnityProjectExporterService.HdrpAssetVersionScriptGuid,
        UnityProjectExporterService.HdrpPipelineAssetScriptGuid,
        // UGUI & EventSystems
        "86710e43de46f6f4bac7c8e50813a599", "4e29b1a8efbd4b44bb3f3716e73f07ff", "0cd44c1031e13a943bb63640046fad76",
        "3245ec927659c4140ac4f8d17403cc18", "0d0b652f32a2cc243917e4028fa0f046", "dc42784cf147c0c48a680349fa168899",
        "8a8695521f0d02e499659fee002a26c2", "30649d3a9faa99c48a7b1166b86bf2a0", "fe87c0e1cc204ed48ad3b37840f39efc",
        "d199490a83bb2b844b9695cbf13b01ef", "306cc8c2b49d7114eaa3623786fc2126", "31a19414c41e5ae4aae2af33fee712f6",
        "e19747de3f5aca642ab2be37e372fb86", "020ee4c1798a3d243a4b8cbfee6cac2d", "1344c3c82d62a2a41a3576d8abb8e3ea",
        "3312d7739989d2b4e91e6319e9a96d76", "2a4db7a114972834c8e4117be1d82ba3", "1aa08ab6e0800fa44ae55d278d1423e3",
        "7a98125502f715b4b83cfb77b434e436", "cfabb0440166ab443bba8876756fdfa9", "67db9e8f0e2ae9c40bc1e2b64352a6b4",
        "5f7201a12d95ffc409449d95f23cf332", "9085046f02f69544eb97fd06b6048fe2", "2fafe2cfe61f6974895a912c3755e8f1",
        "59f8146938fff824cb5fd77236b75775", "76c392e42b5098c458856cdf6ecaaaa1", "d0b148fe25e99eb48b9724523833bab1",
        "56666c5a40171f54783dd416a44f42bf", "c49b4cc203aa6414fae5c798d1d0e7d6", "4f231c4fb786f3946a6b90b886c48677",
        "2d49b7c1bcd2e07499844da127be038d",
        // TextMeshPro
        "f4688fdb7df04437aeb418b961361dc5", "9541d86e2fd84c1d9990edf0852d74ab", "7b743370ac3e4ec2a1668f5455a8ef8a",
        "2da0c512f12947e489f739169773d7ca", "ca819640f53b48919bf7774744f7f15e", "07994bfe8b0e4adb97d706de5dea48d5",
        "058cba836c1846c3aa1c5fd2e28aea77", "71c1514a6bd24e1e882cebbe1904ce04", "84a92b25f83d49b9bc132d206b370281",
        "54d21f6ece3b46479f0c328f8c6007e0", "ab2114bdc8544297b417dfefe9f1e410"
    };

    private static readonly HashSet<string> KnownUrpShaderGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        UnityProjectExporterService.UrpLitShaderGuid,
        UnityProjectExporterService.UrpSimpleLitShaderGuid,
        UnityProjectExporterService.UrpUnlitShaderGuid,
        UnityProjectExporterService.UrpBakedLitShaderGuid,
        UnityProjectExporterService.UrpComplexLitShaderGuid,
        UnityProjectExporterService.UrpTerrainLitShaderGuid,
        UnityProjectExporterService.UrpParticlesLitShaderGuid,
        UnityProjectExporterService.UrpParticlesSimpleLitShaderGuid,
        UnityProjectExporterService.UrpParticlesUnlitShaderGuid,
        UnityProjectExporterService.UrpSpriteLitShaderGuid,
        UnityProjectExporterService.UrpSpriteUnlitShaderGuid,
        UnityProjectExporterService.UrpSpriteMaskShaderGuid,
        UnityProjectExporterService.UrpSpeedTree7ShaderGuid,
        UnityProjectExporterService.UrpSpeedTree7BillboardShaderGuid,
        UnityProjectExporterService.UrpSpeedTree8ShaderGuid
    };

    private static readonly HashSet<string> KnownHdrpShaderGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        UnityProjectExporterService.HdrpLitShaderGuid,
        UnityProjectExporterService.HdrpLitTessellationShaderGuid,
        UnityProjectExporterService.HdrpLayeredLitShaderGuid,
        UnityProjectExporterService.HdrpLayeredLitTessellationShaderGuid,
        UnityProjectExporterService.HdrpUnlitShaderGuid,
        UnityProjectExporterService.HdrpTerrainLitShaderGuid,
        UnityProjectExporterService.HdrpDecalShaderGuid,
        UnityProjectExporterService.HdrpAxfShaderGuid
    };

    /// <summary>
    /// Discovers installed Unity Editor binaries from explicit path, UNITY_EDITOR_EXE, UNITY_EDITORS,
    /// Unity Hub editors.json / editors-v2.json, and standard OS install locations.
    /// </summary>
    public static List<UnityEditorInstallationInfo> DiscoverUnityEditors(string? explicitEditorPath = null)
    {
        var results = new List<UnityEditorInstallationInfo>();
        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryAddEditor(string? candidatePath, string? versionHint, string source)
        {
            if (string.IsNullOrWhiteSpace(candidatePath)) return;
            try
            {
                var full = Path.GetFullPath(candidatePath.Trim().Trim('"'));
                if (!File.Exists(full)) return;
                if (!seenPaths.Add(full)) return;
                string ver = !string.IsNullOrWhiteSpace(versionHint)
                    ? versionHint.Trim()
                    : InferUnityVersionFromEditorPath(full);
                results.Add(new UnityEditorInstallationInfo
                {
                    ExecutablePath = full,
                    Version = ver,
                    DiscoverySource = source
                });
            }
            catch
            {
            }
        }

        void ScanEditorRootDirectory(string? rootDir, string source)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return;
            try
            {
                foreach (var versionDir in Directory.EnumerateDirectories(rootDir))
                {
                    var versionName = Path.GetFileName(versionDir);
                    if (OperatingSystem.IsWindows())
                    {
                        TryAddEditor(Path.Combine(versionDir, "Editor", "Unity.exe"), versionName, source);
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        TryAddEditor(Path.Combine(versionDir, "Unity.app", "Contents", "MacOS", "Unity"), versionName, source);
                    }
                    else
                    {
                        TryAddEditor(Path.Combine(versionDir, "Editor", "Unity"), versionName, source);
                    }
                }
            }
            catch
            {
            }
        }

        // 1) Explicit path
        TryAddEditor(explicitEditorPath, null, "Explicit");

        // 2) UNITY_EDITOR_EXE
        TryAddEditor(Environment.GetEnvironmentVariable("UNITY_EDITOR_EXE"), null, "EnvUnityEditorExe");

        // 3) UNITY_EDITORS root directory
        ScanEditorRootDirectory(Environment.GetEnvironmentVariable("UNITY_EDITORS"), "EnvUnityEditorsDir");

        // 4) Unity Hub editors.json / editors-v2.json
        foreach (var hubConfigDir in GetUnityHubConfigDirectories())
        {
            if (!Directory.Exists(hubConfigDir)) continue;
            foreach (var jsonName in new[] { "editors-v2.json", "editors.json" })
            {
                var jsonPath = Path.Combine(hubConfigDir, jsonName);
                if (!File.Exists(jsonPath)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                    ParseUnityHubEditorsJson(doc.RootElement, TryAddEditor);
                }
                catch
                {
                }
            }
        }

        // 5) Standard OS install locations
        foreach (var stdRoot in GetStandardUnityInstallRoots())
        {
            ScanEditorRootDirectory(stdRoot, "StandardInstallPath");
        }

        return results;
    }

    /// <summary>
    /// Selects the best Unity Editor installation matching the target project's Unity version
    /// (exact match -> same major.minor -> same major -> newest installed).
    /// </summary>
    public static UnityEditorInstallationInfo? SelectBestUnityEditor(
        IReadOnlyList<UnityEditorInstallationInfo> installations,
        string? targetProjectUnityVersion)
    {
        if (installations == null || installations.Count == 0)
        {
            return null;
        }

        // Explicit choice always wins if present.
        var explicitInstall = installations.FirstOrDefault(static i => string.Equals(i.DiscoverySource, "Explicit", StringComparison.Ordinal));
        if (explicitInstall != null)
        {
            return explicitInstall;
        }

        if (string.IsNullOrWhiteSpace(targetProjectUnityVersion))
        {
            return installations.OrderByDescending(static i => ParseUnityVersionKey(i.Version)).First();
        }

        var trimmedTarget = targetProjectUnityVersion.Trim();
        var exact = installations.FirstOrDefault(i => string.Equals(i.Version, trimmedTarget, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        var (tMaj, tMin, _) = ParseUnityVersionKey(trimmedTarget);
        var sameMajorMinor = installations
            .Where(i =>
            {
                var (m, n, _) = ParseUnityVersionKey(i.Version);
                return m == tMaj && n == tMin;
            })
            .OrderByDescending(static i => ParseUnityVersionKey(i.Version))
            .FirstOrDefault();
        if (sameMajorMinor != null)
        {
            return sameMajorMinor;
        }

        var sameMajor = installations
            .Where(i => ParseUnityVersionKey(i.Version).Major == tMaj)
            .OrderByDescending(static i => ParseUnityVersionKey(i.Version))
            .FirstOrDefault();
        if (sameMajor != null)
        {
            return sameMajor;
        }

        return installations.OrderByDescending(static i => ParseUnityVersionKey(i.Version)).First();
    }

    /// <summary>
    /// Runs end-to-end roundtrip verification against a reconstructed Unity project directory.
    /// Executes real Unity Editor batchmode when available; otherwise performs full honest offline validation.
    /// </summary>
    public UnityReconstructionIntegrityReport RunRoundtripVerification(
        UnityEditorRoundtripOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();

        string projectDir = Path.GetFullPath(options.ProjectDirectory);
        string projectUnityVersion = ReadProjectVersionTxt(projectDir);
        var manifest = TryReadExportManifest(projectDir);
        string expectedPipeline = manifest?.EffectiveRenderPipeline ?? DetectPipelineFromProjectFiles(projectDir);

        var lossRegister = new List<UnityReconstructionLossEntry>();

        // Always perform structural offline audit (YAML, GUIDs, UXML/USS, script provenance, pipeline assets, multi-res UI).
        var offlineAudit = RunOfflineProjectAudit(projectDir, expectedPipeline, manifest, options, lossRegister, cancellationToken);

        // Attempt Unity Editor discovery unless skipped.
        UnityEditorInstallationInfo? selectedEditor = null;
        if (!string.IsNullOrWhiteSpace(options.ExplicitUnityEditorPath) || options.ProcessRunnerOverride != null)
        {
            if (!string.IsNullOrWhiteSpace(options.ExplicitUnityEditorPath) && (File.Exists(options.ExplicitUnityEditorPath) || options.ProcessRunnerOverride != null))
            {
                selectedEditor = new UnityEditorInstallationInfo
                {
                    ExecutablePath = options.ExplicitUnityEditorPath,
                    Version = InferUnityVersionFromEditorPath(options.ExplicitUnityEditorPath),
                    DiscoverySource = "Explicit"
                };
            }
        }

        if (selectedEditor == null && !options.SkipAutoDiscovery)
        {
            var discovered = DiscoverUnityEditors(options.ExplicitUnityEditorPath);
            selectedEditor = SelectBestUnityEditor(discovered, projectUnityVersion);
        }

        UnityEditorExecutionStatus execStatus;
        string? editorPath = null;
        string? editorVersion = null;
        string? editorLogPath = null;
        int? editorExitCode = null;

        UnityReconstructionCountComparison counts;

        if (selectedEditor != null)
        {
            editorPath = selectedEditor.ExecutablePath;
            editorVersion = string.IsNullOrWhiteSpace(selectedEditor.Version) ? projectUnityVersion : selectedEditor.Version;
            var batchResult = ExecuteUnityEditorBatchmode(
                projectDir,
                selectedEditor.ExecutablePath,
                options,
                offlineAudit,
                manifest,
                lossRegister,
                cancellationToken);

            editorLogPath = batchResult.LogFilePath;
            editorExitCode = batchResult.ExitCode;
            counts = batchResult.Counts;
            execStatus = batchResult.Succeeded
                ? UnityEditorExecutionStatus.ExecutedInUnityEditor
                : UnityEditorExecutionStatus.UnityEditorFailed;
        }
        else
        {
            counts = BuildOfflineCountComparison(expectedPipeline, manifest, offlineAudit);
            bool hasHardOfflineErrors = lossRegister.Any(static l =>
                l.LossCategory is UnityReconstructionLossCategory.ImportError or UnityReconstructionLossCategory.CompilationError
                && string.Equals(l.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                || offlineAudit.UnresolvedGuidReferences > 0
                || (offlineAudit.ScriptCompilationChecked && !offlineAudit.ScriptCompilationPassed);

            if (!options.AllowOfflineValidationWhenEditorUnavailable)
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "UnityEditorNotInstalled",
                    AssetPath = projectDir,
                    Message = "Unity Editor executable was not found and offline validation fallback was disabled.",
                    Source = "UnityEditorDiscovery"
                });
                execStatus = UnityEditorExecutionStatus.UnityEditorFailed;
            }
            else
            {
                execStatus = hasHardOfflineErrors
                    ? UnityEditorExecutionStatus.OfflineValidationFailed
                    : UnityEditorExecutionStatus.OfflineValidatedEditorNotInstalled;
            }
        }

        // Incorporate manifest-reported build losses & shader approximations honestly.
        AppendManifestLosses(manifest, lossRegister);

        sw.Stop();

        var lossCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var cat in Enum.GetNames<UnityReconstructionLossCategory>())
        {
            lossCounts[cat] = 0;
        }
        for (int i = 0; i < lossRegister.Count; i++)
        {
            var key = lossRegister[i].LossCategory.ToString();
            lossCounts[key] = lossCounts.TryGetValue(key, out int cur) ? cur + 1 : 1;
        }

        bool passed = execStatus is UnityEditorExecutionStatus.ExecutedInUnityEditor or UnityEditorExecutionStatus.OfflineValidatedEditorNotInstalled
            && counts.PinkErrorMaterials == 0
            && counts.NullShaderMaterials == 0
            && counts.MissingFbxMeshes == 0
            && (!offlineAudit.ScriptCompilationChecked || offlineAudit.ScriptCompilationPassed)
            && !lossRegister.Any(static l =>
                l.LossCategory is UnityReconstructionLossCategory.ImportError or UnityReconstructionLossCategory.CompilationError
                && string.Equals(l.Severity, "Error", StringComparison.OrdinalIgnoreCase));

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"[{execStatus}] Pipeline={counts.VerifiedPipeline} Passed={passed} GOs={counts.VerifiedGameObjects}/{counts.ExpectedGameObjects} Mats={counts.VerifiedMaterials} (pink={counts.PinkErrorMaterials}, null={counts.NullShaderMaterials}) Meshes={counts.VerifiedMeshes} Textures={counts.VerifiedTextures} Canvases={counts.VerifiedUiCanvases} TMP={counts.VerifiedTmpComponents} UiToolkit={counts.VerifiedUiToolkitAssets} Scripts(rec={counts.ScriptsRecoveredSource}, approx={counts.ScriptsApproximateDecompiled}, stub={counts.ScriptsStructuralStub}, unavail={counts.ScriptsUnavailable}, missing={counts.MissingScripts}) Losses={lossRegister.Count}");

        var report = new UnityReconstructionIntegrityReport
        {
            ProjectDirectory = projectDir,
            UnityVersion = projectUnityVersion,
            EditorExecutionStatus = execStatus,
            UnityEditorPath = editorPath,
            UnityEditorVersion = editorVersion,
            UnityEditorLogPath = editorLogPath,
            UnityEditorExitCode = editorExitCode,
            Passed = passed,
            ElapsedMs = sw.ElapsedMilliseconds,
            Counts = counts,
            UiValidationReport = offlineAudit.UiValidationReport,
            ScriptCompilationChecked = offlineAudit.ScriptCompilationChecked,
            ScriptCompilationPassed = offlineAudit.ScriptCompilationPassed,
            ScriptCompilationErrors = offlineAudit.ScriptCompilationErrors,
            YamlFilesChecked = offlineAudit.YamlFilesChecked,
            MetaFilesChecked = offlineAudit.MetaFilesChecked,
            UnresolvedGuidReferences = offlineAudit.UnresolvedGuidReferences,
            UxmlFilesValidated = offlineAudit.UxmlFilesValidated,
            UssFilesValidated = offlineAudit.UssFilesValidated,
            LossRegister = lossRegister,
            LossCountsByCategory = lossCounts,
            SummaryMessage = summary
        };

        if (!string.IsNullOrWhiteSpace(options.ReportOutputPath))
        {
            report.WriteReportJson(options.ReportOutputPath);
        }

        return report;
    }

    // =========================================================================
    // Real Unity Editor Batchmode Execution & Log/Report Reconciliation
    // =========================================================================

    private sealed class BatchmodeExecutionResult
    {
        public bool Succeeded { get; init; }
        public int ExitCode { get; init; }
        public string LogFilePath { get; init; } = string.Empty;
        public required UnityReconstructionCountComparison Counts { get; init; }
    }

    private BatchmodeExecutionResult ExecuteUnityEditorBatchmode(
        string projectDir,
        string editorExePath,
        UnityEditorRoundtripOptions options,
        OfflineAuditData offlineAudit,
        UnityProjectExportManifest? manifest,
        List<UnityReconstructionLossEntry> lossRegister,
        CancellationToken cancellationToken)
    {
        var editorDir = Path.Combine(projectDir, "Assets", "Editor");
        Directory.CreateDirectory(editorDir);
        var injectedVerifierPath = Path.Combine(editorDir, "UnitySrpRoundtripVerifier.cs");
        if (!File.Exists(injectedVerifierPath))
        {
            string? sourceVerifier = ResolveVerifierScriptSourcePath(options.VerifierScriptSourcePath);
            if (!string.IsNullOrEmpty(sourceVerifier) && File.Exists(sourceVerifier))
            {
                File.Copy(sourceVerifier, injectedVerifierPath, overwrite: true);
            }
            else
            {
                File.WriteAllText(injectedVerifierPath, EmbeddedFallbackVerifierCSharp, Utf8NoBom);
            }
        }

        string logPath = Path.Combine(projectDir, "unity_roundtrip_editor.log");
        string args = $"-batchmode -nographics -quit -projectPath \"{projectDir}\" -executeMethod UnitySrpRoundtripVerifier.Run -logFile \"{logPath}\"";

        var invocation = new UnityEditorProcessInvocation(
            ExecutablePath: editorExePath,
            Arguments: args,
            WorkingDirectory: projectDir,
            ProjectDirectory: projectDir,
            LogFilePath: logPath,
            Timeout: options.EditorTimeout);

        var procResult = options.ProcessRunnerOverride != null
            ? options.ProcessRunnerOverride(invocation, cancellationToken)
            : RunProcessDefault(invocation, cancellationToken);

        bool logHasCriticalErrors = false;
        if (File.Exists(logPath))
        {
            logHasCriticalErrors = ParseUnityEditorLogStreaming(logPath, lossRegister);
        }

        if (procResult.TimedOut)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "UnityEditorTimeout",
                AssetPath = projectDir,
                Message = $"Unity Editor batchmode execution timed out after {options.EditorTimeout.TotalSeconds:0.#}s.",
                Source = "UnityEditorLog"
            });
        }
        else if (procResult.ExitCode != 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "UnityEditorNonZeroExit",
                AssetPath = logPath,
                Message = $"Unity Editor exited with non-zero code {procResult.ExitCode}.",
                Source = "UnityEditorLog"
            });
        }

        string verifierReportPath = Path.Combine(projectDir, "srp_roundtrip_report.json");
        if (!File.Exists(verifierReportPath))
        {
            verifierReportPath = Path.Combine(projectDir, "roundtrip_report.json");
        }

        UnityReconstructionCountComparison counts;
        bool verifierReportValid = false;
        if (File.Exists(verifierReportPath))
        {
            counts = ReconcileUnityVerifierReport(verifierReportPath, manifest, offlineAudit, lossRegister, out verifierReportValid);
        }
        else
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingVerifierReport",
                AssetPath = verifierReportPath,
                Message = "Unity Editor batchmode completed without emitting srp_roundtrip_report.json.",
                Source = "UnityEditorVerifier"
            });
            counts = BuildOfflineCountComparison(manifest?.EffectiveRenderPipeline ?? offlineAudit.DetectedPipeline, manifest, offlineAudit);
        }

        bool succeeded = !procResult.TimedOut
            && procResult.ExitCode == 0
            && !logHasCriticalErrors
            && verifierReportValid
            && counts.PinkErrorMaterials == 0
            && counts.NullShaderMaterials == 0
            && counts.MissingFbxMeshes == 0;

        return new BatchmodeExecutionResult
        {
            Succeeded = succeeded,
            ExitCode = procResult.ExitCode,
            LogFilePath = logPath,
            Counts = counts
        };
    }

    private static bool ParseUnityEditorLogStreaming(string logPath, List<UnityReconstructionLossEntry> lossRegister)
    {
        bool foundCritical = false;
        using var sr = new StreamReader(logPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        int lineNum = 0;
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            lineNum++;
            if (UnityCsErrorRegex.IsMatch(line))
            {
                foundCritical = true;
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.CompilationError,
                    Severity = "Error",
                    Code = "UnityEditorCompileError",
                    AssetPath = $"{Path.GetFileName(logPath)}:{lineNum}",
                    Message = line.Trim(),
                    Source = "UnityEditorLog"
                });
            }
            else if (line.Contains("ImportFBX Errors", StringComparison.OrdinalIgnoreCase)
                || line.Contains("File is corrupted", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Shader error in", StringComparison.OrdinalIgnoreCase)
                || line.Contains("An error occurred while resolving packages", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Failed to resolve packages", StringComparison.OrdinalIgnoreCase))
            {
                foundCritical = true;
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "UnityEditorImportError",
                    AssetPath = $"{Path.GetFileName(logPath)}:{lineNum}",
                    Message = line.Trim(),
                    Source = "UnityEditorLog"
                });
            }
        }
        return foundCritical;
    }

    private static UnityReconstructionCountComparison ReconcileUnityVerifierReport(
        string reportPath,
        UnityProjectExportManifest? manifest,
        OfflineAuditData offlineAudit,
        List<UnityReconstructionLossEntry> lossRegister,
        out bool verifierOk)
    {
        verifierOk = true;
        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        var r = doc.RootElement;

        int ReadJsonInt(string prop, int fallback = 0)
            => r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : fallback;
        string ReadJsonStr(string prop, string fallback = "")
            => r.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? fallback) : fallback;

        string expectedPipeline = manifest?.EffectiveRenderPipeline ?? offlineAudit.DetectedPipeline;
        string activePipelineAsset = ReadJsonStr("activeRenderPipelineAsset");
        string verifiedPipeline = ReadJsonStr("effectiveRenderPipeline");
        if (string.IsNullOrWhiteSpace(verifiedPipeline))
        {
            if (activePipelineAsset.Contains("Universal", StringComparison.OrdinalIgnoreCase) || ReadJsonInt("resolvedUrpMaterials") > 0)
                verifiedPipeline = "URP";
            else if (activePipelineAsset.Contains("HD", StringComparison.OrdinalIgnoreCase) || ReadJsonInt("resolvedHdrpMaterials") > 0)
                verifiedPipeline = "HDRP";
            else
                verifiedPipeline = "BuiltIn";
        }

        int verifierErrors = ReadJsonInt("verifierErrorCount");
        if (verifierErrors > 0)
        {
            verifierOk = false;
            if (r.TryGetProperty("verifierErrors", out var errArr) && errArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var errEl in errArr.EnumerateArray())
                {
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.ImportError,
                        Severity = "Error",
                        Code = "UnityVerifierError",
                        AssetPath = reportPath,
                        Message = errEl.GetString() ?? "Unity verifier error",
                        Source = "UnityEditorVerifier"
                    });
                }
            }
        }

        int pinkMats = ReadJsonInt("pinkErrorMaterials");
        int nullMats = ReadJsonInt("nullShaderMaterials");
        int missingMeshes = ReadJsonInt("missingFbxMeshes");
        int missingScripts = ReadJsonInt("missingScripts");

        if (pinkMats > 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "PinkErrorMaterials",
                AssetPath = "Assets/Materials",
                Message = $"Unity imported {pinkMats} material(s) with Hidden/InternalErrorShader (pink).",
                Source = "UnityEditorVerifier"
            });
        }
        if (nullMats > 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "NullShaderMaterials",
                AssetPath = "Assets/Materials",
                Message = $"Unity imported {nullMats} material(s) with null shaders.",
                Source = "UnityEditorVerifier"
            });
        }
        if (missingMeshes > 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingFbxMeshes",
                AssetPath = "Assets/Meshes",
                Message = $"Unity reported {missingMeshes} FBX file(s) with no imported Mesh sub-assets.",
                Source = "UnityEditorVerifier"
            });
        }
        if (missingScripts > 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.MissingReference,
                Severity = "Warning",
                Code = "MissingMonoBehaviourScripts",
                AssetPath = "Assets/Scenes",
                Message = $"Unity detected {missingScripts} GameObject component(s) with Missing Script references.",
                Source = "UnityEditorVerifier"
            });
        }

        int expectedGos = manifest?.Statistics.GameObjects ?? offlineAudit.GameObjects;
        int verifiedGos = ReadJsonInt("sceneGameObjects", offlineAudit.GameObjects);
        if (expectedGos > 0 && verifiedGos < expectedGos)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Warning",
                Code = "GameObjectCountMismatch",
                AssetPath = "Assets/Scenes",
                Message = $"Expected {expectedGos} GameObject(s) from manifest, Unity imported {verifiedGos}.",
                Source = "UnityEditorVerifier"
            });
        }

        return new UnityReconstructionCountComparison
        {
            Pipeline = verifiedPipeline,
            ExpectedPipeline = expectedPipeline,
            VerifiedPipeline = verifiedPipeline,
            ExpectedGameObjects = expectedGos,
            VerifiedGameObjects = verifiedGos,
            ExpectedComponents = manifest != null ? SumManifestComponents(manifest.Statistics) : offlineAudit.Components,
            VerifiedComponents = offlineAudit.Components,
            ExpectedMeshes = manifest?.Statistics.UniqueMeshes ?? offlineAudit.MeshFiles,
            VerifiedMeshes = ReadJsonInt("totalMeshes", offlineAudit.MeshFiles),
            MissingFbxMeshes = missingMeshes,
            ExpectedMaterials = manifest?.Statistics.UniqueMaterials ?? offlineAudit.MaterialFiles,
            VerifiedMaterials = ReadJsonInt("totalMaterials", offlineAudit.MaterialFiles),
            PinkErrorMaterials = pinkMats,
            NullShaderMaterials = nullMats,
            ExpectedTextures = manifest?.Statistics.UniqueTextures ?? offlineAudit.TextureFiles,
            VerifiedTextures = ReadJsonInt("totalTextures", offlineAudit.TextureFiles),
            NormalMapTextures = ReadJsonInt("normalMapTextures", offlineAudit.NormalMapTextures),
            LinearNonNormalTextures = ReadJsonInt("linearNonNormalTextures", offlineAudit.LinearNonNormalTextures),
            SrgbTextures = ReadJsonInt("srgbTextures", offlineAudit.SrgbTextures),
            ExpectedTerrains = manifest?.Statistics.Terrains ?? offlineAudit.Terrains,
            VerifiedTerrains = ReadJsonInt("terrainMeshValid") > 0 ? Math.Max(1, offlineAudit.Terrains) : offlineAudit.Terrains,
            ExpectedPrefabInstances = manifest?.Statistics.PrefabInstances ?? offlineAudit.PrefabInstances,
            VerifiedPrefabInstances = offlineAudit.PrefabInstances,
            ExpectedUiCanvases = manifest?.Statistics.Canvases ?? offlineAudit.UiCanvases,
            VerifiedUiCanvases = ReadJsonInt("uiCanvasCount", offlineAudit.UiCanvases),
            ExpectedTmpComponents = offlineAudit.UiValidationReport?.TotalTextMeshProComponents ?? offlineAudit.TmpComponents,
            VerifiedTmpComponents = ReadJsonInt("tmpComponentCount", offlineAudit.TmpComponents),
            ExpectedUiToolkitAssets = manifest?.Statistics.UiToolkitAssets ?? offlineAudit.UiToolkitTotal,
            VerifiedUiToolkitAssets = ReadJsonInt("uiToolkitAssetCount", offlineAudit.UiToolkitTotal),
            UxmlFiles = offlineAudit.UxmlFiles,
            UssFiles = offlineAudit.UssFiles,
            TssFiles = offlineAudit.TssFiles,
            PanelSettingsAssets = offlineAudit.PanelSettingsAssets,
            ScriptsRecoveredSource = ReadJsonInt("recoveredScriptsCount", offlineAudit.ScriptsRecoveredSource),
            ScriptsApproximateDecompiled = ReadJsonInt("approximateScriptsCount", offlineAudit.ScriptsApproximateDecompiled),
            ScriptsStructuralStub = ReadJsonInt("structuralStubScriptsCount", offlineAudit.ScriptsStructuralStub),
            ScriptsUnavailable = offlineAudit.ScriptsUnavailable,
            MissingScripts = missingScripts
        };
    }

    // =========================================================================
    // Comprehensive Honest Offline Project Verification
    // =========================================================================

    private sealed class OfflineAuditData
    {
        public string DetectedPipeline = "BuiltIn";
        public int GameObjects;
        public int Components;
        public int MeshFiles;
        public int MaterialFiles;
        public int PinkErrorMaterials;
        public int NullShaderMaterials;
        public int TextureFiles;
        public int NormalMapTextures;
        public int LinearNonNormalTextures;
        public int SrgbTextures;
        public int Terrains;
        public int PrefabInstances;
        public int UiCanvases;
        public int TmpComponents;
        public int UxmlFiles;
        public int UssFiles;
        public int TssFiles;
        public int PanelSettingsAssets;
        public int UiToolkitTotal => UxmlFiles + UssFiles + TssFiles + PanelSettingsAssets;
        public int ScriptsRecoveredSource;
        public int ScriptsApproximateDecompiled;
        public int ScriptsStructuralStub;
        public int ScriptsUnavailable;
        public int MissingScripts;
        public int YamlFilesChecked;
        public int MetaFilesChecked;
        public int UnresolvedGuidReferences;
        public int UxmlFilesValidated;
        public int UssFilesValidated;
        public bool ScriptCompilationChecked;
        public bool ScriptCompilationPassed = true;
        public List<string> ScriptCompilationErrors = new();
        public UiMultiResolutionValidationReport? UiValidationReport;
    }

    private OfflineAuditData RunOfflineProjectAudit(
        string projectDir,
        string expectedPipeline,
        UnityProjectExportManifest? manifest,
        UnityEditorRoundtripOptions options,
        List<UnityReconstructionLossEntry> lossRegister,
        CancellationToken cancellationToken)
    {
        var data = new OfflineAuditData { DetectedPipeline = expectedPipeline };
        var assetsDir = Path.Combine(projectDir, "Assets");
        var projectSettingsDir = Path.Combine(projectDir, "ProjectSettings");

        // 1) Core project directories & settings
        if (!Directory.Exists(assetsDir))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingAssetsDirectory",
                AssetPath = assetsDir,
                Message = "Exported Unity project is missing the required Assets/ directory.",
                Source = "OfflineValidator"
            });
            return data;
        }

        if (!File.Exists(Path.Combine(projectSettingsDir, "ProjectVersion.txt")))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingProjectVersion",
                AssetPath = "ProjectSettings/ProjectVersion.txt",
                Message = "Missing ProjectSettings/ProjectVersion.txt.",
                Source = "OfflineValidator"
            });
        }

        if (!File.Exists(Path.Combine(projectSettingsDir, "TagManager.asset")))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Warning",
                Code = "MissingTagManager",
                AssetPath = "ProjectSettings/TagManager.asset",
                Message = "Missing ProjectSettings/TagManager.asset.",
                Source = "OfflineValidator"
            });
        }

        // 2) Packages/manifest.json validation
        var packagesManifestPath = Path.Combine(projectDir, "Packages", "manifest.json");
        var declaredPackages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(packagesManifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(packagesManifestPath));
                if (doc.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in deps.EnumerateObject())
                    {
                        declaredPackages[p.Name] = p.Value.GetString() ?? string.Empty;
                    }
                }
            }
            catch (Exception ex)
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "InvalidPackagesManifestJson",
                    AssetPath = "Packages/manifest.json",
                    Message = $"Packages/manifest.json failed to parse: {ex.Message}",
                    Source = "OfflineValidator"
                });
            }
        }

        // 3) Collect all .meta GUIDs and detect duplicates / invalid formats
        var projectGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var metaPath in Directory.EnumerateFiles(assetsDir, "*.meta", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            data.MetaFilesChecked++;
            string relMeta = Path.GetRelativePath(projectDir, metaPath).Replace('\\', '/');
            var (guid, isNormalMap, isLinearTex, isTextureImporter) = InspectMetaFileStreaming(metaPath);
            if (string.IsNullOrEmpty(guid) || !Hex32Regex.IsMatch(guid))
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "InvalidMetaGuid",
                    AssetPath = relMeta,
                    Message = $"Meta file '{relMeta}' is missing a valid 32-character hex GUID.",
                    Source = "OfflineValidator"
                });
                continue;
            }

            if (projectGuids.TryGetValue(guid, out var existingRel))
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "DuplicateAssetGuid",
                    AssetPath = relMeta,
                    Message = $"Duplicate Unity GUID '{guid}' shared by '{existingRel}' and '{relMeta}'.",
                    Source = "OfflineValidator"
                });
            }
            else
            {
                projectGuids[guid] = relMeta;
            }

            if (isTextureImporter)
            {
                var assetRel = relMeta[..^5];
                if (assetRel.StartsWith("Assets/Textures/", StringComparison.OrdinalIgnoreCase))
                {
                    data.TextureFiles++;
                    if (isNormalMap) data.NormalMapTextures++;
                    else if (isLinearTex) data.LinearNonNormalTextures++;
                    else data.SrgbTextures++;
                }
            }
        }

        var knownGuidSet = new HashSet<string>(projectGuids.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var official in KnownOfficialUnityPackageGuids) knownGuidSet.Add(official);

        // 4) Pipeline validation (BuiltIn / URP / HDRP)
        ValidateRenderPipelineOffline(projectDir, expectedPipeline, declaredPackages, projectGuids, data, lossRegister);

        // 5) Count meshes (.fbx / .obj under Assets/Meshes)
        var meshesDir = Path.Combine(assetsDir, "Meshes");
        if (Directory.Exists(meshesDir))
        {
            foreach (var meshFile in Directory.EnumerateFiles(meshesDir, "*.*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(meshFile);
                if (ext.Equals(".fbx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase))
                {
                    data.MeshFiles++;
                    if (new FileInfo(meshFile).Length == 0)
                    {
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.ImportError,
                            Severity = "Error",
                            Code = "EmptyMeshFile",
                            AssetPath = Path.GetRelativePath(projectDir, meshFile).Replace('\\', '/'),
                            Message = "Exported mesh file is 0 bytes.",
                            Source = "OfflineValidator"
                        });
                    }
                }
            }
        }

        // 6) Streaming YAML syntax & GUID referential integrity across .unity, .prefab, .mat, .asset, .vfx, .terrainlayer
        foreach (var filePath in Directory.EnumerateFiles(assetsDir, "*.*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".unity" or ".prefab" or ".mat" or ".asset" or ".vfx" or ".terrainlayer")
            {
                data.YamlFilesChecked++;
                ValidateYamlFileStreaming(projectDir, filePath, ext, expectedPipeline, knownGuidSet, data, lossRegister);
            }
            else if (ext == ".uxml")
            {
                data.UxmlFiles++;
                var uxmlVal = UiMultiResolutionValidator.ValidateUxmlFile(filePath);
                data.UxmlFilesValidated++;
                if (!uxmlVal.IsValid)
                {
                    foreach (var err in uxmlVal.Errors)
                    {
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.ImportError,
                            Severity = "Error",
                            Code = "InvalidUxmlDocument",
                            AssetPath = Path.GetRelativePath(projectDir, filePath).Replace('\\', '/'),
                            Message = err,
                            Source = "OfflineValidator"
                        });
                    }
                }
            }
            else if (ext is ".uss" or ".tss")
            {
                if (ext == ".tss") data.TssFiles++;
                else data.UssFiles++;
                var ussVal = UiMultiResolutionValidator.ValidateUssFile(filePath);
                data.UssFilesValidated++;
                if (!ussVal.IsValid)
                {
                    foreach (var err in ussVal.Errors)
                    {
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.ImportError,
                            Severity = "Error",
                            Code = ext == ".tss" ? "InvalidTssStylesheet" : "InvalidUssStylesheet",
                            AssetPath = Path.GetRelativePath(projectDir, filePath).Replace('\\', '/'),
                            Message = err,
                            Source = "OfflineValidator"
                        });
                    }
                }
            }
        }

        // 7) Audit Scripts provenance under Assets/Scripts & optional C# stub compilation check
        var scriptsDir = Path.Combine(assetsDir, "Scripts");
        var stubFilesToCompile = new List<string>();
        var scriptGuidsInAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(scriptsDir))
        {
            foreach (var csPath in Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relCs = Path.GetRelativePath(projectDir, csPath).Replace('\\', '/');
                var metaGuid = InspectMetaFileStreaming(csPath + ".meta").Guid;
                if (!string.IsNullOrEmpty(metaGuid)) scriptGuidsInAssets.Add(metaGuid);

                MonoBehaviourStubGenerator.TryParseScriptRecoveryHeaderFromFile(csPath, out var recKind, out var origin);
                switch (recKind)
                {
                    case ScriptRecoveryKind.RecoveredSource:
                        data.ScriptsRecoveredSource++;
                        break;
                    case ScriptRecoveryKind.ApproximateDecompiled:
                        data.ScriptsApproximateDecompiled++;
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.Approximation,
                            Severity = "Info",
                            Code = "ApproximateDecompiledScript",
                            AssetPath = relCs,
                            Message = $"Script '{relCs}' was recovered via conservative/approximate decompilation ({origin}).",
                            Source = "OfflineValidator"
                        });
                        break;
                    case ScriptRecoveryKind.StructuralStub:
                        data.ScriptsStructuralStub++;
                        stubFilesToCompile.Add(csPath);
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.InevitableBuildLoss,
                            Severity = "Info",
                            Code = "StructuralStubNoRuntimeBehavior",
                            AssetPath = relCs,
                            Message = $"Script '{relCs}' is a structural serialization stub ({origin}) — runtime method behavior is not recovered.",
                            Source = "OfflineValidator"
                        });
                        break;
                    default:
                        data.ScriptsUnavailable++;
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.InevitableBuildLoss,
                            Severity = "Warning",
                            Code = "UnavailableScriptRecovery",
                            AssetPath = relCs,
                            Message = $"Script '{relCs}' could not be recovered.",
                            Source = "OfflineValidator"
                        });
                        break;
                }
            }
        }

        // Count scripts referenced in manifest that have neither official package GUID nor an exported .cs file.
        if (manifest != null)
        {
            foreach (var sref in manifest.ScriptsReferenced)
            {
                if (sref.SourceOrigin == ScriptSourceOrigin.OfficialUnityPackage
                    || KnownOfficialUnityPackageGuids.Contains(sref.DeterministicGuid))
                {
                    continue;
                }
                if (!scriptGuidsInAssets.Contains(sref.DeterministicGuid))
                {
                    data.ScriptsUnavailable++;
                    data.MissingScripts += Math.Max(1, sref.InstanceCount);
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.MissingReference,
                        Severity = "Warning",
                        Code = "UnresolvedCustomScriptGuid",
                        AssetPath = $"{sref.Assembly}::{sref.ClassName}",
                        Message = $"Custom script '{sref.ClassName}' ({sref.DeterministicGuid}) is referenced by {sref.InstanceCount} MonoBehaviour(s) without an emitted .cs file.",
                        Source = "OfflineValidator"
                    });
                }
            }
        }

        // Real C# compilation verification of generated structural stubs against minimal UnityEngine shims.
        if (options.ValidateCSharpStubCompilation && stubFilesToCompile.Count > 0)
        {
            data.ScriptCompilationChecked = true;
            var (compPassed, compErrors) = CompileGeneratedStubsWithMinimalUnityShim(stubFilesToCompile, cancellationToken);
            data.ScriptCompilationPassed = compPassed;
            data.ScriptCompilationErrors.AddRange(compErrors);
            foreach (var err in compErrors)
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.CompilationError,
                    Severity = "Error",
                    Code = "CSharpStubCompileError",
                    AssetPath = "Assets/Scripts",
                    Message = err,
                    Source = "CSharpCompilerCheck"
                });
            }
        }

        // 8) Multi-resolution Canvas/TMP UI layout validation
        if (options.ValidateMultiResolutionUi)
        {
            data.UiValidationReport = UiMultiResolutionValidator.ValidateUnityProjectDirectory(
                projectDir,
                options.UiResolutions,
                knownGuidSet);

            if (data.UiValidationReport != null)
            {
                foreach (var uiIssue in data.UiValidationReport.Issues)
                {
                    var cat = uiIssue.Kind is UiLayoutIssueKind.MissingFontOrAtlasReference or UiLayoutIssueKind.MissingSpriteReference
                        ? UnityReconstructionLossCategory.MissingReference
                        : UnityReconstructionLossCategory.Approximation;
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = cat,
                        Severity = uiIssue.Severity.ToString(),
                        Code = $"UiLayout_{uiIssue.Kind}",
                        AssetPath = uiIssue.ElementPath,
                        Message = $"[{uiIssue.ResolutionName}] {uiIssue.Message}",
                        Source = "UiMultiResolutionValidator"
                    });
                }
            }
        }

        return data;
    }

    private static void ValidateRenderPipelineOffline(
        string projectDir,
        string expectedPipeline,
        Dictionary<string, string> declaredPackages,
        Dictionary<string, string> projectGuids,
        OfflineAuditData data,
        List<UnityReconstructionLossEntry> lossRegister)
    {
        bool isUrp = string.Equals(expectedPipeline, "URP", StringComparison.OrdinalIgnoreCase);
        bool isHdrp = string.Equals(expectedPipeline, "HDRP", StringComparison.OrdinalIgnoreCase);

        if (!isUrp && !isHdrp)
        {
            data.DetectedPipeline = "BuiltIn";
            return;
        }

        data.DetectedPipeline = isUrp ? "URP" : "HDRP";
        string requiredPkg = isUrp ? "com.unity.render-pipelines.universal" : "com.unity.render-pipelines.high-definition";
        if (!declaredPackages.ContainsKey(requiredPkg))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingSrpPackageDependency",
                AssetPath = "Packages/manifest.json",
                Message = $"Expected SRP package '{requiredPkg}' is not declared in Packages/manifest.json.",
                Source = "OfflineValidator"
            });
        }

        string pipelineAssetFile = isUrp ? "Assets/Settings/ExportedUrpAsset.asset" : "Assets/Settings/ExportedHdrpAsset.asset";
        string pipelineAssetFull = Path.Combine(projectDir, pipelineAssetFile.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(pipelineAssetFull))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingSrpPipelineAsset",
                AssetPath = pipelineAssetFile,
                Message = $"Required {data.DetectedPipeline} pipeline asset '{pipelineAssetFile}' is missing.",
                Source = "OfflineValidator"
            });
            return;
        }

        string pipelineGuid = InspectMetaFileStreaming(pipelineAssetFull + ".meta").Guid;
        if (string.IsNullOrEmpty(pipelineGuid) || !projectGuids.ContainsKey(pipelineGuid))
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingSrpPipelineAssetMeta",
                AssetPath = pipelineAssetFile + ".meta",
                Message = $"Missing valid .meta GUID for '{pipelineAssetFile}'.",
                Source = "OfflineValidator"
            });
            return;
        }

        foreach (var (settingRel, expectedNeedle) in new[]
        {
            ("ProjectSettings/GraphicsSettings.asset", $"m_CustomRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}"),
            ("ProjectSettings/QualitySettings.asset", $"customRenderPipeline: {{fileID: 11400000, guid: {pipelineGuid}, type: 2}}")
        })
        {
            var full = Path.Combine(projectDir, settingRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full) || !File.ReadAllText(full).Contains(expectedNeedle, StringComparison.Ordinal))
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "UnwiredSrpProjectSettings",
                    AssetPath = settingRel,
                    Message = $"'{settingRel}' does not wire active {data.DetectedPipeline} pipeline GUID '{pipelineGuid}'.",
                    Source = "OfflineValidator"
                });
            }
        }
    }

    private static void ValidateYamlFileStreaming(
        string projectDir,
        string filePath,
        string ext,
        string expectedPipeline,
        HashSet<string> knownGuidSet,
        OfflineAuditData data,
        List<UnityReconstructionLossEntry> lossRegister)
    {
        string relPath = Path.GetRelativePath(projectDir, filePath).Replace('\\', '/');
        bool sawYamlHeader = false;
        bool isMaterial = ext == ".mat";
        bool isSceneOrPrefab = ext is ".unity" or ".prefab";
        bool isPanelSettings = ext == ".asset" && relPath.StartsWith("Assets/UI/", StringComparison.OrdinalIgnoreCase) && !relPath.StartsWith("Assets/UI/TMP/", StringComparison.OrdinalIgnoreCase);
        if (isMaterial) data.MaterialFiles++;
        if (isPanelSettings) data.PanelSettingsAssets++;

        bool inValidKw = false;
        bool inInvalidKw = false;
        HashSet<string>? validKws = isMaterial ? new HashSet<string>(StringComparer.Ordinal) : null;
        HashSet<string>? invalidKws = isMaterial ? new HashSet<string>(StringComparer.Ordinal) : null;
        bool matHasShaderRef = false;
        bool matShaderNull = false;
        string? matShaderGuid = null;
        bool matHasUrpAssetVersion = false;
        bool matHasHdrpAssetVersion = false;

        using var sr = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        int lineNum = 0;
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            lineNum++;
            if (lineNum == 1 && line.StartsWith("%YAML 1.1", StringComparison.Ordinal))
            {
                sawYamlHeader = true;
            }

            if (isSceneOrPrefab && line.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                int ampIdx = line.IndexOf('&');
                if (ampIdx > 7 && int.TryParse(line.AsSpan(7, ampIdx - 7).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int classId))
                {
                    if (classId == 1) data.GameObjects++;
                    else if (classId == 1001) data.PrefabInstances++;
                    else if (classId == 223) { data.UiCanvases++; data.Components++; }
                    else if (classId == 218) { data.Terrains++; data.Components++; }
                    else if (classId is not (29 or 104 or 157 or 196)) data.Components++;
                }
            }

            if (isSceneOrPrefab && line.Contains("m_Script:", StringComparison.Ordinal))
            {
                if (line.Contains("f4688fdb7df04437aeb418b961361dc5", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("9541d86e2fd84c1d9990edf0852d74ab", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("058cba836c1846c3aa1c5fd2e28aea77", StringComparison.OrdinalIgnoreCase))
                {
                    data.TmpComponents++;
                }
            }

            if (isMaterial)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("m_Shader:", StringComparison.Ordinal))
                {
                    matHasShaderRef = true;
                    if (trimmed.Contains("{fileID: 0}", StringComparison.Ordinal))
                    {
                        matShaderNull = true;
                    }
                    else
                    {
                        var gm = ExternalGuidRegex.Match(trimmed);
                        if (gm.Success) matShaderGuid = gm.Groups[1].Value.ToLowerInvariant();
                    }
                }
                else if (trimmed.StartsWith("m_ValidKeywords:", StringComparison.Ordinal))
                {
                    inValidKw = !trimmed.EndsWith("[]", StringComparison.Ordinal);
                    inInvalidKw = false;
                }
                else if (trimmed.StartsWith("m_InvalidKeywords:", StringComparison.Ordinal))
                {
                    inInvalidKw = !trimmed.EndsWith("[]", StringComparison.Ordinal);
                    inValidKw = false;
                }
                else if (inValidKw || inInvalidKw)
                {
                    if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        var kw = trimmed[2..].Trim().Trim('"');
                        if (inValidKw) validKws!.Add(kw);
                        else invalidKws!.Add(kw);
                    }
                    else if (trimmed.Length > 0 && !trimmed.StartsWith("#", StringComparison.Ordinal))
                    {
                        inValidKw = false;
                        inInvalidKw = false;
                    }
                }

                if (line.Contains(UnityProjectExporterService.UrpAssetVersionScriptGuid, StringComparison.OrdinalIgnoreCase))
                {
                    matHasUrpAssetVersion = true;
                }
                if (line.Contains(UnityProjectExporterService.HdrpAssetVersionScriptGuid, StringComparison.OrdinalIgnoreCase))
                {
                    matHasHdrpAssetVersion = true;
                }
            }

            // Check external GUID references (ignoring YAML comment lines).
            if (line.Contains("guid:", StringComparison.Ordinal) && !line.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                var matches = ExternalGuidRegex.Matches(line);
                for (int m = 0; m < matches.Count; m++)
                {
                    string guid = matches[m].Groups[1].Value.ToLowerInvariant();
                    if (!knownGuidSet.Contains(guid))
                    {
                        // Ignore m_Script references to unexported user scripts here (handled separately in script audit with clear provenance).
                        if (line.Contains("m_Script:", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        data.UnresolvedGuidReferences++;
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.MissingReference,
                            Severity = "Warning",
                            Code = "UnresolvedExternalGuid",
                            AssetPath = $"{relPath}:{lineNum}",
                            Message = $"YAML references GUID '{guid}' that does not exist in project .meta files or known official Unity packages.",
                            Source = "OfflineValidator"
                        });
                    }
                }
            }
        }

        if (!sawYamlHeader)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.ImportError,
                Severity = "Error",
                Code = "MissingYamlHeader",
                AssetPath = relPath,
                Message = $"Unity YAML file '{relPath}' is missing the required '%YAML 1.1' header.",
                Source = "OfflineValidator"
            });
        }

        if (isMaterial)
        {
            if (!matHasShaderRef || matShaderNull)
            {
                data.NullShaderMaterials++;
                data.PinkErrorMaterials++;
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = "NullMaterialShader",
                    AssetPath = relPath,
                    Message = $"Material '{relPath}' has a missing or null m_Shader reference.",
                    Source = "OfflineValidator"
                });
            }
            else if (string.Equals(expectedPipeline, "URP", StringComparison.OrdinalIgnoreCase))
            {
                bool isUiDefault = string.Equals(matShaderGuid, "0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase);
                if (!isUiDefault && (string.IsNullOrEmpty(matShaderGuid) || !KnownUrpShaderGuids.Contains(matShaderGuid)))
                {
                    data.PinkErrorMaterials++;
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.ImportError,
                        Severity = "Error",
                        Code = "NonUrpShaderInUrpProject",
                        AssetPath = relPath,
                        Message = $"Material '{relPath}' in URP project references non-URP shader GUID '{matShaderGuid}'.",
                        Source = "OfflineValidator"
                    });
                }
                if (!isUiDefault && !matHasUrpAssetVersion)
                {
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.Approximation,
                        Severity = "Warning",
                        Code = "MissingUrpAssetVersionSubAsset",
                        AssetPath = relPath,
                        Message = $"URP material '{relPath}' is missing URP AssetVersion sub-asset.",
                        Source = "OfflineValidator"
                    });
                }
            }
            else if (string.Equals(expectedPipeline, "HDRP", StringComparison.OrdinalIgnoreCase))
            {
                bool isUiDefault = string.Equals(matShaderGuid, "0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase);
                if (!isUiDefault && (string.IsNullOrEmpty(matShaderGuid) || !KnownHdrpShaderGuids.Contains(matShaderGuid)))
                {
                    data.PinkErrorMaterials++;
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.ImportError,
                        Severity = "Error",
                        Code = "NonHdrpShaderInHdrpProject",
                        AssetPath = relPath,
                        Message = $"Material '{relPath}' in HDRP project references non-HDRP shader GUID '{matShaderGuid}'.",
                        Source = "OfflineValidator"
                    });
                }
                if (!isUiDefault && !matHasHdrpAssetVersion)
                {
                    lossRegister.Add(new UnityReconstructionLossEntry
                    {
                        LossCategory = UnityReconstructionLossCategory.Approximation,
                        Severity = "Warning",
                        Code = "MissingHdrpAssetVersionSubAsset",
                        AssetPath = relPath,
                        Message = $"HDRP material '{relPath}' is missing HDRP AssetVersion sub-asset.",
                        Source = "OfflineValidator"
                    });
                }
            }

            if (validKws != null && invalidKws != null)
            {
                foreach (var kw in validKws)
                {
                    if (invalidKws.Contains(kw))
                    {
                        lossRegister.Add(new UnityReconstructionLossEntry
                        {
                            LossCategory = UnityReconstructionLossCategory.ImportError,
                            Severity = "Error",
                            Code = "MaterialKeywordOverlap",
                            AssetPath = relPath,
                            Message = $"Material '{relPath}' declares keyword '{kw}' in both m_ValidKeywords and m_InvalidKeywords.",
                            Source = "OfflineValidator"
                        });
                    }
                }
            }
        }
    }

    private static (string Guid, bool IsNormalMap, bool IsLinearTex, bool IsTextureImporter) InspectMetaFileStreaming(string metaPath)
    {
        if (!File.Exists(metaPath)) return (string.Empty, false, false, false);
        string guid = string.Empty;
        bool isTex = false;
        bool isNormal = false;
        bool srgb = true;

        try
        {
            using var sr = new StreamReader(metaPath, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                var t = line.Trim();
                if (string.IsNullOrEmpty(guid) && t.StartsWith("guid:", StringComparison.Ordinal))
                {
                    guid = t["guid:".Length..].Trim().ToLowerInvariant();
                }
                else if (t.StartsWith("TextureImporter:", StringComparison.Ordinal))
                {
                    isTex = true;
                }
                else if (isTex)
                {
                    if (t.StartsWith("textureType:", StringComparison.Ordinal) && t.EndsWith("1", StringComparison.Ordinal))
                    {
                        isNormal = true;
                    }
                    else if (t.StartsWith("sRGBTexture:", StringComparison.Ordinal) && t.EndsWith("0", StringComparison.Ordinal))
                    {
                        srgb = false;
                    }
                }
            }
        }
        catch
        {
        }

        return (guid, isNormal, !srgb, isTex);
    }

    // =========================================================================
    // Real C# Structural Stub Compilation Verification Against Minimal Unity Shim
    // =========================================================================

    /// <summary>
    /// Verifies that generated structural MonoBehaviour stubs compile with zero CS* errors against
    /// a minimal UnityEngine API shim using `dotnet build` in an isolated temporary directory.
    /// </summary>
    public static (bool Passed, List<string> Errors) CompileGeneratedStubsWithMinimalUnityShim(
        IReadOnlyList<string> csharpFilePaths,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        if (csharpFilePaths == null || csharpFilePaths.Count == 0)
        {
            return (true, errors);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_StubCompileCheck_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string shimPath = Path.Combine(tempDir, "UnityEngineMinimalShim.cs");
            File.WriteAllText(shimPath, MinimalUnityEngineShimCSharp, Utf8NoBom);

            var sb = new StringBuilder(1024);
            sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
            sb.AppendLine("  <PropertyGroup>");
            sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
            sb.AppendLine("    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>");
            sb.AppendLine("    <Nullable>disable</Nullable>");
            sb.AppendLine("    <WarningLevel>0</WarningLevel>");
            sb.AppendLine("    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
            sb.AppendLine("  </PropertyGroup>");
            sb.AppendLine("  <ItemGroup>");
            sb.AppendLine("    <Compile Include=\"UnityEngineMinimalShim.cs\" />");
            for (int i = 0; i < csharpFilePaths.Count; i++)
            {
                string srcPath = Path.GetFullPath(csharpFilePaths[i]);
                if (!File.Exists(srcPath)) continue;
                string localCopy = Path.Combine(tempDir, $"Stub_{i:D4}_{Path.GetFileName(srcPath)}");
                File.Copy(srcPath, localCopy, overwrite: true);
                sb.Append("    <Compile Include=\"").Append(Path.GetFileName(localCopy)).AppendLine("\" />");
            }
            sb.AppendLine("  </ItemGroup>");
            sb.AppendLine("</Project>");

            string csprojPath = Path.Combine(tempDir, "StubCompileCheck.csproj");
            File.WriteAllText(csprojPath, sb.ToString(), Utf8NoBom);

            var psi = new ProcessStartInfo("dotnet", $"build \"{csprojPath}\" --disable-build-servers --nologo -v quiet -p:UseSharedCompilation=false")
            {
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                errors.Add("Failed to launch dotnet CLI for C# stub compilation check.");
                return (false, errors);
            }

            using var processLease = AssetStudio.Processes.ManagedChildProcessRegistry.Register(proc);
            using var cancelReg = cancellationToken.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            bool exited = proc.WaitForExit(60_000);
            if (cancellationToken.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(5_000); } catch { }
                AsyncTaskObserver.Observe(stdoutTask, "UnityEditorRoundtrip.StubCompileStdoutCancel");
                AsyncTaskObserver.Observe(stderrTask, "UnityEditorRoundtrip.StubCompileStderrCancel");
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(5_000); } catch { }
                AsyncTaskObserver.Observe(stdoutTask, "UnityEditorRoundtrip.StubCompileStdoutTimeout");
                AsyncTaskObserver.Observe(stderrTask, "UnityEditorRoundtrip.StubCompileStderrTimeout");
                errors.Add("Stub compilation check timed out after 60 seconds.");
                return (false, errors);
            }

            var drainTask = System.Threading.Tasks.Task.WhenAll(stdoutTask, stderrTask);
            string stdout;
            string stderr;
            if (drainTask.Wait(TimeSpan.FromSeconds(5)))
            {
                stdout = stdoutTask.GetAwaiter().GetResult();
                stderr = stderrTask.GetAwaiter().GetResult();
            }
            else
            {
                AsyncTaskObserver.Observe(stdoutTask, "UnityEditorRoundtrip.StubCompileStdoutDrainTimeout");
                AsyncTaskObserver.Observe(stderrTask, "UnityEditorRoundtrip.StubCompileStderrDrainTimeout");
                stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
                stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            }

            if (proc.ExitCode != 0)
            {
                foreach (var rawLine in (stdout + "\n" + stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = rawLine.Trim();
                    if (UnityCsErrorRegex.IsMatch(trimmed) || trimmed.Contains(": error ", StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(trimmed);
                    }
                }
                if (errors.Count == 0)
                {
                    errors.Add($"Stub compilation failed with exit code {proc.ExitCode}: {stderr.Trim()}");
                }
                return (false, errors);
            }

            return (true, errors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add($"Stub compilation check exception: {ex.Message}");
            return (false, errors);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static UnityReconstructionCountComparison BuildOfflineCountComparison(
        string expectedPipeline,
        UnityProjectExportManifest? manifest,
        OfflineAuditData audit)
    {
        return new UnityReconstructionCountComparison
        {
            Pipeline = audit.DetectedPipeline,
            ExpectedPipeline = expectedPipeline,
            VerifiedPipeline = audit.DetectedPipeline,
            ExpectedGameObjects = manifest?.Statistics.GameObjects ?? audit.GameObjects,
            VerifiedGameObjects = audit.GameObjects,
            ExpectedComponents = manifest != null ? SumManifestComponents(manifest.Statistics) : audit.Components,
            VerifiedComponents = audit.Components,
            ExpectedMeshes = manifest?.Statistics.UniqueMeshes ?? audit.MeshFiles,
            VerifiedMeshes = audit.MeshFiles,
            MissingFbxMeshes = 0,
            ExpectedMaterials = manifest?.Statistics.UniqueMaterials ?? audit.MaterialFiles,
            VerifiedMaterials = audit.MaterialFiles,
            PinkErrorMaterials = audit.PinkErrorMaterials,
            NullShaderMaterials = audit.NullShaderMaterials,
            ExpectedTextures = manifest?.Statistics.UniqueTextures ?? audit.TextureFiles,
            VerifiedTextures = audit.TextureFiles,
            NormalMapTextures = audit.NormalMapTextures,
            LinearNonNormalTextures = audit.LinearNonNormalTextures,
            SrgbTextures = audit.SrgbTextures,
            ExpectedTerrains = manifest?.Statistics.Terrains ?? audit.Terrains,
            VerifiedTerrains = audit.Terrains,
            ExpectedPrefabInstances = manifest?.Statistics.PrefabInstances ?? audit.PrefabInstances,
            VerifiedPrefabInstances = audit.PrefabInstances,
            ExpectedUiCanvases = manifest?.Statistics.Canvases ?? audit.UiCanvases,
            VerifiedUiCanvases = audit.UiCanvases,
            ExpectedTmpComponents = audit.UiValidationReport?.TotalTextMeshProComponents ?? audit.TmpComponents,
            VerifiedTmpComponents = audit.TmpComponents,
            ExpectedUiToolkitAssets = manifest?.Statistics.UiToolkitAssets ?? audit.UiToolkitTotal,
            VerifiedUiToolkitAssets = audit.UiToolkitTotal,
            UxmlFiles = audit.UxmlFiles,
            UssFiles = audit.UssFiles,
            TssFiles = audit.TssFiles,
            PanelSettingsAssets = audit.PanelSettingsAssets,
            ScriptsRecoveredSource = audit.ScriptsRecoveredSource,
            ScriptsApproximateDecompiled = audit.ScriptsApproximateDecompiled,
            ScriptsStructuralStub = audit.ScriptsStructuralStub,
            ScriptsUnavailable = audit.ScriptsUnavailable,
            MissingScripts = audit.MissingScripts
        };
    }

    private static int SumManifestComponents(UnityProjectExportStatistics s)
        => s.Transforms + s.MeshFilters + s.MeshRenderers + s.SkinnedMeshRenderers + s.Cameras + s.Lights
            + s.LODGroups + s.Colliders + s.Terrains + s.Rigidbodies + s.Joints + s.NavMeshComponents
            + s.VisualEffects + s.MonoBehaviours + s.Canvases + s.CanvasGroups + s.CanvasRenderers
            + s.ParticleSystems + s.ParticleSystemRenderers;

    private static void AppendManifestLosses(UnityProjectExportManifest? manifest, List<UnityReconstructionLossEntry> lossRegister)
    {
        if (manifest == null) return;

        foreach (var missing in manifest.MissingAssets)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.MissingReference,
                Severity = "Warning",
                Code = "ManifestMissingAsset",
                AssetPath = $"{missing.SourceFile}#{missing.PathId}",
                Message = $"Referenced {missing.AssetType} on '{missing.OwnerGameObject}' was not found during export.",
                Source = "Manifest"
            });
        }

        foreach (var dep in manifest.MissingDependencies)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.MissingReference,
                Severity = "Warning",
                Code = "ManifestMissingDependency",
                AssetPath = dep,
                Message = $"External dependency '{dep}' could not be loaded during export.",
                Source = "Manifest"
            });
        }

        if (manifest.MaterialPipelineSummary.RemappedShaderCount > 0)
        {
            lossRegister.Add(new UnityReconstructionLossEntry
            {
                LossCategory = UnityReconstructionLossCategory.Approximation,
                Severity = "Info",
                Code = "RemappedMaterialShaders",
                AssetPath = "Assets/Materials",
                Message = $"{manifest.MaterialPipelineSummary.RemappedShaderCount} material(s) were remapped to target {manifest.EffectiveRenderPipeline} shaders (compiled shader source is stripped in player builds).",
                Source = "Manifest"
            });
        }

        foreach (var diag in manifest.Diagnostics)
        {
            if (diag.Code.Contains("Stripped", StringComparison.OrdinalIgnoreCase))
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.InevitableBuildLoss,
                    Severity = diag.Severity.ToString(),
                    Code = diag.Code,
                    AssetPath = string.IsNullOrEmpty(diag.AssetName) ? diag.SourceFile : diag.AssetName,
                    Message = diag.Message,
                    Source = "Manifest"
                });
            }
            else if (diag.Outcome == ExportItemOutcome.Failed)
            {
                lossRegister.Add(new UnityReconstructionLossEntry
                {
                    LossCategory = UnityReconstructionLossCategory.ImportError,
                    Severity = "Error",
                    Code = diag.Code,
                    AssetPath = string.IsNullOrEmpty(diag.AssetName) ? diag.SourceFile : diag.AssetName,
                    Message = diag.Message,
                    Source = "Manifest"
                });
            }
        }
    }

    private static UnityEditorProcessResult RunProcessDefault(UnityEditorProcessInvocation inv, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(inv.ExecutablePath, inv.Arguments)
        {
            WorkingDirectory = inv.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch Unity Editor process: '{inv.ExecutablePath}'.");
        using var processLease = AssetStudio.Processes.ManagedChildProcessRegistry.Register(proc);
        using var reg = cancellationToken.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        bool exited = proc.WaitForExit((int)Math.Clamp(inv.Timeout.TotalMilliseconds, 1000, int.MaxValue));
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            AsyncTaskObserver.Observe(stdoutTask, "UnityEditorRoundtrip.StdoutTimeout");
            AsyncTaskObserver.Observe(stderrTask, "UnityEditorRoundtrip.StderrTimeout");
            return new UnityEditorProcessResult(-1, string.Empty, "Unity Editor execution timed out.", TimedOut: true);
        }

        var drainTask = System.Threading.Tasks.Task.WhenAll(stdoutTask, stderrTask);
        if (!drainTask.Wait(TimeSpan.FromSeconds(5)))
        {
            AsyncTaskObserver.Observe(stdoutTask, "UnityEditorRoundtrip.StdoutDrainTimeout");
            AsyncTaskObserver.Observe(stderrTask, "UnityEditorRoundtrip.StderrDrainTimeout");
            var stdoutPartial = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderrPartial = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return new UnityEditorProcessResult(proc.ExitCode, stdoutPartial, stderrPartial, TimedOut: false);
        }

        return new UnityEditorProcessResult(proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult(), TimedOut: false);
    }

    private static string ReadProjectVersionTxt(string projectDir)
    {
        var path = Path.Combine(projectDir, "ProjectSettings", "ProjectVersion.txt");
        if (!File.Exists(path)) return string.Empty;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                {
                    return line["m_EditorVersion:".Length..].Trim();
                }
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private static string DetectPipelineFromProjectFiles(string projectDir)
    {
        if (File.Exists(Path.Combine(projectDir, "Assets", "Settings", "ExportedHdrpAsset.asset"))) return "HDRP";
        if (File.Exists(Path.Combine(projectDir, "Assets", "Settings", "ExportedUrpAsset.asset"))) return "URP";
        var pkgPath = Path.Combine(projectDir, "Packages", "manifest.json");
        if (File.Exists(pkgPath))
        {
            var txt = File.ReadAllText(pkgPath);
            if (txt.Contains("com.unity.render-pipelines.high-definition", StringComparison.OrdinalIgnoreCase)) return "HDRP";
            if (txt.Contains("com.unity.render-pipelines.universal", StringComparison.OrdinalIgnoreCase)) return "URP";
        }
        return "BuiltIn";
    }

    private static UnityProjectExportManifest? TryReadExportManifest(string projectDir)
    {
        var path = Path.Combine(projectDir, "ExportManifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            opts.Converters.Add(new JsonStringEnumConverter());
            return JsonSerializer.Deserialize<UnityProjectExportManifest>(File.ReadAllText(path), opts);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveVerifierScriptSourcePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        string? cur = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            var candidate = Path.Combine(cur, "tools", "unity-fixtures", "SrpRoundtrip", "Editor", "UnitySrpRoundtripVerifier.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            cur = Path.GetDirectoryName(cur);
        }

        return null;
    }

    private static IEnumerable<string> GetUnityHubConfigDirectories()
    {
        var dirs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData)) dirs.Add(Path.Combine(appData, "UnityHub"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home)) dirs.Add(Path.Combine(home, "Library", "Application Support", "UnityHub"));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home)) dirs.Add(Path.Combine(home, ".config", "UnityHub"));
        }
        return dirs;
    }

    private static IEnumerable<string> GetStandardUnityInstallRoots()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(progFiles))
            {
                roots.Add(Path.Combine(progFiles, "Unity", "Hub", "Editor"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            roots.Add("/Applications/Unity/Hub/Editor");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                roots.Add(Path.Combine(home, "Unity", "Hub", "Editor"));
            }
        }
        return roots;
    }

    private static void ParseUnityHubEditorsJson(JsonElement root, Action<string?, string?, string> register)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataEl.EnumerateArray())
                {
                    string? ver = item.TryGetProperty("version", out var v) ? v.GetString() : null;
                    if (item.TryGetProperty("location", out var loc))
                    {
                        if (loc.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var l in loc.EnumerateArray()) register(l.GetString(), ver, "UnityHubJson");
                        }
                        else if (loc.ValueKind == JsonValueKind.String)
                        {
                            register(loc.GetString(), ver, "UnityHubJson");
                        }
                    }
                }
                return;
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    string? ver = prop.Value.TryGetProperty("version", out var v) ? v.GetString() : prop.Name;
                    if (prop.Value.TryGetProperty("location", out var loc))
                    {
                        if (loc.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var l in loc.EnumerateArray()) register(l.GetString(), ver, "UnityHubJson");
                        }
                        else if (loc.ValueKind == JsonValueKind.String)
                        {
                            register(loc.GetString(), ver, "UnityHubJson");
                        }
                    }
                }
            }
        }
    }

    private static string InferUnityVersionFromEditorPath(string editorPath)
    {
        var normalized = editorPath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            var seg = segments[i];
            if (seg.Length >= 5 && char.IsDigit(seg[0]) && seg.Contains('.'))
            {
                return seg;
            }
        }
        return string.Empty;
    }

    private static (int Major, int Minor, int Patch) ParseUnityVersionKey(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return (0, 0, 0);
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = parts.Length > 0 && int.TryParse(ReadLeadingDigits(parts[0]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(ReadLeadingDigits(parts[1]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        int patch = parts.Length > 2 && int.TryParse(ReadLeadingDigits(parts[2]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ? p : 0;
        return (major, minor, patch);
    }

    private static string ReadLeadingDigits(string token)
    {
        int i = 0;
        while (i < token.Length && char.IsDigit(token[i])) i++;
        return i > 0 ? token[..i] : "0";
    }

    private const string MinimalUnityEngineShimCSharp = """
using System;
namespace UnityEngine
{
    [AttributeUsage(AttributeTargets.Field)] public sealed class SerializeField : Attribute { }
    [AttributeUsage(AttributeTargets.Field)] public sealed class SerializeReference : Attribute { }
    public class Object { public string name; }
    public class Component : Object { }
    public class Behaviour : Component { }
    public class MonoBehaviour : Behaviour { }
    public class ScriptableObject : Object { }
    public class GameObject : Object { }
    public class Transform : Component { }
    public class RectTransform : Transform { }
    public class Material : Object { }
    public class Shader : Object { }
    public class Texture : Object { }
    public class Texture2D : Texture { }
    public class Texture3D : Texture { }
    public class Cubemap : Texture { }
    public class RenderTexture : Texture { }
    public class Sprite : Object { }
    public class Mesh : Object { }
    public class AudioClip : Object { }
    public class AnimationClip : Object { }
    public class RuntimeAnimatorController : Object { }
    public class Animator : Behaviour { }
    public class Avatar : Object { }
    public class Font : Object { }
    public class TextAsset : Object { }
    public class Camera : Behaviour { }
    public class Light : Behaviour { }
    public class Canvas : Behaviour { }
    public class CanvasRenderer : Component { }
    public class Collider : Component { }
    public class Collider2D : Behaviour { }
    public class Rigidbody : Component { }
    public class Rigidbody2D : Component { }
    public class MeshFilter : Component { }
    public class Renderer : Component { }
    public class MeshRenderer : Renderer { }
    public class SkinnedMeshRenderer : Renderer { }
    public class SpriteRenderer : Renderer { }
    public class AudioSource : Behaviour { }
    public class ParticleSystem : Component { }
    public class TerrainData : Object { }
    [Serializable] public struct Vector2 { public float x, y; }
    [Serializable] public struct Vector3 { public float x, y, z; }
    [Serializable] public struct Vector4 { public float x, y, z, w; }
    [Serializable] public struct Vector2Int { public int x, y; }
    [Serializable] public struct Vector3Int { public int x, y, z; }
    [Serializable] public struct Quaternion { public float x, y, z, w; }
    [Serializable] public struct Color { public float r, g, b, a; }
    [Serializable] public struct Color32 { public byte r, g, b, a; }
    [Serializable] public struct Rect { public float x, y, width, height; }
    [Serializable] public struct RectInt { public int x, y, width, height; }
    [Serializable] public struct Bounds { public Vector3 center, size; }
    [Serializable] public struct BoundsInt { public Vector3Int position, size; }
    [Serializable] public struct Matrix4x4 { public float m00; }
    [Serializable] public struct LayerMask { public int value; }
    [Serializable] public class AnimationCurve { }
    [Serializable] public class Gradient { }
    [Serializable] public class GUIStyle { }
    namespace Events
    {
        [Serializable] public class UnityEventBase { }
        [Serializable] public class UnityEvent : UnityEventBase { }
        [Serializable] public class UnityEvent<T0> : UnityEventBase { }
        [Serializable] public class UnityEvent<T0, T1> : UnityEventBase { }
        [Serializable] public class UnityEvent<T0, T1, T2> : UnityEventBase { }
        [Serializable] public class UnityEvent<T0, T1, T2, T3> : UnityEventBase { }
    }
}
""";

    private const string EmbeddedFallbackVerifierCSharp = """
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class UnitySrpRoundtripVerifier
{
    [Serializable]
    private sealed class Report
    {
        public string unityVersion;
        public string effectiveRenderPipeline;
        public string activeRenderPipelineAsset;
        public int totalMaterials;
        public int pinkErrorMaterials;
        public int nullShaderMaterials;
        public int totalMeshes;
        public int missingFbxMeshes;
        public int totalTextures;
        public int sceneGameObjects;
        public int missingScripts;
        public int verifierErrorCount;
    }

    public static void Run()
    {
        var rep = new Report { unityVersion = Application.unityVersion };
        rep.activeRenderPipelineAsset = GraphicsSettings.defaultRenderPipeline != null ? GraphicsSettings.defaultRenderPipeline.name : "";
        rep.effectiveRenderPipeline = rep.activeRenderPipelineAsset.Contains("HD") ? "HDRP" : (rep.activeRenderPipelineAsset.Contains("Urp") || rep.activeRenderPipelineAsset.Contains("Universal") ? "URP" : "BuiltIn");
        if (AssetDatabase.IsValidFolder("Assets/Materials"))
        {
            foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets/Materials" }))
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath(guid));
                if (mat == null) continue;
                rep.totalMaterials++;
                if (mat.shader == null) { rep.nullShaderMaterials++; rep.pinkErrorMaterials++; }
                else if (mat.shader.name == "Hidden/InternalErrorShader") rep.pinkErrorMaterials++;
            }
        }
        var projectRoot = Directory.GetParent(Application.dataPath).FullName;
        File.WriteAllText(Path.Combine(projectRoot, "srp_roundtrip_report.json"), JsonUtility.ToJson(rep, true));
    }
}
""";
}
